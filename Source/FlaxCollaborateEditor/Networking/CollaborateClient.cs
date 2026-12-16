using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Networking
{
    /// <summary>
    /// Client session connecting to a host <see cref="CollaborateServer"/>, maintaining local user/lock/feed state.
    /// </summary>
    public sealed class CollaborateClient : ICollaborateSession, IDisposable
    {
        private readonly Action<Action> _dispatch;
        private readonly object _stateLock = new object();
        private readonly Dictionary<int, CollaboratorInfo> _users = new Dictionary<int, CollaboratorInfo>();
        private readonly Dictionary<Guid, int> _locks = new Dictionary<Guid, int>();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        private TcpClient _tcp;
        private NetworkStream _stream;
        private CancellationTokenSource _cts;
        private Task _receiveTask;
        private Task _watchdogTask;
        private long _lastReceivedTickMs;
        private int _localPingMs;
        private bool _isRunning;
        private string _disconnectReason;

        public CollaborateClient(Action<Action> mainThreadDispatch = null)
        {
            _dispatch = mainThreadDispatch ?? (a => a());
        }

        public bool IsRunning { get { lock (_stateLock) return _isRunning; } }
        public bool IsHost => false;
        public bool IsDedicatedServer { get; private set; }
        public bool ServerHasState { get; private set; }
        public CollaboratorInfo LocalUser { get; private set; }
        public SessionConfig Config { get; private set; }
        public int LocalPingMs => Volatile.Read(ref _localPingMs);
        public SessionFeedStore Feed { get; } = new SessionFeedStore();

        public event Action<Packet, int> PacketReceived;
        public event Action UsersChanged;
        public event Action LocksChanged;
        public event Action<string> Disconnected;
        public event Action<string> LogMessage;

        public async Task<(bool Success, string Error)> ConnectAsync(SessionConfig config, CancellationToken ct = default)
        {
            if (config == null)
                return (false, "SessionConfig cannot be null.");

            lock (_stateLock)
            {
                if (_isRunning)
                    return (false, "Client is already connected.");
            }

            TcpClient tcp = new TcpClient();
            try
            {
                tcp.NoDelay = true;

                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await tcp.ConnectAsync(config.Host, config.Port, connectCts.Token).ConfigureAwait(false);
                }

                NetworkStream stream = tcp.GetStream();

                var req = new HandshakeRequestPacket
                {
                    SenderId = 0,
                    ProtocolVersion = ProtocolConstants.ProtocolVersion,
                    Username = string.IsNullOrWhiteSpace(config.Username) ? "User" : config.Username.Trim(),
                    Password = config.Password ?? string.Empty,
                    Color = config.Color
                };

                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await PacketFraming.WriteFrameAsync(stream, PacketFraming.EncodeFrame(req), handshakeCts.Token).ConfigureAwait(false);

                    Packet responsePacket = await PacketFraming.ReadFrameAsync(stream, handshakeCts.Token).ConfigureAwait(false);
                    if (!(responsePacket is HandshakeResponsePacket resp))
                    {
                        tcp.Close();
                        return (false, "Invalid handshake response from server.");
                    }

                    if (!resp.Accepted)
                    {
                        tcp.Close();
                        return (false, string.IsNullOrEmpty(resp.RejectReason) ? "Connection rejected by host." : resp.RejectReason);
                    }

                    lock (_stateLock)
                    {
                        Config = config;
                        IsDedicatedServer = resp.IsDedicatedServer;
                        ServerHasState = resp.ServerHasState;
                        _tcp = tcp;
                        _stream = stream;
                        _users.Clear();
                        _locks.Clear();
                        Feed.Clear();
                        _disconnectReason = null;
                        Interlocked.Exchange(ref _localPingMs, 0);
                        Interlocked.Exchange(ref _lastReceivedTickMs, Environment.TickCount64);

                        LocalUser = new CollaboratorInfo
                        {
                            Id = resp.AssignedUserId,
                            Name = req.Username,
                            Color = config.Color,
                            IsHost = false,
                            Status = UserActivityStatus.Editing
                        };
                        _users[LocalUser.Id] = LocalUser;

                        _cts = new CancellationTokenSource();
                        _isRunning = true;
                        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
                        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
                    }

                    EmitLog($"Connected to {config.Host}:{config.Port} as '{LocalUser.Name}' (Id={LocalUser.Id}).");
                    DispatchEvent(UsersChanged);
                    return (true, null);
                }
            }
            catch (Exception ex)
            {
                try { tcp.Close(); } catch { }
                return (false, ex.Message);
            }
        }

        public IReadOnlyList<CollaboratorInfo> GetUsersSnapshot()
        {
            lock (_stateLock)
            {
                return _users.Values.ToArray();
            }
        }

        public CollaboratorInfo GetUser(int userId)
        {
            lock (_stateLock)
            {
                _users.TryGetValue(userId, out CollaboratorInfo user);
                return user;
            }
        }

        public IReadOnlyDictionary<Guid, int> GetLocksSnapshot()
        {
            lock (_stateLock)
            {
                return new Dictionary<Guid, int>(_locks);
            }
        }

        public bool TryGetLockOwner(Guid actorId, out int ownerUserId)
        {
            lock (_stateLock)
            {
                return _locks.TryGetValue(actorId, out ownerUserId);
            }
        }

        public void SendPacket(Packet packet)
        {
            if (packet == null || LocalUser == null)
                return;

            lock (_stateLock)
            {
                if (!_isRunning || _stream == null)
                    return;
            }

            packet.SenderId = LocalUser.Id;
            byte[] frame = PacketFraming.EncodeFrame(packet);
            CancellationToken ct = _cts?.Token ?? CancellationToken.None;

            _ = Task.Run(async () =>
            {
                try
                {
                    await SendFrameSerializedAsync(frame, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Receive loop handles connection loss.
                }
            });
        }

        public void SendChat(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || LocalUser == null || !IsRunning)
                return;

            DateTime now = DateTime.UtcNow;
            var pkt = new ChatMessagePacket
            {
                SenderId = LocalUser.Id,
                UserId = LocalUser.Id,
                Username = LocalUser.Name,
                Color = LocalUser.Color,
                Message = text.Trim(),
                TimestampUtcTicks = now.Ticks
            };

            Feed.AddChat(LocalUser.Id, LocalUser.Name, LocalUser.Color, pkt.Message, now);
            SendPacket(pkt);
        }

        public void LogActivity(string summary, bool broadcast = true)
        {
            if (string.IsNullOrWhiteSpace(summary) || LocalUser == null)
                return;

            DateTime now = DateTime.UtcNow;
            Feed.AddActivity(LocalUser.Id, LocalUser.Name, summary, now);

            if (broadcast && IsRunning)
            {
                SendPacket(new ActivityLogPacket
                {
                    SenderId = LocalUser.Id,
                    UserId = LocalUser.Id,
                    Username = LocalUser.Name,
                    Summary = summary,
                    TimestampUtcTicks = now.Ticks
                });
            }
        }

        public void KickUser(int userId, string reason = "Kicked by host")
        {
            // Only host can kick users.
        }

        public void RequestEditLock(Guid[] actorIds, bool acquire)
        {
            if (actorIds == null || actorIds.Length == 0 || !IsRunning)
                return;

            SendPacket(new EditLockRequestPacket
            {
                ActorIds = actorIds,
                Acquire = acquire
            });
        }

        public void UploadSceneSnapshot(List<SceneEntryDto> scenes, bool resetRoom)
        {
            if (!IsRunning)
                return;

            SendPacket(new SceneSnapshotUploadPacket
            {
                Scenes = scenes ?? new List<SceneEntryDto>(),
                ResetRoom = resetRoom
            });
        }

        public void UploadScriptManifest(List<ScriptFileContentDto> files, bool resetScripts)
        {
            if (!IsRunning)
                return;

            SendPacket(new ScriptManifestUploadPacket
            {
                Files = files ?? new List<ScriptFileContentDto>(),
                ResetScripts = resetScripts
            });
        }

        public void RequestResync(string reason = "Manual resync")
        {
            if (!IsRunning)
                return;

            SendPacket(new ResyncRequestPacket
            {
                Reason = reason ?? "Manual resync"
            });
        }

        public void RequestHostSave()
        {
            if (!IsRunning || LocalUser == null)
                return;

            SendPacket(new SaveRequestPacket
            {
                RequestedBy = LocalUser.Name
            });
        }

        public void Stop(string reason = "Session closed")
        {
            bool wasRunning;
            string finalReason;
            lock (_stateLock)
            {
                wasRunning = _isRunning;
                finalReason = _disconnectReason ?? reason;
                CleanupInternal();
            }

            if (wasRunning)
            {
                EmitLog($"Disconnected: {finalReason}");
                DispatchEvent(() => Disconnected?.Invoke(finalReason));
            }
        }

        public void Dispose()
        {
            Stop("Disposed");
            _writeLock.Dispose();
        }

        private void CleanupInternal()
        {
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }
            try { _stream?.Close(); } catch { }
            try { _tcp?.Close(); } catch { }

            _users.Clear();
            _locks.Clear();

            try { _cts?.Dispose(); } catch { }
            _cts = null;
            _stream = null;
            _tcp = null;
        }

        private async Task SendFrameSerializedAsync(byte[] frame, CancellationToken ct)
        {
            NetworkStream stream;
            lock (_stateLock)
            {
                if (!_isRunning || _stream == null)
                    return;
                stream = _stream;
            }

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsRunning)
                    await PacketFraming.WriteFrameAsync(stream, frame, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            string reason = "Connection closed";
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    NetworkStream stream;
                    lock (_stateLock)
                    {
                        stream = _stream;
                    }

                    if (stream == null)
                        break;

                    Packet packet = await PacketFraming.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                    if (packet == null)
                    {
                        reason = "Server closed connection";
                        break;
                    }

                    Interlocked.Exchange(ref _lastReceivedTickMs, Environment.TickCount64);
                    await HandleServerPacketAsync(packet, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                reason = _disconnectReason ?? "Session closed";
            }
            catch (Exception ex)
            {
                reason = ex.Message;
            }
            finally
            {
                Stop(reason);
            }
        }

        private async Task HandleServerPacketAsync(Packet packet, CancellationToken ct)
        {
            switch (packet)
            {
                case HeartbeatPingPacket ping:
                {
                    long rttMs = Math.Max(0, (DateTime.UtcNow.Ticks - ping.TimestampUtcTicks) / TimeSpan.TicksPerMillisecond);
                    Interlocked.Exchange(ref _localPingMs, (int)Math.Min(int.MaxValue, rttMs));

                    byte[] pongFrame = PacketFraming.EncodeFrame(new HeartbeatPongPacket
                    {
                        SenderId = LocalUser?.Id ?? 0,
                        TimestampUtcTicks = ping.TimestampUtcTicks
                    });
                    await SendFrameSerializedAsync(pongFrame, ct).ConfigureAwait(false);
                    break;
                }

                case UsersListPacket usersList:
                {
                    lock (_stateLock)
                    {
                        _users.Clear();
                        if (usersList.Users != null)
                        {
                            for (int i = 0; i < usersList.Users.Count; i++)
                            {
                                CollaboratorInfo info = CollaboratorInfo.FromDto(usersList.Users[i]);
                                _users[info.Id] = info;
                                if (LocalUser != null && info.Id == LocalUser.Id)
                                    LocalUser = info;
                            }
                        }
                    }
                    DispatchEvent(UsersChanged);
                    break;
                }

                case UserJoinedPacket joined:
                {
                    if (joined.User != null)
                    {
                        CollaboratorInfo info = CollaboratorInfo.FromDto(joined.User);
                        lock (_stateLock)
                        {
                            _users[info.Id] = info;
                        }
                        DispatchEvent(UsersChanged);
                        EmitLog($"User '{info.Name}' joined.");
                    }
                    break;
                }

                case UserLeftPacket left:
                {
                    string name = $"User {left.UserId}";
                    bool locksRemoved = false;
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(left.UserId, out CollaboratorInfo info))
                        {
                            name = info.Name;
                            _users.Remove(left.UserId);
                        }

                        if (_locks.Count > 0)
                        {
                            List<Guid> toRemove = new List<Guid>();
                            foreach (KeyValuePair<Guid, int> kv in _locks)
                            {
                                if (kv.Value == left.UserId)
                                    toRemove.Add(kv.Key);
                            }
                            for (int i = 0; i < toRemove.Count; i++)
                                _locks.Remove(toRemove[i]);
                            locksRemoved = toRemove.Count > 0;
                        }
                    }
                    DispatchEvent(UsersChanged);
                    if (locksRemoved)
                        DispatchEvent(LocksChanged);
                    EmitLog($"User '{name}' left ({left.Reason ?? "Disconnected"}).");
                    break;
                }

                case UserStatusChangedPacket status:
                {
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(status.UserId, out CollaboratorInfo user))
                            user.Status = status.Status;
                    }
                    DispatchEvent(UsersChanged);
                    DispatchEvent(() => PacketReceived?.Invoke(status, status.SenderId));
                    break;
                }

                case CameraPosePacket cam:
                {
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(cam.UserId, out CollaboratorInfo user))
                        {
                            user.TargetPosition = cam.Position;
                            user.TargetOrientation = cam.Orientation;
                        }
                    }
                    DispatchEvent(() => PacketReceived?.Invoke(cam, cam.SenderId));
                    break;
                }

                case SelectionChangedPacket sel:
                {
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(sel.UserId, out CollaboratorInfo user))
                        {
                            lock (user.Selection)
                            {
                                user.Selection.Clear();
                                if (sel.SelectedActorIds != null)
                                    user.Selection.AddRange(sel.SelectedActorIds);
                            }
                        }
                    }
                    DispatchEvent(UsersChanged);
                    DispatchEvent(() => PacketReceived?.Invoke(sel, sel.SenderId));
                    break;
                }

                case EditLockStatePacket lockState:
                {
                    if (lockState.ActorIds != null && lockState.ActorIds.Length > 0)
                    {
                        lock (_stateLock)
                        {
                            for (int i = 0; i < lockState.ActorIds.Length; i++)
                            {
                                Guid actorId = lockState.ActorIds[i];
                                if (lockState.Locked)
                                    _locks[actorId] = lockState.OwnerUserId;
                                else if (_locks.TryGetValue(actorId, out int owner) && owner == lockState.OwnerUserId)
                                    _locks.Remove(actorId);
                            }
                        }
                        DispatchEvent(LocksChanged);
                    }
                    DispatchEvent(() => PacketReceived?.Invoke(lockState, lockState.SenderId));
                    break;
                }

                case ScriptDraftStatusPacket draftStatus:
                {
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(draftStatus.UserId, out CollaboratorInfo user) && !string.IsNullOrEmpty(draftStatus.RelativePath))
                        {
                            lock (user.EditingScripts)
                            {
                                if (draftStatus.IsEditing)
                                    user.EditingScripts.Add(draftStatus.RelativePath);
                                else
                                    user.EditingScripts.Remove(draftStatus.RelativePath);
                            }
                        }
                    }
                    DispatchEvent(UsersChanged);
                    DispatchEvent(() => PacketReceived?.Invoke(draftStatus, draftStatus.SenderId));
                    break;
                }

                case ChatMessagePacket chat:
                {
                    DateTime ts = chat.TimestampUtcTicks > 0 ? new DateTime(chat.TimestampUtcTicks, DateTimeKind.Utc) : DateTime.UtcNow;
                    Feed.AddChat(chat.UserId, chat.Username, chat.Color, chat.Message, ts);
                    DispatchEvent(() => PacketReceived?.Invoke(chat, chat.SenderId));
                    break;
                }

                case ActivityLogPacket activity:
                {
                    DateTime ts = activity.TimestampUtcTicks > 0 ? new DateTime(activity.TimestampUtcTicks, DateTimeKind.Utc) : DateTime.UtcNow;
                    Feed.AddActivity(activity.UserId, activity.Username, activity.Summary, ts);
                    DispatchEvent(() => PacketReceived?.Invoke(activity, activity.SenderId));
                    break;
                }

                case KickNoticePacket kick:
                {
                    string kickReason = string.IsNullOrWhiteSpace(kick.Reason) ? "Kicked by host" : $"Kicked: {kick.Reason}";
                    lock (_stateLock)
                    {
                        _disconnectReason = kickReason;
                    }
                    DispatchEvent(() => PacketReceived?.Invoke(kick, kick.SenderId));
                    Stop(kickReason);
                    break;
                }

                default:
                    DispatchEvent(() => PacketReceived?.Invoke(packet, packet.SenderId));
                    break;
            }
        }

        private async Task WatchdogLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int interval = Math.Max(1000, Config?.HeartbeatIntervalMs ?? 5000);
                    await Task.Delay(interval, ct).ConfigureAwait(false);

                    int timeout = Math.Max(interval * 2, Config?.HeartbeatTimeoutMs ?? 15000);
                    long lastRx = Interlocked.Read(ref _lastReceivedTickMs);
                    if (Environment.TickCount64 - lastRx > timeout)
                    {
                        Stop("Server heartbeat timeout");
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Ignore watchdog loop errors.
                }
            }
        }

        private void DispatchEvent(Action action)
        {
            if (action == null)
                return;

            _dispatch(action);
        }

        private void EmitLog(string message)
        {
            DispatchEvent(() => LogMessage?.Invoke(message));
        }
    }
}
