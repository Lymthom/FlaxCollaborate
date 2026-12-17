using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Server
{
    public sealed class DedicatedRoomServer : IDisposable
    {
        private sealed class ClientConnection : IDisposable
        {
            public readonly int UserId;
            public readonly TcpClient Tcp;
            public readonly NetworkStream Stream;
            public readonly SemaphoreSlim WriteLock = new SemaphoreSlim(1, 1);
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public readonly object DeliveryLock = new object();
            public bool ReadyForBroadcast;
            public readonly Queue<byte[]> PendingBroadcasts = new Queue<byte[]>();
            private readonly ConcurrentQueue<byte[]> _sendQueue = new ConcurrentQueue<byte[]>();
            private readonly SemaphoreSlim _sendSignal = new SemaphoreSlim(0);
            private int _sendLoopStarted;
            public readonly long ConnectedTickMs;
            public long LastReceivedTickMs;
            public int DisposedFlag;

            public ClientConnection(int userId, TcpClient tcp, NetworkStream stream)
            {
                UserId = userId;
                Tcp = tcp;
                Stream = stream;
                long now = Environment.TickCount64;
                ConnectedTickMs = now;
                LastReceivedTickMs = now;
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
                            // Read loop handles disconnect.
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

        private readonly Action<string> _log;
        private readonly object _stateLock = new object();
        private readonly object _broadcastSeqLock = new object();
        private readonly Dictionary<int, CollaboratorInfo> _users = new Dictionary<int, CollaboratorInfo>();
        private readonly Dictionary<int, ClientConnection> _clients = new Dictionary<int, ClientConnection>();
        private readonly Dictionary<Guid, int> _locks = new Dictionary<Guid, int>();
        private readonly Dictionary<int, (long Sequence, string Checksum, int SceneCount, int ActorCount)> _userChecksums =
            new Dictionary<int, (long Sequence, string Checksum, int SceneCount, int ActorCount)>();

        private ServerConfig _config;
        private RoomStateStore _store;
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptTask;
        private Task _watchdogTask;
        private int _nextUserId = 1;
        private bool _isRunning;
        private long _lastCheckpointRequestTickMs;

        public DedicatedRoomServer(Action<string> log = null)
        {
            _log = log ?? (msg => Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] {msg}"));
        }

        public int BoundPort { get; private set; }

        public bool IsRunning
        {
            get
            {
                lock (_stateLock)
                    return _isRunning;
            }
        }

        public Task<(bool Success, string Error)> StartAsync(ServerConfig config, IPAddress bindOverride = null)
        {
            if (config == null)
                return Task.FromResult((false, "ServerConfig cannot be null."));

            lock (_stateLock)
            {
                if (_isRunning)
                    return Task.FromResult((false, "Server is already running."));

                try
                {
                    _config = config;
                    _store = new RoomStateStore(config.DataDir);
                    _store.LoadFromDisk();

                    IPAddress bindIp = bindOverride;
                    if (bindIp == null)
                    {
                        if (!IPAddress.TryParse(config.BindAddress, out bindIp))
                            bindIp = IPAddress.Any;
                    }

                    _nextUserId = 1;
                    _users.Clear();
                    _clients.Clear();
                    _locks.Clear();
                    _userChecksums.Clear();
                    _lastCheckpointRequestTickMs = Environment.TickCount64;

                    _listener = new TcpListener(bindIp, config.Port);
                    _listener.Start();
                    BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

                    _cts = new CancellationTokenSource();
                    _isRunning = true;

                    _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
                    _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));

                    var summary = _store.GetSummary();
                    EmitLog($"Dedicated server listening on {bindIp}:{BoundPort} (data: '{config.DataDir}', scenes: {summary.SceneCount}, journal: {summary.JournalCount}, scripts: {summary.ScriptCount}).");
                    return Task.FromResult((true, (string)null));
                }
                catch (Exception ex)
                {
                    CleanupInternal();
                    return Task.FromResult((false, ex.Message));
                }
            }
        }

        public void Stop(string reason = "Server shutting down")
        {
            List<ClientConnection> clientsToClose;
            CancellationTokenSource ctsToCancel;
            TcpListener listenerToStop;

            lock (_stateLock)
            {
                if (!_isRunning)
                    return;

                _isRunning = false;
                clientsToClose = _clients.Values.ToList();
                _clients.Clear();
                _users.Clear();
                _locks.Clear();
                _userChecksums.Clear();
                ctsToCancel = _cts;
                _cts = null;
                listenerToStop = _listener;
                _listener = null;
                BoundPort = 0;
            }

            if (!string.IsNullOrEmpty(reason) && clientsToClose.Count > 0)
            {
                byte[] noticeFrame = PacketFraming.EncodeFrame(new KickNoticePacket { SenderId = 0, Reason = reason });
                foreach (ClientConnection client in clientsToClose)
                {
                    try
                    {
                        client.SendFrameAsync(noticeFrame, CancellationToken.None).Wait(250);
                    }
                    catch { }
                }
            }

            try { ctsToCancel?.Cancel(); } catch { }
            try { listenerToStop?.Stop(); } catch { }
            foreach (ClientConnection client in clientsToClose)
                client.Dispose();
            try { ctsToCancel?.Dispose(); } catch { }

            EmitLog($"Server stopped ({reason}).");
        }

        public void Dispose()
        {
            Stop("Server disposed");
        }

        public IReadOnlyList<CollaboratorInfo> GetUsersSnapshot()
        {
            lock (_stateLock)
                return _users.Values.ToArray();
        }

        public string GetStatusSummary()
        {
            int userCount;
            int lockCount;
            bool running;
            int port;
            lock (_stateLock)
            {
                running = _isRunning;
                port = BoundPort;
                userCount = _users.Count;
                lockCount = _locks.Count;
            }

            (int SceneCount, int JournalCount, int ScriptCount, string SeededBy, DateTime? LastUpdatedUtc) s =
                _store != null ? _store.GetSummary() : (0, 0, 0, string.Empty, (DateTime?)null);
            string updated = s.LastUpdatedUtc.HasValue ? s.LastUpdatedUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") : "never";
            return $"Running={running}, Port={port}, Users={userCount}, Locks={lockCount}, Scenes={s.SceneCount}, Journal={s.JournalCount}, Scripts={s.ScriptCount}, SeededBy='{s.SeededBy}', LastUpdated={updated}";
        }

        public bool KickUser(int userId, string reason = "Kicked by server admin")
        {
            ClientConnection target;
            string name;
            lock (_stateLock)
            {
                if (!_clients.TryGetValue(userId, out target))
                    return false;
                name = _users.TryGetValue(userId, out CollaboratorInfo u) ? u.Name : $"User {userId}";
            }

            try
            {
                byte[] frame = PacketFraming.EncodeFrame(new KickNoticePacket { SenderId = 0, Reason = reason ?? "Kicked by server admin" });
                target.SendFrameAsync(frame, CancellationToken.None).Wait(500);
            }
            catch { }

            DisconnectClient(target, reason ?? "Kicked by server admin");
            EmitLog($"Kicked user {name} (#{userId}): {reason}");
            return true;
        }

        public bool KickUserByName(string username, string reason = "Kicked by server admin")
        {
            if (string.IsNullOrWhiteSpace(username))
                return false;

            int targetId = -1;
            lock (_stateLock)
            {
                foreach (CollaboratorInfo user in _users.Values)
                {
                    if (string.Equals(user.Name, username.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        targetId = user.Id;
                        break;
                    }
                }
            }

            return targetId > 0 && KickUser(targetId, reason);
        }

        public bool RequestCheckpoint(string reason = "Admin checkpoint")
        {
            ClientConnection target = SelectCheckpointClient();
            if (target == null)
                return false;

            _lastCheckpointRequestTickMs = Environment.TickCount64;
            SendToClient(target, new ServerSeedRequestPacket
            {
                SenderId = 0,
                IsInitialSeed = false,
                Reason = reason ?? "Checkpoint",
                TargetSequence = _store != null ? _store.CurrentSequence : 0
            });

            string name = GetUserName(target.UserId);
            EmitLog($"Requested checkpoint from {name} (#{target.UserId}): {reason}");
            return true;
        }

        public void ResetState()
        {
            _store?.ResetAll();
            lock (_stateLock)
                _userChecksums.Clear();
            EmitLog("Room state reset on disk (snapshot, journal, scripts cleared).");
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        EmitLog($"Accept error: {ex.Message}");
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }

                _ = Task.Run(() => HandleNewConnectionAsync(tcp, ct), ct);
            }
        }

        private async Task HandleNewConnectionAsync(TcpClient tcp, CancellationToken ct)
        {
            NetworkStream stream = null;
            ClientConnection conn = null;

            try
            {
                tcp.NoDelay = true;
                stream = tcp.GetStream();

                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));

                Packet first = await PacketFraming.ReadFrameAsync(stream, handshakeCts.Token).ConfigureAwait(false);
                if (!(first is HandshakeRequestPacket req))
                {
                    await SendHandshakeRejectAsync(stream, "Expected HandshakeRequest.", ct).ConfigureAwait(false);
                    tcp.Close();
                    return;
                }

                if (req.ProtocolVersion != ProtocolConstants.ProtocolVersion)
                {
                    await SendHandshakeRejectAsync(
                        stream,
                        $"Protocol mismatch: server={ProtocolConstants.ProtocolVersion}, client={req.ProtocolVersion}.",
                        ct).ConfigureAwait(false);
                    tcp.Close();
                    return;
                }

                if (!string.IsNullOrEmpty(_config.Password) && !string.Equals(_config.Password, req.Password ?? string.Empty, StringComparison.Ordinal))
                {
                    await SendHandshakeRejectAsync(stream, "Invalid server password.", ct).ConfigureAwait(false);
                    tcp.Close();
                    return;
                }

                string username = string.IsNullOrWhiteSpace(req.Username) ? $"User{_nextUserId}" : req.Username.Trim();
                int assignedId = 0;
                CollaboratorInfo newUser = null;
                List<UserInfoDto> existingUsersDto = null;
                List<EditLockStatePacket> existingLockPackets = null;
                bool duplicateName = false;

                lock (_stateLock)
                {
                    if (!_isRunning)
                    {
                        tcp.Close();
                        return;
                    }

                    duplicateName = _users.Values.Any(u => string.Equals(u.Name, username, StringComparison.OrdinalIgnoreCase));
                    if (!duplicateName)
                    {
                        assignedId = _nextUserId++;
                        newUser = new CollaboratorInfo
                        {
                            Id = assignedId,
                            Name = username,
                            Color = req.Color,
                            IsHost = false,
                            Status = UserActivityStatus.Editing,
                            TargetPosition = req.Position,
                            CurrentPosition = req.Position,
                            TargetOrientation = req.Orientation,
                            CurrentOrientation = req.Orientation
                        };

                        conn = new ClientConnection(assignedId, tcp, stream);
                        _users[assignedId] = newUser;
                        _clients[assignedId] = conn;

                        existingUsersDto = _users.Values.Select(u => u.ToDto()).ToList();
                        existingLockPackets = BuildLockPacketsLocked();
                    }
                }

                if (duplicateName)
                {
                    await SendHandshakeRejectAsync(stream, $"Username '{username}' is already connected.", ct).ConfigureAwait(false);
                    tcp.Close();
                    return;
                }

                bool hasState = _store.HasSceneSnapshot;
                var (gitBranch, gitCommitSha) = _store.GetGitState();

                // 1. HandshakeResponse
                await SendDirectAsync(conn, new HandshakeResponsePacket
                {
                    SenderId = 0,
                    Accepted = true,
                    AssignedUserId = assignedId,
                    HostName = "Dedicated Server",
                    ProtocolVersion = ProtocolConstants.ProtocolVersion,
                    IsDedicatedServer = true,
                    ServerHasState = hasState,
                    GitBranch = gitBranch,
                    GitCommitSha = gitCommitSha
                }, ct).ConfigureAwait(false);

                // 2. UsersList + active EditLockStates
                await SendDirectAsync(conn, new UsersListPacket
                {
                    SenderId = 0,
                    Users = existingUsersDto
                }, ct).ConfigureAwait(false);

                for (int i = 0; i < existingLockPackets.Count; i++)
                    await SendDirectAsync(conn, existingLockPackets[i], ct).ConfigureAwait(false);

                // 3. Broadcast UserJoined to existing clients
                Broadcast(new UserJoinedPacket
                {
                    SenderId = 0,
                    User = newUser.ToDto()
                }, excludeUserId: assignedId);

                // 4. Scene/Script catch-up or initial seed request
                long maxJournalSeq = 0;
                if (hasState)
                {
                    _store.GetSnapshotAndJournal(out List<SceneEntryDto> scenes, out long snapshotSeq, out List<byte[]> journalFrames);
                    maxJournalSeq = snapshotSeq;
                    if (journalFrames.Count > 0)
                    {
                        long lastFrameSeq = PacketFraming.ReadFrameSequence(journalFrames[journalFrames.Count - 1]);
                        if (lastFrameSeq > maxJournalSeq)
                            maxJournalSeq = lastFrameSeq;
                    }

                    await SendDirectAsync(conn, new SceneSnapshotPacket
                    {
                        SenderId = 0,
                        Sequence = snapshotSeq,
                        Scenes = scenes,
                        IsResync = false
                    }, ct).ConfigureAwait(false);

                    for (int i = 0; i < journalFrames.Count; i++)
                        await conn.SendFrameAsync(journalFrames[i], ct).ConfigureAwait(false);

                    ScriptManifestPacket manifest = _store.BuildScriptManifest(ResolveActiveEditors);
                    manifest.SenderId = 0;
                    await SendDirectAsync(conn, manifest, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendDirectAsync(conn, new ServerSeedRequestPacket
                    {
                        SenderId = 0,
                        IsInitialSeed = true,
                        Reason = "Server room is empty"
                    }, ct).ConfigureAwait(false);
                }

                await DrainPendingBroadcastsAndMarkReadyAsync(conn, maxJournalSeq, ct).ConfigureAwait(false);

                EmitLog($"User '{username}' (#{assignedId}) joined from {tcp.Client.RemoteEndPoint}.");
                await ClientReadLoopAsync(conn, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (conn != null)
                    DisconnectClient(conn, "Server shutting down");
                else
                    try { tcp.Close(); } catch { }
            }
            catch (Exception ex)
            {
                if (conn != null)
                    DisconnectClient(conn, ex.Message);
                else
                {
                    try { stream?.Close(); } catch { }
                    try { tcp.Close(); } catch { }
                }
            }
        }

        private async Task ClientReadLoopAsync(ClientConnection client, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, client.Cts.Token);
            try
            {
                while (!linked.Token.IsCancellationRequested)
                {
                    Packet packet = await PacketFraming.ReadFrameAsync(client.Stream, linked.Token).ConfigureAwait(false);
                    if (packet == null)
                    {
                        DisconnectClient(client, "Disconnected");
                        break;
                    }

                    client.LastReceivedTickMs = Environment.TickCount64;
                    HandleClientPacket(client, packet);
                }
            }
            catch (OperationCanceledException)
            {
                DisconnectClient(client, "Disconnected");
            }
            catch (Exception ex)
            {
                DisconnectClient(client, ex.Message);
            }
        }

        private void HandleClientPacket(ClientConnection client, Packet packet)
        {
            packet.SenderId = client.UserId;

            switch (packet)
            {
                case HeartbeatPingPacket ping:
                {
                    SendToClient(client, new HeartbeatPongPacket
                    {
                        SenderId = 0,
                        TimestampUtcTicks = ping.TimestampUtcTicks
                    });
                    break;
                }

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
                {
                    lock (_stateLock)
                        _userChecksums.Remove(client.UserId);

                    lock (client.DeliveryLock)
                        client.ReadyForBroadcast = false;

                    try
                    {
                        _store.GetSnapshotAndJournal(out List<SceneEntryDto> scenes, out long snapshotSeq, out List<byte[]> journalFrames);
                        long maxJournalSeq = snapshotSeq;
                        if (journalFrames.Count > 0)
                        {
                            long lastFrameSeq = PacketFraming.ReadFrameSequence(journalFrames[journalFrames.Count - 1]);
                            if (lastFrameSeq > maxJournalSeq)
                                maxJournalSeq = lastFrameSeq;
                        }

                        byte[] snapshotFrame = PacketFraming.EncodeFrame(new SceneSnapshotPacket
                        {
                            SenderId = 0,
                            Sequence = snapshotSeq,
                            Scenes = scenes,
                            IsResync = true
                        });

                        ScriptManifestPacket manifest = _store.BuildScriptManifest(ResolveActiveEditors);
                        manifest.SenderId = 0;
                        byte[] manifestFrame = PacketFraming.EncodeFrame(manifest);

                        lock (client.DeliveryLock)
                        {
                            client.EnqueueFrame(snapshotFrame);
                            for (int i = 0; i < journalFrames.Count; i++)
                                client.EnqueueFrame(journalFrames[i]);
                            client.EnqueueFrame(manifestFrame);

                            while (client.PendingBroadcasts.Count > 0)
                            {
                                byte[] pending = client.PendingBroadcasts.Dequeue();
                                long seq = PacketFraming.ReadFrameSequence(pending);
                                if (seq > 0 && seq <= maxJournalSeq)
                                    continue;
                                client.EnqueueFrame(pending);
                            }

                            client.ReadyForBroadcast = true;
                        }
                    }
                    catch
                    {
                        lock (client.DeliveryLock)
                            client.ReadyForBroadcast = true;
                        throw;
                    }
                    break;
                }

                case SceneSnapshotUploadPacket upload:
                {
                    string uploaderName = GetUserName(client.UserId);
                    if (upload.ResetRoom || !_store.HasSceneSnapshot)
                    {
                        string branch = upload.UpdateGitBase ? (upload.GitBranch ?? string.Empty) : null;
                        string sha = upload.UpdateGitBase ? (upload.GitCommitSha ?? string.Empty) : null;
                        long seq = _store.SaveSnapshotAndResetJournal(upload.Scenes, uploaderName, branch, sha);
                        lock (_stateLock)
                            _userChecksums.Clear();

                        EmitLog($"Saved scene snapshot ({upload.Scenes?.Count ?? 0} scenes) from '{uploaderName}' (ResetRoom={upload.ResetRoom}, seq={seq}).");

                        if (upload.ResetRoom)
                        {
                            _store.GetSnapshotAndJournal(out List<SceneEntryDto> savedScenes, out long savedSeq, out _);
                            Broadcast(new SceneSnapshotPacket
                            {
                                SenderId = 0,
                                Sequence = savedSeq,
                                Scenes = savedScenes,
                                IsResync = true
                            }, excludeUserId: client.UserId);

                            SendToClient(client, new SyncHealthPacket
                            {
                                SenderId = 0,
                                InSync = true,
                                Summary = "Room reset",
                                ExpectedSequence = seq
                            });
                        }

                        if (upload.UpdateGitBase && (!string.IsNullOrEmpty(upload.GitBranch) || !string.IsNullOrEmpty(upload.GitCommitSha)))
                        {
                            Broadcast(new GitStatePacket
                            {
                                SenderId = 0,
                                Branch = upload.GitBranch ?? string.Empty,
                                CommitSha = upload.GitCommitSha ?? string.Empty,
                                PublishedBy = uploaderName,
                                CommitMessage = upload.ResetRoom ? "Room reset" : "Room seeded",
                                TimestampUtcTicks = DateTime.UtcNow.Ticks
                            });
                        }
                    }
                    else
                    {
                        _store.CompactSnapshotAtSequence(upload.Scenes, upload.BaseSequence, uploaderName, upload.UpdateGitBase, upload.GitBranch, upload.GitCommitSha);
                        EmitLog($"Compacted scene snapshot ({upload.Scenes?.Count ?? 0} scenes) at baseSeq={upload.BaseSequence} from '{uploaderName}'.");
                    }
                    break;
                }

                case GitStatePacket gitState:
                {
                    string publisher = GetUserName(client.UserId);
                    _store.UpdateGitState(gitState.Branch, gitState.CommitSha, publisher, gitState.CommitMessage);
                    gitState.SenderId = 0;
                    gitState.PublishedBy = publisher;
                    Broadcast(gitState);
                    EmitLog($"Git state updated by '{publisher}': {gitState.Branch} @ {gitState.CommitSha}");
                    break;
                }

                case SceneChecksumPacket cs:
                {
                    HandleSceneChecksum(client, cs);
                    break;
                }

                case ScriptManifestUploadPacket scriptUpload:
                {
                    string uploaderName = GetUserName(client.UserId);
                    _store.ReplaceAllScripts(scriptUpload.Files, uploaderName);
                    EmitLog($"Saved script manifest ({scriptUpload.Files?.Count ?? 0} files) from '{uploaderName}'.");

                    ScriptManifestPacket manifest = _store.BuildScriptManifest(ResolveActiveEditors);
                    manifest.SenderId = 0;
                    Broadcast(manifest);
                    break;
                }

                case ScriptCommitRequestPacket commitReq:
                {
                    string authorName = GetUserName(client.UserId);
                    if (_store.TryCommitScript(commitReq, authorName, out ScriptCommittedPacket committed, out ScriptCommitConflictPacket conflict))
                    {
                        committed.SenderId = 0;
                        Broadcast(committed);
                        EmitLog($"Script committed: '{committed.RelativePath}' (r{committed.NewRevision}) by '{authorName}'.");
                    }
                    else if (conflict != null)
                    {
                        conflict.SenderId = 0;
                        SendToClient(client, conflict);
                    }
                    break;
                }

                case ScriptPullRequestPacket pullReq:
                {
                    List<ScriptFileContentDto> files = _store.ReadScriptsForPull(pullReq.RelativePaths);
                    SendToClient(client, new ScriptPullResponsePacket
                    {
                        SenderId = 0,
                        Files = files
                    });
                    break;
                }

                case ScriptDraftStatusPacket draftStatus:
                {
                    string name = GetUserName(client.UserId);
                    draftStatus.UserId = client.UserId;
                    draftStatus.Username = name;
                    lock (_stateLock)
                    {
                        if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                            ApplyScriptDraftStatus(user, draftStatus);
                    }
                    Broadcast(draftStatus, excludeUserId: client.UserId);
                    break;
                }

                case ChatMessagePacket chat:
                {
                    string name = GetUserName(client.UserId);
                    NetColor color = GetUserColor(client.UserId);
                    chat.UserId = client.UserId;
                    chat.Username = name;
                    chat.Color = color;
                    Broadcast(chat, excludeUserId: client.UserId);
                    break;
                }

                case ActivityLogPacket activity:
                {
                    activity.UserId = client.UserId;
                    activity.Username = GetUserName(client.UserId);
                    Broadcast(activity, excludeUserId: client.UserId);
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
                    break;
                }

                case ActorTransformPacket transform:
                {
                    if (transform.IsFinal)
                        AppendAndBroadcastSequencedPacket(transform, client.UserId);
                    else
                        BroadcastRawFrame(PacketFraming.EncodeFrame(transform), excludeUserId: client.UserId);
                    break;
                }

                default:
                {
                    if (IsJournaledScenePacket(packet))
                        AppendAndBroadcastSequencedPacket(packet, client.UserId);
                    break;
                }
            }
        }

        private void HandleEditLockRequest(ClientConnection client, EditLockRequestPacket req)
        {
            if (req.ActorIds == null || req.ActorIds.Length == 0)
                return;

            if (req.Acquire)
            {
                int conflictOwnerId = 0;
                string conflictName = null;
                var newlyLocked = new List<Guid>();

                lock (_stateLock)
                {
                    for (int i = 0; i < req.ActorIds.Length; i++)
                    {
                        Guid id = req.ActorIds[i];
                        if (id == Guid.Empty)
                            continue;

                        if (_locks.TryGetValue(id, out int ownerId) && ownerId != client.UserId)
                        {
                            conflictOwnerId = ownerId;
                            conflictName = _users.TryGetValue(ownerId, out CollaboratorInfo owner) ? owner.Name : $"User {ownerId}";
                            break;
                        }
                    }

                    if (conflictOwnerId == 0)
                    {
                        for (int i = 0; i < req.ActorIds.Length; i++)
                        {
                            Guid id = req.ActorIds[i];
                            if (id == Guid.Empty)
                                continue;

                            if (!_locks.TryGetValue(id, out int existing) || existing != client.UserId)
                            {
                                _locks[id] = client.UserId;
                                newlyLocked.Add(id);
                            }
                        }
                    }
                }

                if (conflictOwnerId != 0)
                {
                    SendToClient(client, new EditLockDeniedPacket
                    {
                        SenderId = 0,
                        ActorIds = req.ActorIds,
                        HolderUserId = conflictOwnerId,
                        HolderName = conflictName
                    });
                    return;
                }

                if (newlyLocked.Count > 0)
                {
                    Broadcast(new EditLockStatePacket
                    {
                        SenderId = 0,
                        OwnerUserId = client.UserId,
                        ActorIds = newlyLocked.ToArray(),
                        Locked = true
                    });
                }
            }
            else
            {
                var released = new List<Guid>();
                lock (_stateLock)
                {
                    for (int i = 0; i < req.ActorIds.Length; i++)
                    {
                        Guid id = req.ActorIds[i];
                        if (_locks.TryGetValue(id, out int ownerId) && ownerId == client.UserId)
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
                        SenderId = 0,
                        OwnerUserId = client.UserId,
                        ActorIds = released.ToArray(),
                        Locked = false
                    });
                }
            }
        }

        private async Task WatchdogLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int intervalMs = Math.Max(500, _config.HeartbeatIntervalMs);
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                long nowTick = Environment.TickCount64;
                int timeoutMs = Math.Max(1000, _config.HeartbeatTimeoutMs);
                List<ClientConnection> timedOut = null;
                List<ClientConnection> activeClients;

                lock (_stateLock)
                {
                    if (!_isRunning)
                        break;

                    activeClients = _clients.Values.ToList();
                    foreach (ClientConnection c in activeClients)
                    {
                        if (nowTick - c.LastReceivedTickMs > timeoutMs)
                        {
                            timedOut ??= new List<ClientConnection>();
                            timedOut.Add(c);
                        }
                    }
                }

                if (timedOut != null)
                {
                    foreach (ClientConnection c in timedOut)
                        DisconnectClient(c, "Heartbeat timeout");
                }

                byte[] pingFrame = PacketFraming.EncodeFrame(new HeartbeatPingPacket
                {
                    SenderId = 0,
                    TimestampUtcTicks = DateTime.UtcNow.Ticks
                });

                foreach (ClientConnection c in activeClients)
                {
                    if (Volatile.Read(ref c.DisposedFlag) == 0)
                        SendRawFrame(c, pingFrame);
                }

                CheckPeriodicCheckpoint(nowTick);
            }
        }

        private void CheckPeriodicCheckpoint(long nowTick)
        {
            if (_store == null || !_store.HasSceneSnapshot)
                return;

            int journalCount = _store.JournalCount;
            if (journalCount <= 0)
                return;

            bool thresholdHit = _config.CheckpointDeltaThreshold > 0 && journalCount >= _config.CheckpointDeltaThreshold;
            bool intervalHit = _config.CheckpointIntervalSeconds > 0
                && (nowTick - _lastCheckpointRequestTickMs) >= _config.CheckpointIntervalSeconds * 1000L;

            if (!thresholdHit && !intervalHit)
                return;

            // Cooldown so we don't spam while waiting for a client to upload.
            if (nowTick - _lastCheckpointRequestTickMs < 10_000L)
                return;

            ClientConnection target = SelectCheckpointClient();
            if (target == null)
                return;

            _lastCheckpointRequestTickMs = nowTick;
            SendToClient(target, new ServerSeedRequestPacket
            {
                SenderId = 0,
                IsInitialSeed = false,
                Reason = "Periodic checkpoint",
                TargetSequence = _store.CurrentSequence
            });
            EmitLog($"Requested periodic checkpoint from '{GetUserName(target.UserId)}' (#{target.UserId}) [journal={journalCount}].");
        }

        private ClientConnection SelectCheckpointClient()
        {
            lock (_stateLock)
            {
                if (_clients.Count == 0)
                    return null;

                ClientConnection bestNonPlaying = null;
                ClientConnection bestAny = null;

                foreach (ClientConnection conn in _clients.Values)
                {
                    if (bestAny == null || conn.ConnectedTickMs < bestAny.ConnectedTickMs)
                        bestAny = conn;

                    bool isPlaying = _users.TryGetValue(conn.UserId, out CollaboratorInfo user)
                        && user.Status == UserActivityStatus.Playing;

                    if (!isPlaying && (bestNonPlaying == null || conn.ConnectedTickMs < bestNonPlaying.ConnectedTickMs))
                        bestNonPlaying = conn;
                }

                return bestNonPlaying ?? bestAny;
            }
        }

        private void DisconnectClient(ClientConnection client, string reason)
        {
            if (client == null)
                return;

            bool removed;
            string removedName = null;
            List<Guid> releasedLocks = null;

            lock (_stateLock)
            {
                removed = _clients.Remove(client.UserId);
                _userChecksums.Remove(client.UserId);
                if (_users.TryGetValue(client.UserId, out CollaboratorInfo user))
                {
                    removedName = user.Name;
                    _users.Remove(client.UserId);
                }

                foreach (KeyValuePair<Guid, int> kvp in _locks)
                {
                    if (kvp.Value == client.UserId)
                    {
                        releasedLocks ??= new List<Guid>();
                        releasedLocks.Add(kvp.Key);
                    }
                }

                if (releasedLocks != null)
                {
                    for (int i = 0; i < releasedLocks.Count; i++)
                        _locks.Remove(releasedLocks[i]);
                }
            }

            client.Dispose();

            if (!removed)
                return;

            if (releasedLocks != null && releasedLocks.Count > 0)
            {
                Broadcast(new EditLockStatePacket
                {
                    SenderId = 0,
                    OwnerUserId = client.UserId,
                    ActorIds = releasedLocks.ToArray(),
                    Locked = false
                });
            }

            Broadcast(new UserLeftPacket
            {
                SenderId = 0,
                UserId = client.UserId,
                Reason = reason ?? "Disconnected"
            });

            EmitLog($"User '{removedName ?? client.UserId.ToString()}' (#{client.UserId}) left ({reason}).");
        }

        private List<EditLockStatePacket> BuildLockPacketsLocked()
        {
            var grouped = new Dictionary<int, List<Guid>>();
            foreach (KeyValuePair<Guid, int> kvp in _locks)
            {
                if (!grouped.TryGetValue(kvp.Value, out List<Guid> list))
                {
                    list = new List<Guid>();
                    grouped[kvp.Value] = list;
                }
                list.Add(kvp.Key);
            }

            var packets = new List<EditLockStatePacket>(grouped.Count);
            foreach (KeyValuePair<int, List<Guid>> kvp in grouped)
            {
                packets.Add(new EditLockStatePacket
                {
                    SenderId = 0,
                    OwnerUserId = kvp.Key,
                    ActorIds = kvp.Value.ToArray(),
                    Locked = true
                });
            }
            return packets;
        }

        private string[] ResolveActiveEditors(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
                return Array.Empty<string>();

            lock (_stateLock)
            {
                var editors = new List<string>();
                foreach (CollaboratorInfo user in _users.Values)
                {
                    lock (user.EditingScripts)
                    {
                        if (user.EditingScripts.Contains(relativePath))
                            editors.Add(user.Name);
                    }
                }
                return editors.ToArray();
            }
        }

        private static void ApplyScriptDraftStatus(CollaboratorInfo user, ScriptDraftStatusPacket pkt)
        {
            if (user == null || pkt == null || string.IsNullOrEmpty(pkt.RelativePath))
                return;

            lock (user.EditingScripts)
            {
                if (pkt.IsEditing)
                    user.EditingScripts.Add(pkt.RelativePath);
                else
                    user.EditingScripts.Remove(pkt.RelativePath);
            }
        }

        private string GetUserName(int userId)
        {
            lock (_stateLock)
                return _users.TryGetValue(userId, out CollaboratorInfo u) ? u.Name : $"User {userId}";
        }

        private NetColor GetUserColor(int userId)
        {
            lock (_stateLock)
                return _users.TryGetValue(userId, out CollaboratorInfo u) ? u.Color : new NetColor(1f, 1f, 1f, 1f);
        }

        private void SendToClient(ClientConnection client, Packet packet)
        {
            if (client == null || packet == null)
                return;
            byte[] frame = PacketFraming.EncodeFrame(packet);
            SendRawFrame(client, frame);
        }

        private static bool IsJournaledScenePacket(Packet packet)
        {
            if (packet == null)
                return false;

            switch (packet.Id)
            {
                case PacketId.ActorSpawned:
                case PacketId.ActorDeleted:
                case PacketId.ActorParentChanged:
                case PacketId.ActorOrderChanged:
                case PacketId.ActorNameChanged:
                case PacketId.ActorActiveChanged:
                case PacketId.ActorProperties:
                case PacketId.ScriptAdded:
                case PacketId.ScriptRemoved:
                case PacketId.ScriptProperties:
                case PacketId.ActorPrefabLink:
                case PacketId.SceneLifecycle:
                case PacketId.TerrainPatch:
                    return true;
                case PacketId.ActorTransform:
                    return ((ActorTransformPacket)packet).IsFinal;
                default:
                    return false;
            }
        }

        private void HandleSceneChecksum(ClientConnection client, SceneChecksumPacket cs)
        {
            long currentSeq = _store.CurrentSequence;
            string clientHash = cs.ChecksumSha256 ?? string.Empty;

            List<KeyValuePair<int, (long Sequence, string Checksum, int SceneCount, int ActorCount)>> snapshot;
            Dictionary<int, ClientConnection> clientsSnapshot;
            lock (_stateLock)
            {
                _userChecksums[client.UserId] = (cs.Sequence, clientHash, cs.SceneCount, cs.ActorCount);
                snapshot = _userChecksums.ToList();
                clientsSnapshot = new Dictionary<int, ClientConnection>(_clients);
            }

            var seqCounts = new Dictionary<long, int>();
            for (int i = 0; i < snapshot.Count; i++)
            {
                long seq = snapshot[i].Value.Sequence;
                seqCounts[seq] = seqCounts.TryGetValue(seq, out int count) ? count + 1 : 1;
            }

            long evalSeq = -1;
            if (seqCounts.TryGetValue(currentSeq, out int curCount) && curCount >= 2)
            {
                evalSeq = currentSeq;
            }
            else
            {
                foreach (KeyValuePair<long, int> kvp in seqCounts)
                {
                    if (kvp.Value >= 2 && kvp.Key > evalSeq)
                        evalSeq = kvp.Key;
                }
            }

            if (evalSeq >= 0)
            {
                var reportsAtSeq = snapshot
                    .Where(kvp => kvp.Value.Sequence == evalSeq)
                    .ToList();

                string majorityHash = reportsAtSeq
                    .GroupBy(kvp => kvp.Value.Checksum, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Min(x => x.Key))
                    .First()
                    .Key;

                bool allMatch = reportsAtSeq.All(kvp => string.Equals(kvp.Value.Checksum, majorityHash, StringComparison.OrdinalIgnoreCase));
                if (allMatch)
                {
                    Broadcast(new SyncHealthPacket
                    {
                        SenderId = 0,
                        InSync = true,
                        Summary = "In Sync",
                        ExpectedSequence = evalSeq,
                        ExpectedChecksum = majorityHash
                    });
                }
                else
                {
                    for (int i = 0; i < reportsAtSeq.Count; i++)
                    {
                        int uid = reportsAtSeq[i].Key;
                        string hash = reportsAtSeq[i].Value.Checksum;
                        if (!clientsSnapshot.TryGetValue(uid, out ClientConnection target))
                            continue;

                        bool inSync = string.Equals(hash, majorityHash, StringComparison.OrdinalIgnoreCase);
                        SendToClient(target, new SyncHealthPacket
                        {
                            SenderId = 0,
                            InSync = inSync,
                            Summary = inSync ? "In Sync" : "Scene drift detected — click Resync",
                            ExpectedSequence = evalSeq,
                            ExpectedChecksum = majorityHash
                        });

                        if (!inSync)
                            EmitLog($"[SyncHealth] Scene drift detected for user '{GetUserName(uid)}' (#{uid}) at seq {evalSeq} (expected {majorityHash}, got {hash}).");
                    }
                }
            }
            else if (cs.Sequence == currentSeq)
            {
                SendToClient(client, new SyncHealthPacket
                {
                    SenderId = 0,
                    InSync = true,
                    Summary = "In Sync",
                    ExpectedSequence = cs.Sequence,
                    ExpectedChecksum = clientHash
                });
            }
        }

        private static async Task DrainPendingBroadcastsAndMarkReadyAsync(ClientConnection conn, long maxJournalSeq, CancellationToken ct)
        {
            if (Volatile.Read(ref conn.DisposedFlag) != 0)
                return;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(conn.Cts.Token, ct);
            await conn.WriteLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                List<byte[]> toSend = null;
                lock (conn.DeliveryLock)
                {
                    while (conn.PendingBroadcasts.Count > 0)
                    {
                        byte[] pending = conn.PendingBroadcasts.Dequeue();
                        long seq = PacketFraming.ReadFrameSequence(pending);
                        if (seq > 0 && seq <= maxJournalSeq)
                            continue;
                        toSend ??= new List<byte[]>();
                        toSend.Add(pending);
                    }
                    conn.ReadyForBroadcast = true;
                }

                if (toSend != null && Volatile.Read(ref conn.DisposedFlag) == 0)
                {
                    for (int i = 0; i < toSend.Count; i++)
                        await PacketFraming.WriteFrameAsync(conn.Stream, toSend[i], linked.Token).ConfigureAwait(false);
                }

                conn.StartSendLoop(ct);
            }
            finally
            {
                conn.WriteLock.Release();
            }
        }

        private void SendRawFrame(ClientConnection client, byte[] frame)
        {
            if (client == null || frame == null || Volatile.Read(ref client.DisposedFlag) != 0)
                return;

            CancellationToken ct;
            lock (_stateLock)
                ct = _cts != null ? _cts.Token : CancellationToken.None;

            DeliverFrame(client, frame, ct);
        }

        private void AppendAndBroadcastSequencedPacket(Packet packet, int excludeUserId)
        {
            lock (_broadcastSeqLock)
            {
                _store.AppendSequencedPacket(packet, out byte[] rawFrame);
                BroadcastRawFrame(rawFrame, excludeUserId: excludeUserId);
            }
        }

        private void DeliverFrame(ClientConnection client, byte[] frame, CancellationToken ct)
        {
            if (client == null || frame == null || Volatile.Read(ref client.DisposedFlag) != 0)
                return;

            lock (client.DeliveryLock)
            {
                if (!client.ReadyForBroadcast)
                {
                    client.PendingBroadcasts.Enqueue(frame);
                    return;
                }
                client.EnqueueFrame(frame);
            }
        }

        private void Broadcast(Packet packet, int excludeUserId = 0)
        {
            if (packet == null)
                return;
            byte[] frame = PacketFraming.EncodeFrame(packet);
            BroadcastRawFrame(frame, excludeUserId);
        }

        private void BroadcastRawFrame(byte[] frame, int excludeUserId = 0)
        {
            List<ClientConnection> targets;
            CancellationToken ct;
            lock (_stateLock)
            {
                if (!_isRunning || _clients.Count == 0)
                    return;
                targets = _clients.Values.Where(c => c.UserId != excludeUserId).ToList();
                ct = _cts != null ? _cts.Token : CancellationToken.None;
            }

            foreach (ClientConnection client in targets)
                DeliverFrame(client, frame, ct);
        }

        private static async Task SendDirectAsync(ClientConnection client, Packet packet, CancellationToken ct)
        {
            byte[] frame = PacketFraming.EncodeFrame(packet);
            await client.SendFrameAsync(frame, ct).ConfigureAwait(false);
        }

        private static async Task SendHandshakeRejectAsync(NetworkStream stream, string reason, CancellationToken ct)
        {
            try
            {
                byte[] frame = PacketFraming.EncodeFrame(new HandshakeResponsePacket
                {
                    SenderId = 0,
                    Accepted = false,
                    RejectReason = reason,
                    ProtocolVersion = ProtocolConstants.ProtocolVersion,
                    IsDedicatedServer = true
                });
                await PacketFraming.WriteFrameAsync(stream, frame, ct).ConfigureAwait(false);
            }
            catch { }
        }

        private void CleanupInternal()
        {
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _cts = null;
            _listener = null;
            BoundPort = 0;
        }

        private void EmitLog(string message)
        {
            _log?.Invoke(message);
        }
    }
}
