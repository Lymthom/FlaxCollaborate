using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Networking
{
    /// <summary>
    /// Authoritative host session managing TCP client connections, handshake, edit locks, heartbeats, and packet broadcasting.
    /// </summary>
    public sealed class CollaborateServer : ICollaborateSession, IDisposable
    {
        private sealed class ClientConnection : IDisposable
        {
            public readonly int UserId;
            public readonly TcpClient Tcp;
            public readonly NetworkStream Stream;
            public readonly SemaphoreSlim WriteLock = new SemaphoreSlim(1, 1);
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            private readonly ConcurrentQueue<byte[]> _sendQueue = new ConcurrentQueue<byte[]>();
            private readonly SemaphoreSlim _sendSignal = new SemaphoreSlim(0);
            private int _sendLoopStarted;
            public long LastReceivedTickMs;
            public int DisposedFlag;

            public ClientConnection(int userId, TcpClient tcp, NetworkStream stream)
            {
                UserId = userId;
                Tcp = tcp;
                Stream = stream;
                LastReceivedTickMs = Environment.TickCount64;
            }

            public async Task SendFrameAsync(byte[] frame, CancellationToken externalCt)
            {
                if (Volatile.Read(ref DisposedFlag) != 0)
                    return;

                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(Cts.Token, externalCt))
                {
                    await WriteLock.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref DisposedFlag) == 0)
                            await PacketFraming.WriteFrameAsync(Stream, frame, linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        WriteLock.Release();
                    }
                }
            }

            public void StartSendLoop(CancellationToken externalCt)
            {
                if (Interlocked.Exchange(ref _sendLoopStarted, 1) != 0 || Volatile.Read(ref DisposedFlag) != 0)
                    return;

                _ = Task.Run(async () =>
                {
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(Cts.Token, externalCt))
                    {
                        try
                        {
                            while (!linked.Token.IsCancellationRequested && Volatile.Read(ref DisposedFlag) == 0)
                            {
                                await _sendSignal.WaitAsync(linked.Token).ConfigureAwait(false);
                                while (_sendQueue.TryDequeue(out byte[] frame))
                                {
                                    if (Volatile.Read(ref DisposedFlag) != 0)
                                        return;
                                    await SendFrameAsync(frame, externalCt).ConfigureAwait(false);
                                }
                            }
                        }
                        catch
                        {
                            // Handled by receive/heartbeat loops.
                        }
                    }
                });
            }

            public void EnqueueFrame(byte[] frame)
            {
                if (frame == null || Volatile.Read(ref DisposedFlag) != 0)
                    return;

                _sendQueue.Enqueue(frame);
                try
                {
                    _sendSignal.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref DisposedFlag, 1) != 0)
                    return;

                while (_sendQueue.TryDequeue(out _)) { }
                try { Cts.Cancel(); } catch { }
                try { Stream.Close(); } catch { }
                try { Tcp.Close(); } catch { }
                try { Cts.Dispose(); } catch { }
                try { WriteLock.Dispose(); } catch { }
                try { _sendSignal.Dispose(); } catch { }
            }
        }

        private readonly Action<Action> _dispatch;
        private readonly object _stateLock = new object();
        private readonly Dictionary<int, CollaboratorInfo> _users = new Dictionary<int, CollaboratorInfo>();
        private readonly Dictionary<int, ClientConnection> _clients = new Dictionary<int, ClientConnection>();
        private readonly Dictionary<Guid, int> _locks = new Dictionary<Guid, int>();
        private readonly Dictionary<int, (long Sequence, string Checksum)> _checksums = new Dictionary<int, (long Sequence, string Checksum)>();

        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptTask;
        private Task _heartbeatTask;
        private int _nextUserId = 1;
        private long _sequence;
        private bool _isRunning;

        public CollaborateServer(Action<Action> mainThreadDispatch = null)
        {
            _dispatch = mainThreadDispatch ?? (a => a());
        }

        public Func<List<SceneEntryDto>> CaptureSceneSnapshotProvider { get; set; }
        public Func<ScriptManifestPacket> ScriptManifestProvider { get; set; }
        public Func<int, ScriptCommitRequestPacket, Task> OnScriptCommitRequested { get; set; }
        public Func<int, ScriptPullRequestPacket, Task> OnScriptPullRequested { get; set; }
        public Func<string, bool> OnSaveRequested { get; set; }
        public Func<(string Branch, string CommitSha)> GitStateProvider { get; set; }

        public int BoundPort { get; private set; }
        public bool IsRunning { get { lock (_stateLock) return _isRunning; } }
        public bool IsHost => true;
        public bool IsDedicatedServer => false;
        public bool ServerHasState => true;
        public bool IsCatchingUp => false;
        public CollaboratorInfo LocalUser { get; private set; }
        public SessionConfig Config { get; private set; }
        public int LocalPingMs => 0;
        public long LastAppliedSequence => Interlocked.Read(ref _sequence);
        public bool? IsInSync { get; private set; }
        public string SyncHealthSummary { get; private set; }
        public string ServerGitBranch { get; private set; }
        public string ServerGitCommitSha { get; private set; }
        public SessionFeedStore Feed { get; } = new SessionFeedStore();

        public event Action<Packet, int> PacketReceived;
        public event Action UsersChanged;
        public event Action LocksChanged;
        public event Action<string> Disconnected;
        public event Action<string> LogMessage;
        public event Action SyncHealthChanged;
        public event Action GitStateChanged;

        public Task<(bool Success, string Error)> StartAsync(SessionConfig config, IPAddress bindAddress = null)
        {
            if (config == null)
                return Task.FromResult((false, "SessionConfig cannot be null."));

            lock (_stateLock)
            {
                if (_isRunning)
                    return Task.FromResult((false, "Server is already running."));

                try
                {
                    Config = config;
                    _nextUserId = 1;
                    Interlocked.Exchange(ref _sequence, 0);
                    IsInSync = null;
                    SyncHealthSummary = null;
                    if (GitStateProvider != null)
                    {
                        var gs = GitStateProvider();
                        ServerGitBranch = gs.Branch;
                        ServerGitCommitSha = gs.CommitSha;
                    }
                    else
                    {
                        ServerGitBranch = null;
                        ServerGitCommitSha = null;
                    }
                    _users.Clear();
                    _clients.Clear();
                    _locks.Clear();
                    _checksums.Clear();
                    Feed.Clear();

                    LocalUser = new CollaboratorInfo
                    {
                        Id = 1,
                        Name = string.IsNullOrWhiteSpace(config.Username) ? "Host" : config.Username.Trim(),
                        Color = config.Color,
                        IsHost = true,
                        Status = UserActivityStatus.Editing
                    };
                    _users[LocalUser.Id] = LocalUser;

                    IPAddress ip = bindAddress ?? IPAddress.Any;
                    _listener = new TcpListener(ip, config.Port);
                    _listener.Start();
                    BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

                    _cts = new CancellationTokenSource();
                    _isRunning = true;
                    _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
                    _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));

                    EmitLog($"Server started on {ip}:{BoundPort} as '{LocalUser.Name}'.");
                    DispatchEvent(UsersChanged);
                    return Task.FromResult((true, (string)null));
                }
                catch (Exception ex)
                {
                    CleanupInternal();
                    return Task.FromResult((false, ex.Message));
                }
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

        public bool TryAcquireLocalLocks(Guid[] actorIds, out string conflictUser)
        {
            conflictUser = null;
            if (actorIds == null || actorIds.Length == 0 || LocalUser == null)
                return true;

            List<Guid> newlyLocked = new List<Guid>();
            lock (_stateLock)
            {
                if (!_isRunning)
                    return false;

                for (int i = 0; i < actorIds.Length; i++)
                {
                    Guid id = actorIds[i];
                    if (id == Guid.Empty)
                        continue;

                    if (_locks.TryGetValue(id, out int ownerId) && ownerId != LocalUser.Id)
                    {
                        conflictUser = _users.TryGetValue(ownerId, out CollaboratorInfo owner) ? owner.Name : $"User {ownerId}";
                        return false;
                    }
                }

                for (int i = 0; i < actorIds.Length; i++)
                {
                    Guid id = actorIds[i];
                    if (id == Guid.Empty)
                        continue;

                    if (!_locks.TryGetValue(id, out int existing) || existing != LocalUser.Id)
                    {
                        _locks[id] = LocalUser.Id;
                        newlyLocked.Add(id);
                    }
                }
            }

            if (newlyLocked.Count > 0)
            {
                Broadcast(new EditLockStatePacket
                {
                    SenderId = LocalUser.Id,
                    OwnerUserId = LocalUser.Id,
                    ActorIds = newlyLocked.ToArray(),
                    Locked = true
                });
                DispatchEvent(LocksChanged);
            }

            return true;
        }

        public void ReleaseLocalLocks(Guid[] actorIds)
        {
            if (actorIds == null || actorIds.Length == 0 || LocalUser == null)
                return;

            List<Guid> released = new List<Guid>();
            lock (_stateLock)
            {
                for (int i = 0; i < actorIds.Length; i++)
                {
                    Guid id = actorIds[i];
                    if (_locks.TryGetValue(id, out int ownerId) && ownerId == LocalUser.Id)
                    {
                        _locks.Remove(id);
                        released.Add(id);
                    }
                }
            }

            if (released.Count > 0)
            {
                Broadcast(new EditLockStatePacket
                {
                    SenderId = LocalUser.Id,
                    OwnerUserId = LocalUser.Id,
                    ActorIds = released.ToArray(),
                    Locked = false
                });
                DispatchEvent(LocksChanged);
            }
        }

        public void SendPacket(Packet packet)
        {
            if (packet == null || LocalUser == null)
                return;

            packet.SenderId = LocalUser.Id;

            switch (packet)
            {
                case CameraPosePacket cam:
                    lock (_stateLock)
                    {
                        LocalUser.TargetPosition = cam.Position;
                        LocalUser.CurrentPosition = cam.Position;
                        LocalUser.TargetOrientation = cam.Orientation;
                        LocalUser.CurrentOrientation = cam.Orientation;
                    }
                    break;
                case SelectionChangedPacket sel:
                    lock (_stateLock)
                    {
                        lock (LocalUser.Selection)
                        {
                            LocalUser.Selection.Clear();
                            if (sel.SelectedActorIds != null)
                                LocalUser.Selection.AddRange(sel.SelectedActorIds);
                        }
                    }
                    DispatchEvent(UsersChanged);
                    break;
                case GitStatePacket gitState:
                    ServerGitBranch = gitState.Branch;
                    ServerGitCommitSha = gitState.CommitSha;
                    DispatchEvent(GitStateChanged);
                    break;
                case UserStatusChangedPacket status:
                    lock (_stateLock)
                    {
                        LocalUser.Status = status.Status;
                    }
                    DispatchEvent(UsersChanged);
                    break;
                case ScriptDraftStatusPacket draft:
                    ApplyScriptDraftStatus(LocalUser, draft);
                    DispatchEvent(UsersChanged);
                    break;
                case SceneChecksumPacket checksum:
                    UpdateChecksumAndEvaluate(LocalUser.Id, checksum.Sequence, checksum.ChecksumSha256);
                    return;
            }

            if (IsSceneMutationPacket(packet))
                packet.Sequence = Interlocked.Increment(ref _sequence);

            Broadcast(packet);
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
            Broadcast(pkt);
        }

        public void LogActivity(string summary, bool broadcast = true)
        {
            if (string.IsNullOrWhiteSpace(summary) || LocalUser == null)
                return;

            DateTime now = DateTime.UtcNow;
            Feed.AddActivity(LocalUser.Id, LocalUser.Name, summary, now);

            if (broadcast && IsRunning)
            {
                Broadcast(new ActivityLogPacket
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
            if (LocalUser != null && userId == LocalUser.Id)
                return;

            ClientConnection client;
            lock (_stateLock)
            {
                _clients.TryGetValue(userId, out client);
            }

            if (client == null)
                return;

            string kickReason = string.IsNullOrWhiteSpace(reason) ? "Kicked by host" : reason;
            _ = Task.Run(async () =>
            {
                try
                {
                    byte[] frame = PacketFraming.EncodeFrame(new KickNoticePacket
                    {
                        SenderId = LocalUser?.Id ?? 1,
                        Reason = kickReason
                    });
                    await client.SendFrameAsync(frame, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore send errors while kicking.
                }
                finally
                {
                    DisconnectClient(client, kickReason);
                }
            });
        }

        public void SendToClient(int userId, Packet packet)
        {
            if (packet == null)
                return;

            ClientConnection client;
            lock (_stateLock)
            {
                if (!_isRunning || !_clients.TryGetValue(userId, out client))
                    return;
            }

            byte[] frame = PacketFraming.EncodeFrame(packet);
            client.EnqueueFrame(frame);
        }

        public void Broadcast(Packet packet, int excludeUserId = -1)
        {
            if (packet == null)
                return;

            ClientConnection[] targets;
            lock (_stateLock)
            {
                if (!_isRunning || _clients.Count == 0)
                    return;

                targets = _clients.Values.Where(c => c.UserId != excludeUserId).ToArray();
            }

            if (targets.Length == 0)
                return;

            byte[] frame = PacketFraming.EncodeFrame(packet);
            CancellationToken ct = _cts?.Token ?? CancellationToken.None;

            for (int i = 0; i < targets.Length; i++)
            {
                targets[i].EnqueueFrame(frame);
            }
        }

        public void Stop(string reason = "Session closed")
        {
            bool wasRunning;
            lock (_stateLock)
            {
                wasRunning = _isRunning;
                CleanupInternal();
            }

            if (wasRunning)
            {
                EmitLog($"Server stopped: {reason}");
                DispatchEvent(() => Disconnected?.Invoke(reason));
            }
        }

        public void Dispose()
        {
            Stop("Disposed");
        }

        private void CleanupInternal()
        {
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }

            foreach (ClientConnection c in _clients.Values)
            {
                c.Dispose();
            }

            _clients.Clear();
            _users.Clear();
            _locks.Clear();
            _checksums.Clear();
            Interlocked.Exchange(ref _sequence, 0);
            IsInSync = null;
            SyncHealthSummary = null;

            try { _cts?.Dispose(); } catch { }
            _cts = null;
            _listener = null;
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp = null;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    tcp.NoDelay = true;
                    _ = Task.Run(() => HandleClientAsync(tcp, ct));
                }
                catch (OperationCanceledException)
                {
                    tcp?.Close();
                    break;
                }
                catch (ObjectDisposedException)
                {
                    tcp?.Close();
                    break;
                }
                catch (Exception ex)
                {
                    tcp?.Close();
                    if (!ct.IsCancellationRequested)
                        EmitLog($"Accept error: {ex.Message}");
                }
            }
        }

        private async Task HandleClientAsync(TcpClient tcp, CancellationToken serverCt)
        {
            ClientConnection client = null;
            string disconnectReason = "Disconnected";
            try
            {
                NetworkStream stream = tcp.GetStream();
                Packet firstPacket;
                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
                {
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));
                    firstPacket = await PacketFraming.ReadFrameAsync(stream, handshakeCts.Token).ConfigureAwait(false);
                }

                if (!(firstPacket is HandshakeRequestPacket req))
                {
                    tcp.Close();
                    return;
                }

                string rejectReason = ValidateHandshake(req);
                if (rejectReason != null)
                {
                    byte[] rejectFrame = PacketFraming.EncodeFrame(new HandshakeResponsePacket
                    {
                        SenderId = LocalUser?.Id ?? 1,
                        Accepted = false,
                        RejectReason = rejectReason,
                        AssignedUserId = 0,
                        HostName = LocalUser?.Name ?? "Host",
                        ProtocolVersion = ProtocolConstants.ProtocolVersion
                    });
                    await PacketFraming.WriteFrameAsync(stream, rejectFrame, serverCt).ConfigureAwait(false);
                    tcp.Close();
                    EmitLog($"Rejected client '{req.Username}': {rejectReason}");
                    return;
                }

                int assignedId = Interlocked.Increment(ref _nextUserId);
                string cleanName = req.Username.Trim();
                var userInfo = new CollaboratorInfo
                {
                    Id = assignedId,
                    Name = cleanName,
                    Color = req.Color,
                    IsHost = false,
                    Status = UserActivityStatus.Editing,
                    TargetPosition = req.Position,
                    CurrentPosition = req.Position,
                    TargetOrientation = req.Orientation,
                    CurrentOrientation = req.Orientation
                };

                client = new ClientConnection(assignedId, tcp, stream);

                List<UserInfoDto> usersList;
                Dictionary<int, List<Guid>> locksByOwner;

                lock (_stateLock)
                {
                    if (!_isRunning)
                    {
                        client.Dispose();
                        return;
                    }

                    _users[assignedId] = userInfo;
                    _clients[assignedId] = client;

                    usersList = _users.Values.Select(u => u.ToDto()).ToList();
                    locksByOwner = new Dictionary<int, List<Guid>>();
                    foreach (KeyValuePair<Guid, int> kv in _locks)
                    {
                        if (!locksByOwner.TryGetValue(kv.Value, out List<Guid> list))
                        {
                            list = new List<Guid>();
                            locksByOwner[kv.Value] = list;
                        }
                        list.Add(kv.Key);
                    }
                }

                // 1. Handshake accepted
                string gitBranch = ServerGitBranch;
                string gitSha = ServerGitCommitSha;
                if (GitStateProvider != null)
                {
                    var gs = GitStateProvider();
                    gitBranch = gs.Branch;
                    gitSha = gs.CommitSha;
                }

                await client.SendFrameAsync(PacketFraming.EncodeFrame(new HandshakeResponsePacket
                {
                    SenderId = LocalUser.Id,
                    Accepted = true,
                    RejectReason = null,
                    AssignedUserId = assignedId,
                    HostName = LocalUser.Name,
                    ProtocolVersion = ProtocolConstants.ProtocolVersion,
                    IsDedicatedServer = false,
                    ServerHasState = true,
                    GitBranch = gitBranch,
                    GitCommitSha = gitSha
                }), serverCt).ConfigureAwait(false);

                // 2. Full users list
                await client.SendFrameAsync(PacketFraming.EncodeFrame(new UsersListPacket
                {
                    SenderId = LocalUser.Id,
                    Users = usersList
                }), serverCt).ConfigureAwait(false);

                // 3. Active edit locks
                foreach (KeyValuePair<int, List<Guid>> kv in locksByOwner)
                {
                    await client.SendFrameAsync(PacketFraming.EncodeFrame(new EditLockStatePacket
                    {
                        SenderId = LocalUser.Id,
                        OwnerUserId = kv.Key,
                        ActorIds = kv.Value.ToArray(),
                        Locked = true
                    }), serverCt).ConfigureAwait(false);
                }

                // 4. Broadcast join to others and update local UI
                Broadcast(new UserJoinedPacket
                {
                    SenderId = LocalUser.Id,
                    User = userInfo.ToDto()
                }, excludeUserId: assignedId);

                DispatchEvent(UsersChanged);
                EmitLog($"User '{cleanName}' (Id={assignedId}) joined.");

                // 5. Capture and send scene snapshot on main thread
                if (CaptureSceneSnapshotProvider != null)
                {
                    List<SceneEntryDto> scenes = await InvokeOnMainThreadAsync(CaptureSceneSnapshotProvider).ConfigureAwait(false);
                    await client.SendFrameAsync(PacketFraming.EncodeFrame(new SceneSnapshotPacket
                    {
                        SenderId = LocalUser.Id,
                        Sequence = LastAppliedSequence,
                        Scenes = scenes ?? new List<SceneEntryDto>(),
                        IsResync = false
                    }), serverCt).ConfigureAwait(false);
                }

                // 6. Send script manifest if available
                if (ScriptManifestProvider != null)
                {
                    ScriptManifestPacket manifest = await InvokeOnMainThreadAsync(ScriptManifestProvider).ConfigureAwait(false);
                    if (manifest != null)
                    {
                        manifest.SenderId = LocalUser.Id;
                        await client.SendFrameAsync(PacketFraming.EncodeFrame(manifest), serverCt).ConfigureAwait(false);
                    }
                }

                client.StartSendLoop(serverCt);

                // 7. Receive loop
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCt, client.Cts.Token))
                {
                    while (!linked.IsCancellationRequested)
                    {
                        Packet packet = await PacketFraming.ReadFrameAsync(client.Stream, linked.Token).ConfigureAwait(false);
                        if (packet == null)
                        {
                            disconnectReason = "Connection closed";
                            break;
                        }

                        Interlocked.Exchange(ref client.LastReceivedTickMs, Environment.TickCount64);
                        await HandleClientPacketAsync(client, packet).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                disconnectReason = "Session closed";
            }
            catch (Exception ex)
            {
                disconnectReason = ex.Message;
            }
            finally
            {
                if (client != null)
                    DisconnectClient(client, disconnectReason);
                else
                    try { tcp.Close(); } catch { }
            }
        }

        private string ValidateHandshake(HandshakeRequestPacket req)
        {
            if (req.ProtocolVersion != ProtocolConstants.ProtocolVersion)
                return $"Protocol version mismatch (server={ProtocolConstants.ProtocolVersion}, client={req.ProtocolVersion}).";

            if (!string.IsNullOrEmpty(Config.Password) && !string.Equals(req.Password, Config.Password, StringComparison.Ordinal))
                return "Invalid session password.";

            if (string.IsNullOrWhiteSpace(req.Username))
                return "Username cannot be empty.";

            string trimmed = req.Username.Trim();
            lock (_stateLock)
            {
                foreach (CollaboratorInfo user in _users.Values)
                {
                    if (string.Equals(user.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                        return $"Username '{trimmed}' is already in use.";
                }
            }

            return null;
        }

        private async Task HandleClientPacketAsync(ClientConnection client, Packet packet)
        {
            packet.SenderId = client.UserId;
            if (IsSceneMutationPacket(packet))
                packet.Sequence = Interlocked.Increment(ref _sequence);

            switch (packet)
            {
                case HeartbeatPongPacket pong:
                {
                    long rttMs = Math.Max(0, (DateTime.UtcNow.Ticks - pong.TimestampUtcTicks) / TimeSpan.TicksPerMillisecond);
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                            user.LastPingMs = (int)Math.Min(int.MaxValue, rttMs);
                    }
                    break;
                }

                case EditLockRequestPacket lockReq:
                    HandleEditLockRequest(client, lockReq);
                    break;

                case ResyncRequestPacket:
                    if (CaptureSceneSnapshotProvider != null)
                    {
                        List<SceneEntryDto> scenes = await InvokeOnMainThreadAsync(CaptureSceneSnapshotProvider).ConfigureAwait(false);
                        SendToClient(client.UserId, new SceneSnapshotPacket
                        {
                            SenderId = LocalUser.Id,
                            Sequence = LastAppliedSequence,
                            Scenes = scenes ?? new List<SceneEntryDto>(),
                            IsResync = true
                        });
                    }
                    break;

                case SceneChecksumPacket checksum:
                    UpdateChecksumAndEvaluate(client.UserId, checksum.Sequence, checksum.ChecksumSha256);
                    break;

                case SaveRequestPacket saveReq:
                {
                    string requester = string.IsNullOrWhiteSpace(saveReq.RequestedBy) ? GetUserName(client.UserId) : saveReq.RequestedBy;
                    bool saved = false;
                    if (OnSaveRequested != null)
                        saved = await InvokeOnMainThreadAsync(() => OnSaveRequested(requester)).ConfigureAwait(false);

                    Broadcast(new SaveStatusPacket
                    {
                        SenderId = LocalUser.Id,
                        Success = saved,
                        Message = saved ? $"Scene saved (requested by {requester})." : "Host failed to save scene."
                    });
                    DispatchEvent(() => PacketReceived?.Invoke(saveReq, client.UserId));
                    break;
                }

                case ScriptCommitRequestPacket commitReq:
                    if (OnScriptCommitRequested != null)
                        await OnScriptCommitRequested(client.UserId, commitReq).ConfigureAwait(false);
                    break;

                case ScriptPullRequestPacket pullReq:
                    if (OnScriptPullRequested != null)
                        await OnScriptPullRequested(client.UserId, pullReq).ConfigureAwait(false);
                    break;

                case GitStatePacket:
                    // Host-authoritative in P2P mode; ignore client-sent GitStatePacket.
                    break;

                case ScriptDraftStatusPacket draftStatus:
                {
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                            ApplyScriptDraftStatus(user, draftStatus);
                    }
                    Broadcast(draftStatus, excludeUserId: client.UserId);
                    DispatchEvent(UsersChanged);
                    DispatchEvent(() => PacketReceived?.Invoke(draftStatus, client.UserId));
                    break;
                }

                case ChatMessagePacket chat:
                {
                    string name = GetUserName(client.UserId);
                    NetColor color = GetUserColor(client.UserId);
                    chat.UserId = client.UserId;
                    chat.Username = name;
                    chat.Color = color;
                    DateTime ts = chat.TimestampUtcTicks > 0 ? new DateTime(chat.TimestampUtcTicks, DateTimeKind.Utc) : DateTime.UtcNow;
                    Feed.AddChat(client.UserId, name, color, chat.Message, ts);
                    Broadcast(chat, excludeUserId: client.UserId);
                    DispatchEvent(() => PacketReceived?.Invoke(chat, client.UserId));
                    break;
                }

                case ActivityLogPacket activity:
                {
                    string name = GetUserName(client.UserId);
                    activity.UserId = client.UserId;
                    activity.Username = name;
                    DateTime ts = activity.TimestampUtcTicks > 0 ? new DateTime(activity.TimestampUtcTicks, DateTimeKind.Utc) : DateTime.UtcNow;
                    Feed.AddActivity(client.UserId, name, activity.Summary, ts);
                    Broadcast(activity, excludeUserId: client.UserId);
                    DispatchEvent(() => PacketReceived?.Invoke(activity, client.UserId));
                    break;
                }

                case CameraPosePacket cam:
                {
                    cam.UserId = client.UserId;
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                        {
                            user.TargetPosition = cam.Position;
                            user.TargetOrientation = cam.Orientation;
                            user.CurrentPosition = cam.Position;
                            user.CurrentOrientation = cam.Orientation;
                        }
                    }
                    Broadcast(cam, excludeUserId: client.UserId);
                    DispatchEvent(() => PacketReceived?.Invoke(cam, client.UserId));
                    break;
                }

                case SelectionChangedPacket sel:
                {
                    sel.UserId = client.UserId;
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                        {
                            lock (user.Selection)
                            {
                                user.Selection.Clear();
                                if (sel.SelectedActorIds != null)
                                    user.Selection.AddRange(sel.SelectedActorIds);
                            }
                        }
                    }
                    Broadcast(sel, excludeUserId: client.UserId);
                    DispatchEvent(UsersChanged);
                    DispatchEvent(() => PacketReceived?.Invoke(sel, client.UserId));
                    break;
                }

                case UserStatusChangedPacket status:
                {
                    status.UserId = client.UserId;
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                            user.Status = status.Status;
                    }
                    Broadcast(status, excludeUserId: client.UserId);
                    DispatchEvent(UsersChanged);
                    DispatchEvent(() => PacketReceived?.Invoke(status, client.UserId));
                    break;
                }

                default:
                    Broadcast(packet, excludeUserId: client.UserId);
                    DispatchEvent(() => PacketReceived?.Invoke(packet, client.UserId));
                    break;
            }
        }

        private void HandleEditLockRequest(ClientConnection client, EditLockRequestPacket req)
        {
            if (req.ActorIds == null || req.ActorIds.Length == 0)
                return;

            List<Guid> changed = new List<Guid>();
            List<Guid> denied = new List<Guid>();
            int conflictHolderId = 0;
            string conflictHolderName = null;

            lock (_stateLock)
            {
                if (req.Acquire)
                {
                    for (int i = 0; i < req.ActorIds.Length; i++)
                    {
                        Guid actorId = req.ActorIds[i];
                        if (actorId == Guid.Empty)
                            continue;

                        if (_locks.TryGetValue(actorId, out int ownerId) && ownerId != client.UserId)
                        {
                            denied.Add(actorId);
                            if (conflictHolderId == 0)
                            {
                                conflictHolderId = ownerId;
                                conflictHolderName = _users.TryGetValue(ownerId, out CollaboratorInfo owner) ? owner.Name : $"User {ownerId}";
                            }
                        }
                        else
                        {
                            if (!_locks.TryGetValue(actorId, out int existing) || existing != client.UserId)
                            {
                                _locks[actorId] = client.UserId;
                                changed.Add(actorId);
                            }
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < req.ActorIds.Length; i++)
                    {
                        Guid actorId = req.ActorIds[i];
                        if (_locks.TryGetValue(actorId, out int ownerId) && ownerId == client.UserId)
                        {
                            _locks.Remove(actorId);
                            changed.Add(actorId);
                        }
                    }
                }
            }

            if (changed.Count > 0)
            {
                Broadcast(new EditLockStatePacket
                {
                    SenderId = LocalUser.Id,
                    OwnerUserId = client.UserId,
                    ActorIds = changed.ToArray(),
                    Locked = req.Acquire
                });
                DispatchEvent(LocksChanged);
            }

            if (denied.Count > 0)
            {
                SendToClient(client.UserId, new EditLockDeniedPacket
                {
                    SenderId = LocalUser.Id,
                    ActorIds = denied.ToArray(),
                    HolderUserId = conflictHolderId,
                    HolderName = conflictHolderName
                });
            }
        }

        private void DisconnectClient(ClientConnection client, string reason)
        {
            bool removed;
            int remainingClients;
            string userName = $"User {client.UserId}";
            List<Guid> releasedLocks = new List<Guid>();

            lock (_stateLock)
            {
                removed = _clients.Remove(client.UserId);
                remainingClients = _clients.Count;
                _checksums.Remove(client.UserId);
                if (_users.TryGetValue(client.UserId, out CollaboratorInfo info))
                {
                    userName = info.Name;
                    _users.Remove(client.UserId);
                }

                if (_locks.Count > 0)
                {
                    foreach (KeyValuePair<Guid, int> kv in _locks)
                    {
                        if (kv.Value == client.UserId)
                            releasedLocks.Add(kv.Key);
                    }
                    for (int i = 0; i < releasedLocks.Count; i++)
                        _locks.Remove(releasedLocks[i]);
                }
            }

            client.Dispose();

            if (!removed)
                return;

            if (releasedLocks.Count > 0)
            {
                Broadcast(new EditLockStatePacket
                {
                    SenderId = LocalUser?.Id ?? 1,
                    OwnerUserId = client.UserId,
                    ActorIds = releasedLocks.ToArray(),
                    Locked = false
                });
                DispatchEvent(LocksChanged);
            }

            Broadcast(new UserLeftPacket
            {
                SenderId = LocalUser?.Id ?? 1,
                UserId = client.UserId,
                Reason = reason
            });

            DispatchEvent(UsersChanged);
            EmitLog($"User '{userName}' (Id={client.UserId}) left: {reason}");

            if (remainingClients == 0)
            {
                IsInSync = null;
                SyncHealthSummary = null;
                DispatchEvent(SyncHealthChanged);
            }
            else
            {
                EvaluateSyncHealth();
            }
        }

        private async Task HeartbeatLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int interval = Math.Max(500, Config?.HeartbeatIntervalMs ?? 5000);
                    await Task.Delay(interval, ct).ConfigureAwait(false);

                    long nowTick = Environment.TickCount64;
                    int timeout = Math.Max(interval * 2, Config?.HeartbeatTimeoutMs ?? 15000);
                    ClientConnection[] snapshot;

                    lock (_stateLock)
                    {
                        if (!_isRunning)
                            break;
                        snapshot = _clients.Values.ToArray();
                    }

                    byte[] pingFrame = PacketFraming.EncodeFrame(new HeartbeatPingPacket
                    {
                        SenderId = LocalUser?.Id ?? 1,
                        TimestampUtcTicks = DateTime.UtcNow.Ticks
                    });

                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        ClientConnection client = snapshot[i];
                        long lastRx = Interlocked.Read(ref client.LastReceivedTickMs);
                        if (nowTick - lastRx > timeout)
                        {
                            DisconnectClient(client, "Heartbeat timeout");
                            continue;
                        }

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await client.SendFrameAsync(pingFrame, ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Handled by receive/next heartbeat tick.
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    EmitLog($"Heartbeat loop error: {ex.Message}");
                }
            }
        }

        private Task<T> InvokeOnMainThreadAsync<T>(Func<T> func)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _dispatch(() =>
            {
                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        private static void ApplyScriptDraftStatus(CollaboratorInfo user, ScriptDraftStatusPacket draft)
        {
            if (user == null || draft == null || string.IsNullOrEmpty(draft.RelativePath))
                return;

            lock (user.EditingScripts)
            {
                if (draft.IsEditing)
                    user.EditingScripts.Add(draft.RelativePath);
                else
                    user.EditingScripts.Remove(draft.RelativePath);
            }
        }

        private string GetUserName(int userId)
        {
            lock (_stateLock)
            {
                return _users.TryGetValue(userId, out CollaboratorInfo u) ? u.Name : $"User {userId}";
            }
        }

        private NetColor GetUserColor(int userId)
        {
            lock (_stateLock)
            {
                return _users.TryGetValue(userId, out CollaboratorInfo u) ? u.Color : new NetColor(1f, 1f, 1f, 1f);
            }
        }

        private void DispatchEvent(Action action)
        {
            if (action == null)
                return;

            _dispatch(action);
        }

        private void UpdateChecksumAndEvaluate(int userId, long sequence, string checksum)
        {
            if (string.IsNullOrEmpty(checksum))
                return;

            lock (_stateLock)
            {
                _checksums[userId] = (sequence, checksum);
            }

            EvaluateSyncHealth();
        }

        private void EvaluateSyncHealth()
        {
            if (LocalUser == null)
                return;

            bool inSync;
            string summary;
            long expectedSeq;
            string expectedChecksum;

            lock (_stateLock)
            {
                if (_clients.Count == 0)
                    return;

                if (!_checksums.TryGetValue(LocalUser.Id, out (long Sequence, string Checksum) hostEntry) || string.IsNullOrEmpty(hostEntry.Checksum))
                    return;

                expectedSeq = hostEntry.Sequence;
                expectedChecksum = hostEntry.Checksum;

                int compared = 0;
                List<string> mismatchedUsers = null;

                foreach (KeyValuePair<int, (long Sequence, string Checksum)> kv in _checksums)
                {
                    if (kv.Key == LocalUser.Id || !_clients.ContainsKey(kv.Key))
                        continue;

                    if (kv.Value.Sequence != hostEntry.Sequence)
                        continue;

                    compared++;
                    if (!string.Equals(kv.Value.Checksum, hostEntry.Checksum, StringComparison.OrdinalIgnoreCase))
                    {
                        if (mismatchedUsers == null)
                            mismatchedUsers = new List<string>();
                        string name = _users.TryGetValue(kv.Key, out CollaboratorInfo u) ? u.Name : $"User {kv.Key}";
                        mismatchedUsers.Add(name);
                    }
                }

                if (compared == 0)
                    return;

                inSync = mismatchedUsers == null || mismatchedUsers.Count == 0;
                summary = inSync
                    ? $"In sync (seq {expectedSeq})"
                    : $"Drift detected: {string.Join(", ", mismatchedUsers)} (seq {expectedSeq})";
            }

            IsInSync = inSync;
            SyncHealthSummary = summary;
            DispatchEvent(SyncHealthChanged);

            Broadcast(new SyncHealthPacket
            {
                SenderId = LocalUser.Id,
                InSync = inSync,
                Summary = summary,
                ExpectedSequence = expectedSeq,
                ExpectedChecksum = expectedChecksum
            });
        }

        private static bool IsSceneMutationPacket(Packet packet)
        {
            if (packet is ActorTransformPacket transform)
                return transform.IsFinal;

            return packet is ActorSpawnedPacket
                || packet is ActorDeletedPacket
                || packet is ActorParentChangedPacket
                || packet is ActorOrderChangedPacket
                || packet is ActorNameChangedPacket
                || packet is ActorActiveChangedPacket
                || packet is ActorPropertiesPacket
                || packet is ScriptAddedPacket
                || packet is ScriptRemovedPacket
                || packet is ScriptPropertiesPacket
                || packet is ActorPrefabLinkPacket
                || packet is SceneLifecyclePacket
                || packet is TerrainPatchPacket;
        }

        private void EmitLog(string message)
        {
            DispatchEvent(() => LogMessage?.Invoke(message));
        }
    }
}
