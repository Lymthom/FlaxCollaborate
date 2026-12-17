using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;
using FlaxCollaborate.Server;

namespace FlaxCollaborate.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static async Task<int> Main()
        {
            await RunTestAsync("PacketFraming_AllPacketsRoundTrip_And_1ByteFragmentation", TestAllPacketsAndFragmentationAsync);
            await RunTestAsync("PacketFraming_RejectsOversizedFrame", TestOversizedFrameAsync);
            await RunTestAsync("Session_Handshake_Password_Duplicate_VersionMismatch", TestHandshakeValidationAsync);
            await RunTestAsync("Session_Snapshot_Resync_Presence_Chat_Activity", TestSnapshotAndPresenceAsync);
            await RunTestAsync("Session_EditLockArbitration_And_DisconnectRelease", TestEditLockArbitrationAsync);
            await RunTestAsync("Session_HostKick_NotifiesAndDisconnects", TestHostKickAsync);
            await RunTestAsync("Session_HeartbeatTimeout_DisconnectsStaleClient", TestHeartbeatTimeoutAsync);
            await RunTestAsync("Session_ScriptDraftManifest_And_CommitPackets", TestScriptDraftPacketsAsync);
            await RunTestAsync("DedicatedServer_InitialSeed_DeltaJournal_And_LateJoinCatchup", DedicatedServer_InitialSeed_DeltaJournal_And_LateJoinCatchupAsync);
            await RunTestAsync("DedicatedServer_DiskPersistence_AcrossRestart", DedicatedServer_DiskPersistence_AcrossRestartAsync);
            await RunTestAsync("DedicatedServer_ResetRoom_ClearsJournalAndBroadcasts", DedicatedServer_ResetRoom_ClearsJournalAndBroadcastsAsync);
            await RunTestAsync("DedicatedServer_ScriptCommit_Conflict_And_Pull", DedicatedServer_ScriptCommit_Conflict_And_PullAsync);
            await RunTestAsync("DedicatedServer_DuplicateUsernameReject_DeliversReasonCleanly", DedicatedServer_DuplicateUsernameReject_DeliversReasonCleanlyAsync);
            await RunTestAsync("DedicatedServer_JoinDuringLiveEdits_NoLostOrDuplicatePackets", DedicatedServer_JoinDuringLiveEdits_NoLostOrDuplicatePacketsAsync);
            await RunTestAsync("DedicatedServer_CheckpointCompaction_PreservesInFlightDeltas", DedicatedServer_CheckpointCompaction_PreservesInFlightDeltasAsync);
            await RunTestAsync("DedicatedServer_DriftDetection_DetectsMismatchAndRecovery", DedicatedServer_DriftDetection_DetectsMismatchAndRecoveryAsync);
            await RunTestAsync("DedicatedServer_MultiClientChaosConvergence", DedicatedServer_MultiClientChaosConvergenceAsync, timeoutSeconds: 30);
            await RunTestAsync("DedicatedServer_PropertiesAndTerrainPatch_JournalAndReplay", DedicatedServer_PropertiesAndTerrainPatch_JournalAndReplayAsync, timeoutSeconds: 20);
            await RunTestAsync("SettingsStore_SaveLoad_PerProject_RememberPassword_And_CorruptRecovery", SettingsStore_SaveLoad_PerProject_RememberPassword_And_CorruptRecoveryAsync);
            await RunTestAsync("GitHelper_PublishOnlyScenes_PreservesStagedCode_And_PullFastForward", GitHelper_PublishOnlyScenes_PreservesStagedCode_And_PullFastForwardAsync, timeoutSeconds: 25);
            await RunTestAsync("DedicatedServer_GitState_SeedPersistAndPublishBroadcast", DedicatedServer_GitState_SeedPersistAndPublishBroadcastAsync, timeoutSeconds: 20);

            Console.WriteLine();
            Console.WriteLine($"Tests completed: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static async Task RunTestAsync(string name, Func<Task> body, int timeoutSeconds = 15)
        {
            try
            {
                await body().WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}: {ex}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("Assertion failed: " + message);
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000, string description = "condition")
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                    return;
                await Task.Delay(15);
            }
            throw new TimeoutException($"Timed out waiting for {description}");
        }

        private static async Task TestAllPacketsAndFragmentationAsync()
        {
            var guid1 = Guid.NewGuid();
            var guid2 = Guid.NewGuid();
            var packets = new Packet[]
            {
                new HandshakeRequestPacket { SenderId = 1, ProtocolVersion = ProtocolConstants.ProtocolVersion, Username = "Alice", Password = "pw", Color = new NetColor(1, 0, 0, 1), Position = new NetVec3(1, 2, 3), Orientation = new NetQuat(0, 0, 0, 1) },
                new HandshakeResponsePacket { SenderId = 1, Accepted = true, RejectReason = "", AssignedUserId = 2, HostName = "Host", ProtocolVersion = ProtocolConstants.ProtocolVersion, IsDedicatedServer = true, ServerHasState = true, GitBranch = "main", GitCommitSha = "0123456789abcdef" },
                new HeartbeatPingPacket { SenderId = 1, TimestampUtcTicks = 123456789L },
                new HeartbeatPongPacket { SenderId = 2, TimestampUtcTicks = 123456789L },
                new UserJoinedPacket { SenderId = 1, User = new UserInfoDto { Id = 2, Name = "Bob", Color = new NetColor(0, 1, 0, 1), IsHost = false, Status = UserActivityStatus.Editing, Position = new NetVec3(4, 5, 6), Orientation = new NetQuat(0, 0, 0, 1), Selection = new[] { guid1 }, EditingScripts = new[] { "Game/A.cs" } } },
                new UserLeftPacket { SenderId = 1, UserId = 2, Reason = "Left" },
                new UsersListPacket { SenderId = 1, Users = new List<UserInfoDto> { new UserInfoDto { Id = 1, Name = "Host", Color = new NetColor(1, 1, 1, 1), IsHost = true, Status = UserActivityStatus.Playing, Selection = Array.Empty<Guid>(), EditingScripts = Array.Empty<string>() } } },
                new UserStatusChangedPacket { SenderId = 2, UserId = 2, Status = UserActivityStatus.Playing },
                new KickNoticePacket { SenderId = 1, Reason = "Bye" },
                new ChatMessagePacket { SenderId = 2, UserId = 2, Username = "Bob", Color = new NetColor(0, 1, 0, 1), Message = "Hello!", TimestampUtcTicks = 999L },
                new ActivityLogPacket { SenderId = 2, UserId = 2, Username = "Bob", Summary = "Moved Cube", TimestampUtcTicks = 1000L },
                new SaveRequestPacket { SenderId = 2, RequestedBy = "Bob" },
                new SaveStatusPacket { SenderId = 1, Success = true, Message = "Saved" },
                new GitStatePacket { SenderId = 1, Branch = "main", CommitSha = "abcdef1234567890", PublishedBy = "Alice", CommitMessage = "Update scene", TimestampUtcTicks = 2000L },
                new CameraPosePacket { SenderId = 2, UserId = 2, Position = new NetVec3(10, 20, 30), Orientation = new NetQuat(0, 0.5f, 0, 0.866f) },
                new SelectionChangedPacket { SenderId = 2, UserId = 2, SelectedActorIds = new[] { guid1, guid2 } },
                new EditLockRequestPacket { SenderId = 2, ActorIds = new[] { guid1 }, Acquire = true },
                new EditLockStatePacket { SenderId = 1, OwnerUserId = 2, ActorIds = new[] { guid1 }, Locked = true },
                new EditLockDeniedPacket { SenderId = 1, ActorIds = new[] { guid1 }, HolderUserId = 2, HolderName = "Bob" },
                new SceneSnapshotPacket { SenderId = 1, IsResync = true, Scenes = new List<SceneEntryDto> { new SceneEntryDto { SceneId = guid1, Name = "Scene 0", Path = "Content/Scene 0.scene", SceneBytes = new byte[] { 1, 2, 3, 4 } } } },
                new ResyncRequestPacket { SenderId = 2, Reason = "Manual" },
                new ActorSpawnedPacket { SenderId = 2, RootActorId = guid1, ParentId = guid2, OrderInParent = 3, PrefabId = Guid.Empty, PrefabObjectId = Guid.Empty, ActorBytes = new byte[] { 9, 8, 7 } },
                new ActorDeletedPacket { SenderId = 2, ActorIds = new[] { guid1 } },
                new ActorTransformPacket { SenderId = 2, ActorIds = new[] { guid1 }, LocalTransforms = new[] { new NetTransform(new NetVec3(1, 2, 3), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)) }, IsFinal = true },
                new ActorParentChangedPacket { SenderId = 2, ActorId = guid1, NewParentId = guid2, NewOrderInParent = 1, LocalTransform = new NetTransform(new NetVec3(0, 0, 0), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)) },
                new ActorOrderChangedPacket { SenderId = 2, ActorId = guid1, OrderInParent = 5 },
                new ActorNameChangedPacket { SenderId = 2, ActorId = guid1, Name = "Renamed" },
                new ActorActiveChangedPacket { SenderId = 2, ActorId = guid1, IsActive = false },
                new ActorPropertiesPacket { SenderId = 2, ActorId = guid1, ActorJson = "{\"Name\":\"Renamed\"}", Name = "Renamed", IsActive = true, LocalTransform = new NetTransform(new NetVec3(0, 0, 0), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)), IsPartialPatch = true },
                new ScriptAddedPacket { SenderId = 2, ActorId = guid1, ScriptId = guid2, ScriptTypeName = "Game.TestScript", Enabled = true, OrderInParent = 0, PrefabId = Guid.Empty, PrefabObjectId = Guid.Empty, ScriptJson = "{}" },
                new ScriptRemovedPacket { SenderId = 2, ActorId = guid1, ScriptId = guid2 },
                new ScriptPropertiesPacket { SenderId = 2, ActorId = guid1, ScriptId = guid2, Enabled = false, OrderInParent = 1, ScriptJson = "{\"Speed\":5}", IsPartialPatch = true },
                new ActorPrefabLinkPacket { SenderId = 2, ActorIds = new[] { guid1 }, PrefabIds = new[] { guid2 }, PrefabObjectIds = new[] { guid1 }, IsLinked = true },
                new ServerSeedRequestPacket { SenderId = 1, IsInitialSeed = true, Reason = "Empty room" },
                new SceneSnapshotUploadPacket { SenderId = 2, ResetRoom = true, Scenes = new List<SceneEntryDto> { new SceneEntryDto { SceneId = guid1, Name = "Scene 0", Path = "Content/Scene 0.scene", SceneBytes = new byte[] { 1, 2, 3, 4 } } }, UpdateGitBase = true, GitBranch = "main", GitCommitSha = "fedcba9876543210" },
                new ScriptManifestPacket { SenderId = 1, Files = new List<ScriptFileEntryDto> { new ScriptFileEntryDto { RelativePath = "Game/A.cs", Sha256 = "abc", Revision = 1, ByteLength = 10, LastAuthor = "Host", ActiveEditors = new[] { "Bob" } } } },
                new ScriptDraftStatusPacket { SenderId = 2, UserId = 2, Username = "Bob", RelativePath = "Game/A.cs", IsEditing = true },
                new ScriptCommitRequestPacket { SenderId = 2, RelativePath = "Game/A.cs", BaseSha256 = "abc", ContentUtf8 = "class A {}", IsDeleted = false, ForceOverwrite = false },
                new ScriptCommittedPacket { SenderId = 1, RelativePath = "Game/A.cs", NewSha256 = "def", NewRevision = 2, ContentUtf8 = "class A {}", IsDeleted = false, AuthorName = "Bob" },
                new ScriptCommitConflictPacket { SenderId = 1, RelativePath = "Game/A.cs", HostSha256 = "xyz", HostRevision = 3, HostContentUtf8 = "class A { int x; }", LastAuthor = "Host" },
                new ScriptPullRequestPacket { SenderId = 2, RelativePaths = new[] { "Game/A.cs" } },
                new ScriptPullResponsePacket { SenderId = 1, Files = new List<ScriptFileContentDto> { new ScriptFileContentDto { RelativePath = "Game/A.cs", Sha256 = "xyz", Revision = 3, ContentUtf8 = "class A { int x; }", IsDeleted = false, LastAuthor = "Host" } } },
                new ScriptManifestUploadPacket { SenderId = 2, ResetScripts = false, Files = new List<ScriptFileContentDto> { new ScriptFileContentDto { RelativePath = "Game/A.cs", Sha256 = "abc", Revision = 1, ContentUtf8 = "class A {}", IsDeleted = false, LastAuthor = "Alice" } } },
                new SceneChecksumPacket { SenderId = 2, Sequence = 1042L, ChecksumSha256 = "deadbeef", SceneCount = 2, ActorCount = 42 },
                new SyncHealthPacket { SenderId = 1, InSync = true, Summary = "In Sync", ExpectedSequence = 1042L, ExpectedChecksum = "deadbeef" },
                new SceneLifecyclePacket { SenderId = 2, IsOpened = true, SceneId = guid1, Scene = new SceneEntryDto { SceneId = guid1, Name = "Sub", Path = "Content/Sub.scene", SceneBytes = new byte[] { 7, 8, 9 } } },
                new TerrainPatchPacket { SenderId = 2, TerrainId = guid1, Action = TerrainPatchAction.SetChunkMaterial, PatchX = 1, PatchZ = -2, ChunkX = 3, ChunkZ = 0, PatchData = "patch_blob", MaterialId = guid2 }
            };

            Assert(packets.Length == Enum.GetValues<PacketId>().Length, $"Test should cover every PacketId enum value (expected {Enum.GetValues<PacketId>().Length}, got {packets.Length}).");

            for (int i = 0; i < packets.Length; i++)
            {
                var p = packets[i];
                p.Sequence = 1000L + i;
                byte[] frame = PacketFraming.EncodeFrame(p);
                using var oneByteStream = new TrickleStream(frame, maxReadBytes: 1);
                var decoded = await PacketFraming.ReadFrameAsync(oneByteStream, CancellationToken.None);
                Assert(decoded != null && decoded.Id == p.Id && decoded.SenderId == p.SenderId && decoded.Sequence == p.Sequence, $"Roundtrip failed for {p.Id} (seq {p.Sequence} -> {decoded?.Sequence})");
                if (decoded is HandshakeResponsePacket hr)
                    Assert(hr.IsDedicatedServer && hr.ServerHasState && hr.GitBranch == "main" && hr.GitCommitSha == "0123456789abcdef", "HandshakeResponsePacket IsDedicatedServer/ServerHasState/Git roundtrip failed");
                else if (decoded is GitStatePacket gs)
                    Assert(gs.Branch == "main" && gs.CommitSha == "abcdef1234567890" && gs.PublishedBy == "Alice" && gs.CommitMessage == "Update scene" && gs.TimestampUtcTicks == 2000L, "GitStatePacket roundtrip failed");
                else if (decoded is SceneSnapshotUploadPacket ssu)
                    Assert(ssu.UpdateGitBase && ssu.GitBranch == "main" && ssu.GitCommitSha == "fedcba9876543210", "SceneSnapshotUploadPacket Git roundtrip failed");
                else if (decoded is SceneChecksumPacket sc)
                    Assert(sc.ChecksumSha256 == "deadbeef" && sc.SceneCount == 2 && sc.ActorCount == 42, "SceneChecksumPacket roundtrip failed");
                else if (decoded is SyncHealthPacket sh)
                    Assert(sh.InSync && sh.Summary == "In Sync" && sh.ExpectedSequence == 1042L, "SyncHealthPacket roundtrip failed");
                else if (decoded is SceneLifecyclePacket sl)
                    Assert(sl.IsOpened && sl.SceneId == guid1 && sl.Scene != null && sl.Scene.Name == "Sub", "SceneLifecyclePacket roundtrip failed");
                else if (decoded is ActorPropertiesPacket ap)
                    Assert(ap.IsPartialPatch && ap.ActorId == guid1 && ap.ActorJson == "{\"Name\":\"Renamed\"}", "ActorPropertiesPacket roundtrip failed");
                else if (decoded is ScriptPropertiesPacket sp)
                    Assert(sp.IsPartialPatch && sp.ActorId == guid1 && sp.ScriptId == guid2 && sp.ScriptJson == "{\"Speed\":5}", "ScriptPropertiesPacket roundtrip failed");
                else if (decoded is TerrainPatchPacket tp)
                    Assert(tp.TerrainId == guid1 && tp.Action == TerrainPatchAction.SetChunkMaterial && tp.PatchX == 1 && tp.PatchZ == -2 && tp.ChunkX == 3 && tp.ChunkZ == 0 && tp.PatchData == "patch_blob" && tp.MaterialId == guid2, "TerrainPatchPacket roundtrip failed");

                var eof = await PacketFraming.ReadFrameAsync(oneByteStream, CancellationToken.None);
                Assert(eof == null, "Expected null on clean EOF");
            }
        }

        private static async Task TestOversizedFrameAsync()
        {
            byte[] badHeader = BitConverter.GetBytes(ProtocolConstants.MaxPacketBytes + 1);
            using var ms = new MemoryStream(badHeader);
            bool threw = false;
            try
            {
                await PacketFraming.ReadFrameAsync(ms, CancellationToken.None);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }
            Assert(threw, "Oversized frame should throw InvalidDataException");
        }

        private static async Task TestHandshakeValidationAsync()
        {
            var server = new CollaborateServer();
            var hostCfg = new SessionConfig { Username = "Host", Host = "127.0.0.1", Port = 0, Password = "secret" };
            var (ok, err) = await server.StartAsync(hostCfg, IPAddress.Loopback);
            Assert(ok, $"Server start failed: {err}");

            try
            {
                // 1. Wrong password
                var cBadPw = new CollaborateClient();
                var resBadPw = await cBadPw.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort, Password = "wrong" });
                Assert(!resBadPw.Success, "Wrong password should be rejected");
                cBadPw.Stop();

                // 2. Valid join
                var c1 = new CollaborateClient();
                var res1 = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort, Password = "secret" });
                Assert(res1.Success, $"Valid client join failed: {res1.Error}");

                // 3. Duplicate username (case-insensitive)
                var cDup = new CollaborateClient();
                var resDup = await cDup.ConnectAsync(new SessionConfig { Username = "alice", Host = "127.0.0.1", Port = server.BoundPort, Password = "secret" });
                Assert(!resDup.Success, "Duplicate username should be rejected");
                cDup.Stop();

                c1.Stop();
            }
            finally
            {
                server.Stop();
            }
        }

        private static async Task TestSnapshotAndPresenceAsync()
        {
            var sceneId = Guid.NewGuid();
            var server = new CollaborateServer
            {
                CaptureSceneSnapshotProvider = () => new List<SceneEntryDto>
                {
                    new SceneEntryDto { SceneId = sceneId, Name = "Demo", Path = "Content/Demo.scene", SceneBytes = new byte[] { 10, 20, 30 } }
                }
            };
            await server.StartAsync(new SessionConfig { Username = "Host", Port = 0 }, IPAddress.Loopback);

            var c1Snapshots = new List<SceneSnapshotPacket>();
            var c1 = new CollaborateClient();
            c1.PacketReceived += (p, _) =>
            {
                if (p is SceneSnapshotPacket snap)
                    c1Snapshots.Add(snap);
            };

            try
            {
                var (ok1, _) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, "Client 1 failed to join");

                await WaitUntilAsync(() => c1Snapshots.Count >= 1, description: "initial scene snapshot");
                Assert(!c1Snapshots[0].IsResync && c1Snapshots[0].Scenes.Count == 1 && c1Snapshots[0].Scenes[0].SceneId == sceneId, "Snapshot mismatch");

                c1.RequestResync("Test");
                await WaitUntilAsync(() => c1Snapshots.Count >= 2, description: "manual resync snapshot");
                Assert(c1Snapshots[1].IsResync, "Second snapshot should have IsResync=true");

                c1.SendChat("Hi team!");
                await WaitUntilAsync(() => server.Feed.GetChatSnapshot().Count == 1, description: "server chat delivery");
                Assert(server.Feed.GetChatSnapshot()[0].Text == "Hi team!", "Chat message mismatch");
            }
            finally
            {
                c1.Stop();
                server.Stop();
            }
        }

        private static async Task TestEditLockArbitrationAsync()
        {
            var server = new CollaborateServer();
            await server.StartAsync(new SessionConfig { Username = "Host", Port = 0 }, IPAddress.Loopback);

            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();
            bool c2Denied = false;
            c2.PacketReceived += (p, _) =>
            {
                if (p is EditLockDeniedPacket)
                    c2Denied = true;
            };

            try
            {
                await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });

                var actorId = Guid.NewGuid();
                c1.RequestEditLock(new[] { actorId }, true);
                await WaitUntilAsync(() => c2.TryGetLockOwner(actorId, out int owner) && owner == c1.LocalUser.Id, description: "c1 lock visible on c2");

                c2.RequestEditLock(new[] { actorId }, true);
                await WaitUntilAsync(() => c2Denied, description: "c2 lock denied");

                // Disconnect c1 -> lock must auto-release
                c1.Stop();
                await WaitUntilAsync(() => !c2.TryGetLockOwner(actorId, out _), description: "lock auto-released on c1 disconnect");

                c2.RequestEditLock(new[] { actorId }, true);
                await WaitUntilAsync(() => c2.TryGetLockOwner(actorId, out int owner) && owner == c2.LocalUser.Id, description: "c2 acquires lock after c1 disconnect");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server.Stop();
            }
        }

        private static async Task TestHostKickAsync()
        {
            var server = new CollaborateServer();
            await server.StartAsync(new SessionConfig { Username = "Host", Port = 0 }, IPAddress.Loopback);

            var c1 = new CollaborateClient();
            string disconnectReason = null;
            c1.Disconnected += reason => disconnectReason = reason;

            try
            {
                await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                await WaitUntilAsync(() => server.GetUsersSnapshot().Count == 2, description: "2 users on server");

                server.KickUser(c1.LocalUser.Id, "Testing kick");
                await WaitUntilAsync(() => !c1.IsRunning && disconnectReason != null, description: "c1 disconnected by kick");
                await WaitUntilAsync(() => server.GetUsersSnapshot().Count == 1, description: "only host remains");
            }
            finally
            {
                c1.Stop();
                server.Stop();
            }
        }

        private static async Task TestHeartbeatTimeoutAsync()
        {
            var server = new CollaborateServer();
            await server.StartAsync(new SessionConfig
            {
                Username = "Host",
                Port = 0,
                HeartbeatIntervalMs = 100,
                HeartbeatTimeoutMs = 400
            }, IPAddress.Loopback);

            // Raw TCP client that completes handshake then stops responding to pings
            using var raw = new System.Net.Sockets.TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            var stream = raw.GetStream();
            var req = PacketFraming.EncodeFrame(new HandshakeRequestPacket
            {
                ProtocolVersion = ProtocolConstants.ProtocolVersion,
                Username = "StaleClient",
                Password = "",
                Color = new NetColor(1, 0, 0, 1)
            });
            await PacketFraming.WriteFrameAsync(stream, req, CancellationToken.None);
            var resp = await PacketFraming.ReadFrameAsync(stream, CancellationToken.None);
            Assert(resp is HandshakeResponsePacket hr && hr.Accepted, "Raw client handshake failed");

            await WaitUntilAsync(() => server.GetUsersSnapshot().Count == 2, description: "raw client registered");
            await WaitUntilAsync(() => server.GetUsersSnapshot().Count == 1, timeoutMs: 3000, description: "stale client timed out by heartbeat");

            server.Stop();
        }

        private static async Task TestScriptDraftPacketsAsync()
        {
            var server = new CollaborateServer();
            var manifestSent = false;
            var commitReceived = false;

            server.ScriptManifestProvider = () => new ScriptManifestPacket
            {
                Files = new List<ScriptFileEntryDto>
                {
                    new ScriptFileEntryDto { RelativePath = "Game/Player.cs", Sha256 = "sha1", Revision = 1, ByteLength = 12, LastAuthor = "Host", ActiveEditors = Array.Empty<string>() }
                }
            };
            server.OnScriptCommitRequested = (senderId, req) =>
            {
                commitReceived = true;
                server.Broadcast(new ScriptCommittedPacket
                {
                    RelativePath = req.RelativePath,
                    NewSha256 = "sha2",
                    NewRevision = 2,
                    ContentUtf8 = req.ContentUtf8,
                    AuthorName = "Alice"
                });
                return Task.CompletedTask;
            };

            await server.StartAsync(new SessionConfig { Username = "Host", Port = 0 }, IPAddress.Loopback);

            var c1 = new CollaborateClient();
            ScriptCommittedPacket committed = null;
            c1.PacketReceived += (p, _) =>
            {
                if (p is ScriptManifestPacket)
                    manifestSent = true;
                else if (p is ScriptCommittedPacket sc)
                    committed = sc;
            };

            try
            {
                await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                await WaitUntilAsync(() => manifestSent, description: "manifest received");

                c1.SendPacket(new ScriptCommitRequestPacket
                {
                    RelativePath = "Game/Player.cs",
                    BaseSha256 = "sha1",
                    ContentUtf8 = "public class Player {}"
                });

                await WaitUntilAsync(() => commitReceived && committed != null && committed.NewRevision == 2, description: "script commit broadcast");
            }
            finally
            {
                c1.Stop();
                server.Stop();
            }
        }

        private static string CreateTempDataDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "FlaxCollabTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteTempDataDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }

        private static async Task DedicatedServer_InitialSeed_DeltaJournal_And_LateJoinCatchupAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                ServerSeedRequestPacket seedReq = null;
                ScriptManifestPacket c1Manifest = null;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                        seedReq = sr;
                    else if (p is ScriptManifestPacket sm)
                        c1Manifest = sm;
                };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                Assert(c1.IsDedicatedServer, "Expected IsDedicatedServer=true");
                Assert(!c1.ServerHasState, "Expected ServerHasState=false on empty dedicated server");

                await WaitUntilAsync(() => seedReq != null && seedReq.IsInitialSeed, description: "c1 initial ServerSeedRequestPacket");

                var sceneId = Guid.NewGuid();
                var actorId = Guid.NewGuid();
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId, Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1, 2, 3, 4 } }
                    }
                });
                c1.SendPacket(new ScriptManifestUploadPacket
                {
                    ResetScripts = true,
                    Files = new List<ScriptFileContentDto>
                    {
                        new ScriptFileContentDto { RelativePath = "Game/A.cs", ContentUtf8 = "class A {}", Revision = 1, LastAuthor = "Alice" }
                    }
                });

                await WaitUntilAsync(() => c1Manifest != null && c1Manifest.Files.Count == 1, description: "c1 manifest broadcast after seed");

                c1.SendPacket(new ActorNameChangedPacket { ActorId = actorId, Name = "RenamedActor" });

                string journalPath = Path.Combine(dataDir, "journal.bin");
                await WaitUntilAsync(() => File.Exists(journalPath) && new FileInfo(journalPath).Length > 0, description: "journal.bin written");

                var c2PacketOrder = new List<PacketId>();
                SceneSnapshotPacket c2Snapshot = null;
                ActorNameChangedPacket c2NameDelta = null;
                ScriptManifestPacket c2Manifest = null;
                c2.PacketReceived += (p, _) =>
                {
                    lock (c2PacketOrder)
                        c2PacketOrder.Add(p.Id);

                    if (p is SceneSnapshotPacket snap)
                        c2Snapshot = snap;
                    else if (p is ActorNameChangedPacket nameChanged)
                        c2NameDelta = nameChanged;
                    else if (p is ScriptManifestPacket sm)
                        c2Manifest = sm;
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                Assert(c2.IsDedicatedServer && c2.ServerHasState, "Expected dedicated server with state for c2");

                await WaitUntilAsync(() => c2Snapshot != null && c2NameDelta != null && c2Manifest != null, description: "c2 late-join catchup");

                Assert(c2Snapshot.Scenes.Count == 1 && c2Snapshot.Scenes[0].SceneId == sceneId, "c2 snapshot mismatch");
                Assert(c2NameDelta.ActorId == actorId && c2NameDelta.Name == "RenamedActor", "c2 delta mismatch");
                Assert(c2Manifest.Files.Count == 1 && c2Manifest.Files[0].RelativePath == "Game/A.cs", "c2 script manifest mismatch");

                lock (c2PacketOrder)
                {
                    int snapIdx = c2PacketOrder.IndexOf(PacketId.SceneSnapshot);
                    int deltaIdx = c2PacketOrder.IndexOf(PacketId.ActorNameChanged);
                    Assert(snapIdx >= 0 && deltaIdx > snapIdx, "ActorNameChanged delta should arrive after SceneSnapshot");
                }
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_DiskPersistence_AcrossRestartAsync()
        {
            string dataDir = CreateTempDataDir();
            var server1 = new DedicatedRoomServer(_ => { });
            var server2 = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();

            try
            {
                var (started1, errStart1) = await server1.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir
                }, IPAddress.Loopback);
                Assert(started1, $"Server 1 start failed: {errStart1}");

                ServerSeedRequestPacket seedReq = null;
                ScriptManifestPacket c1Manifest = null;
                ScriptCommittedPacket c1Committed = null;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                        seedReq = sr;
                    else if (p is ScriptManifestPacket sm)
                        c1Manifest = sm;
                    else if (p is ScriptCommittedPacket sc)
                        c1Committed = sc;
                };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                await WaitUntilAsync(() => seedReq != null && seedReq.IsInitialSeed, description: "c1 seed request");

                var sceneId = Guid.NewGuid();
                var actorId = Guid.NewGuid();
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId, Name = "Persisted", Path = "Content/Persisted.scene", SceneBytes = new byte[] { 5, 6, 7 } }
                    }
                });
                c1.SendPacket(new ScriptManifestUploadPacket
                {
                    ResetScripts = true,
                    Files = new List<ScriptFileContentDto>
                    {
                        new ScriptFileContentDto { RelativePath = "Game/A.cs", ContentUtf8 = "class A { int v = 1; }", Revision = 1, LastAuthor = "Alice" }
                    }
                });

                await WaitUntilAsync(() => c1Manifest != null && c1Manifest.Files.Count == 1, description: "c1 initial manifest");
                string rev1Sha = c1Manifest.Files[0].Sha256;

                c1.SendPacket(new ActorNameChangedPacket { ActorId = actorId, Name = "PersistedActor" });
                c1.SendPacket(new ScriptCommitRequestPacket
                {
                    RelativePath = "Game/A.cs",
                    BaseSha256 = rev1Sha,
                    ContentUtf8 = "class A { int v = 2; }"
                });

                string journalPath = Path.Combine(dataDir, "journal.bin");
                await WaitUntilAsync(() => c1Committed != null && c1Committed.NewRevision == 2 && File.Exists(journalPath) && new FileInfo(journalPath).Length > 0, description: "commit and journal persisted");

                c1.Stop();
                server1.Stop();

                // Restart a fresh DedicatedRoomServer on the same dataDir
                var (started2, errStart2) = await server2.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir
                }, IPAddress.Loopback);
                Assert(started2, $"Server 2 start failed: {errStart2}");

                bool c2SeedRequested = false;
                SceneSnapshotPacket c2Snapshot = null;
                ActorNameChangedPacket c2Delta = null;
                ScriptManifestPacket c2Manifest = null;
                c2.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket)
                        c2SeedRequested = true;
                    else if (p is SceneSnapshotPacket snap)
                        c2Snapshot = snap;
                    else if (p is ActorNameChangedPacket delta)
                        c2Delta = delta;
                    else if (p is ScriptManifestPacket sm)
                        c2Manifest = sm;
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server2.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                Assert(c2.IsDedicatedServer && c2.ServerHasState, "Expected ServerHasState=true after restart");

                await WaitUntilAsync(() => c2Snapshot != null && c2Delta != null && c2Manifest != null, description: "c2 catchup from persisted disk state");
                Assert(!c2SeedRequested, "Server should NOT request seeding after restart when disk state exists");
                Assert(c2Snapshot.Scenes.Count == 1 && c2Snapshot.Scenes[0].SceneId == sceneId, "Persisted snapshot mismatch");
                Assert(c2Delta.ActorId == actorId && c2Delta.Name == "PersistedActor", "Persisted journal delta mismatch");
                Assert(c2Manifest.Files.Count == 1 && c2Manifest.Files[0].RelativePath == "Game/A.cs" && c2Manifest.Files[0].Revision == 2, "Persisted script revision mismatch");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server1.Stop();
                server2.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_ResetRoom_ClearsJournalAndBroadcastsAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                ServerSeedRequestPacket seedReq = null;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                        seedReq = sr;
                };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                await WaitUntilAsync(() => seedReq != null, description: "c1 seed request");

                var sceneId1 = Guid.NewGuid();
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId1, Name = "Initial", Path = "Content/Initial.scene", SceneBytes = new byte[] { 1, 2 } }
                    }
                });
                c1.SendPacket(new ActorNameChangedPacket { ActorId = Guid.NewGuid(), Name = "BeforeReset" });

                string journalPath = Path.Combine(dataDir, "journal.bin");
                await WaitUntilAsync(() => File.Exists(journalPath) && new FileInfo(journalPath).Length > 0, description: "journal populated before reset");

                var c2Snapshots = new List<SceneSnapshotPacket>();
                c2.PacketReceived += (p, _) =>
                {
                    if (p is SceneSnapshotPacket snap)
                    {
                        lock (c2Snapshots)
                            c2Snapshots.Add(snap);
                    }
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                await WaitUntilAsync(() => { lock (c2Snapshots) return c2Snapshots.Count >= 1; }, description: "c2 initial snapshot");

                var sceneId2 = Guid.NewGuid();
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = true,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId2, Name = "ResetScene", Path = "Content/Reset.scene", SceneBytes = new byte[] { 9, 8, 7 } }
                    }
                });

                await WaitUntilAsync(() => { lock (c2Snapshots) return c2Snapshots.Count >= 2; }, description: "c2 resync snapshot after ResetRoom");
                SceneSnapshotPacket resetSnap;
                lock (c2Snapshots)
                    resetSnap = c2Snapshots[1];

                Assert(resetSnap.IsResync, "ResetRoom broadcast should have IsResync=true");
                Assert(resetSnap.Scenes.Count == 1 && resetSnap.Scenes[0].SceneId == sceneId2, "ResetRoom snapshot scene mismatch");

                var verifyStore = new RoomStateStore(dataDir);
                verifyStore.LoadFromDisk();
                Assert(verifyStore.JournalCount == 0, $"Expected RoomStateStore journal to be cleared, found {verifyStore.JournalCount}");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_ScriptCommit_Conflict_And_PullAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                ServerSeedRequestPacket seedReq = null;
                ScriptManifestPacket c1Manifest = null;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                        seedReq = sr;
                    else if (p is ScriptManifestPacket sm)
                        c1Manifest = sm;
                };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                await WaitUntilAsync(() => seedReq != null, description: "c1 seed request");

                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = Guid.NewGuid(), Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1 } }
                    }
                });
                c1.SendPacket(new ScriptManifestUploadPacket
                {
                    ResetScripts = true,
                    Files = new List<ScriptFileContentDto>
                    {
                        new ScriptFileContentDto { RelativePath = "Game/A.cs", ContentUtf8 = "class A { int v = 1; }", Revision = 1, LastAuthor = "Alice" }
                    }
                });

                await WaitUntilAsync(() => c1Manifest != null && c1Manifest.Files.Count == 1, description: "c1 manifest received");
                string rev1Sha = c1Manifest.Files[0].Sha256;

                ScriptManifestPacket c2Manifest = null;
                ScriptCommittedPacket c2Committed = null;
                ScriptCommitConflictPacket c2Conflict = null;
                ScriptPullResponsePacket c2PullResp = null;
                c2.PacketReceived += (p, _) =>
                {
                    if (p is ScriptManifestPacket sm)
                        c2Manifest = sm;
                    else if (p is ScriptCommittedPacket sc)
                        c2Committed = sc;
                    else if (p is ScriptCommitConflictPacket conflict)
                        c2Conflict = conflict;
                    else if (p is ScriptPullResponsePacket pull)
                        c2PullResp = pull;
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                await WaitUntilAsync(() => c2Manifest != null, description: "c2 initial manifest received");

                // Client 1 commits rev 2
                const string rev2Content = "class A { int v = 2; }";
                c1.SendPacket(new ScriptCommitRequestPacket
                {
                    RelativePath = "Game/A.cs",
                    BaseSha256 = rev1Sha,
                    ContentUtf8 = rev2Content
                });

                await WaitUntilAsync(() => c2Committed != null && c2Committed.NewRevision == 2, description: "c2 received rev 2 commit broadcast");

                // Client 2 attempts commit with stale rev 1 BaseSha256
                c2.SendPacket(new ScriptCommitRequestPacket
                {
                    RelativePath = "Game/A.cs",
                    BaseSha256 = rev1Sha,
                    ContentUtf8 = "class A { int v = 999; }"
                });

                await WaitUntilAsync(() => c2Conflict != null, description: "c2 received ScriptCommitConflictPacket");
                Assert(c2Conflict.RelativePath == "Game/A.cs" && c2Conflict.HostRevision == 2, "Conflict metadata mismatch");

                // Client 2 pulls Game/A.cs
                c2.SendPacket(new ScriptPullRequestPacket { RelativePaths = new[] { "Game/A.cs" } });
                await WaitUntilAsync(() => c2PullResp != null, description: "c2 received ScriptPullResponsePacket");

                Assert(c2PullResp.Files.Count == 1, "Expected 1 pulled script file");
                Assert(c2PullResp.Files[0].RelativePath == "Game/A.cs", "Pulled path mismatch");
                Assert(c2PullResp.Files[0].Revision == 2, "Pulled revision mismatch");
                Assert(c2PullResp.Files[0].ContentUtf8 == rev2Content, "Pulled content mismatch");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_DuplicateUsernameReject_DeliversReasonCleanlyAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig
                {
                    Username = "Alice",
                    Host = "127.0.0.1",
                    Port = server.BoundPort
                });
                Assert(ok1, $"Client 1 connect failed: {err1}");

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig
                {
                    Username = "alice",
                    Host = "127.0.0.1",
                    Port = server.BoundPort
                });
                Assert(!ok2, "Duplicate username should be rejected");
                Assert(!string.IsNullOrEmpty(err2) && err2.Contains("already connected", StringComparison.OrdinalIgnoreCase),
                    $"Expected clean reject reason containing 'already connected', got: '{err2}'");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_JoinDuringLiveEdits_NoLostOrDuplicatePacketsAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();
            var c3 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                ServerSeedRequestPacket seedReq = null;
                var c1Names = new Dictionary<Guid, string>();
                long c1MaxSeq = 0;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                        seedReq = sr;
                    else if (p is ActorNameChangedPacket anc)
                    {
                        lock (c1Names)
                        {
                            c1Names[anc.ActorId] = anc.Name;
                            if (anc.Sequence > c1MaxSeq) c1MaxSeq = anc.Sequence;
                        }
                    }
                };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                await WaitUntilAsync(() => seedReq != null, description: "c1 seed request");

                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = Guid.NewGuid(), Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1, 2, 3 } }
                    }
                });
                await WaitUntilAsync(() => server.GetStatusSummary().Contains("Scenes=1"), description: "server persisted initial snapshot");

                SceneSnapshotPacket c2Snap = null;
                var c2Names = new Dictionary<Guid, string>();
                long c2MaxSeq = 0;
                c2.PacketReceived += (p, _) =>
                {
                    if (p is SceneSnapshotPacket snap)
                        c2Snap = snap;
                    else if (p is ActorNameChangedPacket anc)
                    {
                        lock (c2Names)
                        {
                            c2Names[anc.ActorId] = anc.Name;
                            if (anc.Sequence > c2MaxSeq) c2MaxSeq = anc.Sequence;
                        }
                    }
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                await WaitUntilAsync(() => c2Snap != null, description: "c2 initial snapshot");

                SceneSnapshotPacket c3Snap = null;
                var c3Sequences = new List<long>();
                var c3Names = new Dictionary<Guid, string>();
                c3.PacketReceived += (p, _) =>
                {
                    if (p is SceneSnapshotPacket snap)
                        c3Snap = snap;
                    else if (p is ActorNameChangedPacket anc)
                    {
                        lock (c3Sequences)
                        {
                            c3Sequences.Add(anc.Sequence);
                            c3Names[anc.ActorId] = anc.Name;
                        }
                    }
                };

                Guid[] actors = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

                // 2 clients rapidly send 60 total ActorNameChangedPacket edits (seq 2..61)
                var storm1 = Task.Run(async () =>
                {
                    for (int i = 0; i < 30; i++)
                    {
                        Guid actorId = actors[i % 5];
                        string name = $"C1_{i}";
                        lock (c1Names)
                            c1Names[actorId] = name;
                        c1.SendPacket(new ActorNameChangedPacket { ActorId = actorId, Name = name });
                        if (i % 5 == 0) await Task.Delay(2);
                    }
                });
                var storm2 = Task.Run(async () =>
                {
                    for (int i = 0; i < 30; i++)
                    {
                        Guid actorId = actors[5 + (i % 5)];
                        string name = $"C2_{i}";
                        lock (c2Names)
                            c2Names[actorId] = name;
                        c2.SendPacket(new ActorNameChangedPacket { ActorId = actorId, Name = name });
                        if (i % 5 == 0) await Task.Delay(2);
                    }
                });
                var joinMidStorm = Task.Run(async () =>
                {
                    await Task.Delay(5);
                    var (ok3, err3) = await c3.ConnectAsync(new SessionConfig { Username = "Charlie", Host = "127.0.0.1", Port = server.BoundPort });
                    Assert(ok3, $"Client 3 connect failed: {err3}");
                });

                await Task.WhenAll(storm1, storm2, joinMidStorm);

                await WaitUntilAsync(() =>
                {
                    lock (c1Names) if (c1Names.Count < 10) return false;
                    lock (c2Names) if (c2Names.Count < 10) return false;
                    lock (c3Sequences) return c3Snap != null && c3Sequences.Count == 60;
                }, timeoutMs: 8000, description: "all 3 clients receive all 60 edits");

                Assert(c3Snap.Sequence == 1, $"Expected c3 snapshot sequence 1, got {c3Snap.Sequence}");
                lock (c3Sequences)
                {
                    Assert(c3Sequences.Count == 60, $"Expected 60 delta packets on c3, got {c3Sequences.Count}");
                    for (int i = 0; i < 60; i++)
                    {
                        long expected = 2 + i;
                        Assert(c3Sequences[i] == expected, $"Gap/duplicate at index {i}: expected seq {expected}, got {c3Sequences[i]}");
                    }
                }

                lock (c1Names) lock (c2Names) lock (c3Names)
                {
                    Assert(c3Names.Count == 10, $"Expected 10 actors, got {c3Names.Count}");
                    foreach (var kvp in c1Names)
                    {
                        Assert(c2Names.TryGetValue(kvp.Key, out string n2) && n2 == kvp.Value, $"c2 mismatch for actor {kvp.Key}");
                        Assert(c3Names.TryGetValue(kvp.Key, out string n3) && n3 == kvp.Value, $"c3 mismatch for actor {kvp.Key}");
                    }
                }
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                c3.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_CheckpointCompaction_PreservesInFlightDeltasAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();
            var c3 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                var c1SeedRequests = new List<ServerSeedRequestPacket>();
                long c1MaxSeq = 0;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                    {
                        lock (c1SeedRequests)
                            c1SeedRequests.Add(sr);
                    }
                    if (p.Sequence > Volatile.Read(ref c1MaxSeq))
                        Volatile.Write(ref c1MaxSeq, p.Sequence);
                };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                await WaitUntilAsync(() => { lock (c1SeedRequests) return c1SeedRequests.Count >= 1; }, description: "c1 initial seed request");

                var sceneId = Guid.NewGuid();
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId, Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1 } }
                    }
                });
                await WaitUntilAsync(() => server.GetStatusSummary().Contains("Scenes=1"), description: "server persisted initial snapshot");

                SceneSnapshotPacket c2Snap = null;
                long c2MaxSeq = 0;
                c2.PacketReceived += (p, _) =>
                {
                    if (p is SceneSnapshotPacket snap)
                        c2Snap = snap;
                    if (p.Sequence > Volatile.Read(ref c2MaxSeq))
                        Volatile.Write(ref c2MaxSeq, p.Sequence);
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                await WaitUntilAsync(() => c2Snap != null, description: "c2 initial snapshot");

                // Client 1 sends edits seq 2..4
                var actorA = Guid.NewGuid();
                var actorB = Guid.NewGuid();
                c1.SendPacket(new ActorNameChangedPacket { ActorId = actorA, Name = "Edit2" });
                c1.SendPacket(new ActorNameChangedPacket { ActorId = actorA, Name = "Edit3" });
                c1.SendPacket(new ActorNameChangedPacket { ActorId = actorA, Name = "Edit4" });
                await WaitUntilAsync(() => Volatile.Read(ref c2MaxSeq) >= 4, description: "seq 2..4 delivered");

                // Server requests checkpoint at TargetSequence = 4
                bool requested = server.RequestCheckpoint("Test compaction");
                Assert(requested, "RequestCheckpoint should succeed");
                await WaitUntilAsync(() => { lock (c1SeedRequests) return c1SeedRequests.Count >= 2; }, description: "c1 checkpoint seed request");
                ServerSeedRequestPacket cpReq;
                lock (c1SeedRequests)
                    cpReq = c1SeedRequests[1];
                Assert(!cpReq.IsInitialSeed && cpReq.TargetSequence == 4, $"Expected TargetSequence=4, got {cpReq.TargetSequence}");

                // Client 2 sends in-flight edits seq 5..6 BEFORE Client 1 uploads checkpoint
                c2.SendPacket(new ActorNameChangedPacket { ActorId = actorB, Name = "InFlight5" });
                await WaitUntilAsync(() => Volatile.Read(ref c1MaxSeq) >= 5, description: "in-flight seq 5 committed before seq 6");
                c2.SendPacket(new ActorNameChangedPacket { ActorId = actorB, Name = "InFlight6" });
                await WaitUntilAsync(() => Volatile.Read(ref c1MaxSeq) >= 6, description: "in-flight seq 5..6 committed before checkpoint upload");

                // Client 1 uploads checkpoint with BaseSequence = 4
                byte[] checkpointBytes = new byte[] { 42, 43, 44 };
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    BaseSequence = 4,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId, Name = "Main", Path = "Content/Main.scene", SceneBytes = checkpointBytes }
                    }
                });

                string metaPath = Path.Combine(dataDir, "meta.json");
                await WaitUntilAsync(() =>
                {
                    if (!File.Exists(metaPath)) return false;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                        return doc.RootElement.TryGetProperty("SnapshotSequence", out var prop) && prop.GetInt64() == 4;
                    }
                    catch
                    {
                        return false;
                    }
                }, description: "compaction at SnapshotSequence=4 persisted");

                // Client 3 joins: should receive snapshot (Sequence=4) PLUS seq 5 and seq 6
                SceneSnapshotPacket c3Snap = null;
                var c3Deltas = new List<ActorNameChangedPacket>();
                c3.PacketReceived += (p, _) =>
                {
                    if (p is SceneSnapshotPacket snap)
                        c3Snap = snap;
                    else if (p is ActorNameChangedPacket anc)
                    {
                        lock (c3Deltas)
                            c3Deltas.Add(anc);
                    }
                };

                var (ok3, err3) = await c3.ConnectAsync(new SessionConfig { Username = "Charlie", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok3, $"Client 3 connect failed: {err3}");

                await WaitUntilAsync(() =>
                {
                    lock (c3Deltas) return c3Snap != null && c3Deltas.Count >= 2;
                }, description: "c3 receives compacted snapshot and in-flight deltas");

                Assert(c3Snap.Sequence == 4, $"Expected c3 snapshot Sequence=4, got {c3Snap.Sequence}");
                Assert(c3Snap.Scenes.Count == 1 && c3Snap.Scenes[0].SceneBytes.SequenceEqual(checkpointBytes), "Expected compacted snapshot bytes");
                lock (c3Deltas)
                {
                    Assert(c3Deltas.Count == 2, $"Expected exactly 2 post-checkpoint deltas, got {c3Deltas.Count}");
                    Assert(c3Deltas[0].Sequence == 5 && c3Deltas[0].Name == "InFlight5", $"Expected seq 5 InFlight5, got seq {c3Deltas[0].Sequence} {c3Deltas[0].Name}");
                    Assert(c3Deltas[1].Sequence == 6 && c3Deltas[1].Name == "InFlight6", $"Expected seq 6 InFlight6, got seq {c3Deltas[1].Sequence} {c3Deltas[1].Name}");
                }
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                c3.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_DriftDetection_DetectsMismatchAndRecoveryAsync()
        {
            string dataDir = CreateTempDataDir();
            var server = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();

            try
            {
                var (started, startErr) = await server.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started, $"Dedicated server start failed: {startErr}");

                ServerSeedRequestPacket seedReq = null;
                int c1HealthCount = 0;
                c1.PacketReceived += (p, _) =>
                {
                    if (p is ServerSeedRequestPacket sr)
                        seedReq = sr;
                };
                c1.SyncHealthChanged += () => Interlocked.Increment(ref c1HealthCount);

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok1, $"Client 1 connect failed: {err1}");
                await WaitUntilAsync(() => seedReq != null, description: "c1 seed request");

                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = Guid.NewGuid(), Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1, 2 } }
                    }
                });
                await WaitUntilAsync(() => server.GetStatusSummary().Contains("Scenes=1"), description: "server persisted initial snapshot");

                var c2Snapshots = new List<SceneSnapshotPacket>();
                var c2HealthStates = new List<bool?>();
                long c2MaxSeq = 0;
                c2.PacketReceived += (p, _) =>
                {
                    if (p is SceneSnapshotPacket snap)
                    {
                        lock (c2Snapshots)
                            c2Snapshots.Add(snap);
                    }
                    if (p.Sequence > Volatile.Read(ref c2MaxSeq))
                        Volatile.Write(ref c2MaxSeq, p.Sequence);
                };
                c2.SyncHealthChanged += () =>
                {
                    lock (c2HealthStates)
                        c2HealthStates.Add(c2.IsInSync);
                };

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server.BoundPort });
                Assert(ok2, $"Client 2 connect failed: {err2}");
                await WaitUntilAsync(() => { lock (c2Snapshots) return c2Snapshots.Count >= 1; }, description: "c2 initial snapshot");

                // 1. Both report matching checksum at seq 1 -> both receive IsInSync == true
                c1.SendPacket(new SceneChecksumPacket { Sequence = 1, ChecksumSha256 = "hash_seq1", SceneCount = 1, ActorCount = 3 });
                c2.SendPacket(new SceneChecksumPacket { Sequence = 1, ChecksumSha256 = "hash_seq1", SceneCount = 1, ActorCount = 3 });

                await WaitUntilAsync(() =>
                {
                    if (Volatile.Read(ref c1HealthCount) < 1 || c1.IsInSync != true) return false;
                    lock (c2HealthStates) return c2HealthStates.Count >= 1 && c2.IsInSync == true;
                }, description: "both clients receive IsInSync=true at seq 1");

                // 2. Advance to seq 2, c2 reports mismatched checksum -> c2 receives IsInSync == false
                c1.SendPacket(new ActorNameChangedPacket { ActorId = Guid.NewGuid(), Name = "Updated" });
                await WaitUntilAsync(() => Volatile.Read(ref c2MaxSeq) >= 2, description: "seq 2 reached on c2");

                int beforeDriftCount;
                lock (c2HealthStates) beforeDriftCount = c2HealthStates.Count;
                c1.SendPacket(new SceneChecksumPacket { Sequence = 2, ChecksumSha256 = "hash_seq2_good", SceneCount = 1, ActorCount = 3 });
                c2.SendPacket(new SceneChecksumPacket { Sequence = 2, ChecksumSha256 = "hash_seq2_BAD", SceneCount = 1, ActorCount = 3 });

                await WaitUntilAsync(() =>
                {
                    lock (c2HealthStates) return c2HealthStates.Count > beforeDriftCount && c2.IsInSync == false;
                }, description: "c2 receives IsInSync=false on drift");

                // 3. c2 resyncs and reports matching checksum -> c2 receives IsInSync == true
                int beforeRecoverCount;
                lock (c2HealthStates) beforeRecoverCount = c2HealthStates.Count;
                c2.RequestResync("Recover from drift");
                await WaitUntilAsync(() => { lock (c2Snapshots) return c2Snapshots.Count >= 2; }, description: "c2 resync snapshot");

                c2.SendPacket(new SceneChecksumPacket { Sequence = 2, ChecksumSha256 = "hash_seq2_good", SceneCount = 1, ActorCount = 3 });
                await WaitUntilAsync(() =>
                {
                    lock (c2HealthStates) return c2HealthStates.Count > beforeRecoverCount && c2.IsInSync == true;
                }, description: "c2 recovers to IsInSync=true");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                server.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_MultiClientChaosConvergenceAsync()
        {
            string dataDir = CreateTempDataDir();
            var server1 = new DedicatedRoomServer(_ => { });
            var server2 = new DedicatedRoomServer(_ => { });
            var clients = new List<CollaborateClient>();

            try
            {
                var (started1, errStart1) = await server1.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started1, $"Server 1 start failed: {errStart1}");

                var c1 = new CollaborateClient();
                var c2 = new CollaborateClient();
                var c3 = new CollaborateClient();
                var c4 = new CollaborateClient();
                clients.AddRange(new[] { c1, c2, c3, c4 });

                var m1 = new ChaosSceneModel();
                var m2 = new ChaosSceneModel();
                var m3 = new ChaosSceneModel();
                var m4 = new ChaosSceneModel();

                ServerSeedRequestPacket c1SeedReq = null;
                var checkpointReqs = new List<(CollaborateClient Client, ChaosSceneModel Model, long TargetSeq)>();
                string latestScriptSha = null;
                int latestScriptRev = 0;
                object scriptMetaLock = new object();

                void AttachModel(CollaborateClient client, ChaosSceneModel model, bool trackSeed)
                {
                    client.PacketReceived += (p, _) =>
                    {
                        if (trackSeed && p is ServerSeedRequestPacket sr)
                        {
                            if (sr.IsInitialSeed)
                                c1SeedReq = sr;
                            else
                            {
                                lock (checkpointReqs)
                                    checkpointReqs.Add((client, model, sr.TargetSequence));
                            }
                        }
                        if (p is ScriptManifestPacket sm && sm.Files.Count > 0)
                        {
                            lock (scriptMetaLock)
                            {
                                latestScriptSha = sm.Files[0].Sha256;
                                latestScriptRev = sm.Files[0].Revision;
                            }
                        }
                        else if (p is ScriptCommittedPacket sc)
                        {
                            lock (scriptMetaLock)
                            {
                                latestScriptSha = sc.NewSha256;
                                latestScriptRev = sc.NewRevision;
                            }
                        }
                        model.ApplyPacket(p);
                    };
                }

                AttachModel(c1, m1, trackSeed: true);
                AttachModel(c2, m2, trackSeed: false);
                AttachModel(c3, m3, trackSeed: false);
                AttachModel(c4, m4, trackSeed: false);

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Chaos1", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok1, $"c1 connect failed: {err1}");
                await WaitUntilAsync(() => c1SeedReq != null, description: "c1 seed request");

                // Seed initial state with 10 actors and 1 script
                var seedIds = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
                var initialActors = seedIds.Select((id, idx) => new ChaosActor
                {
                    Id = id,
                    Name = $"Actor_{idx}",
                    OrderInParent = idx,
                    IsActive = true,
                    Transform = new NetTransform(new NetVec3(idx, 0, 0), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)),
                    ActorJson = "{}"
                }).ToList();

                m1.SeedInitial(initialActors);
                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    ResetRoom = false,
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = Guid.NewGuid(), Name = "ChaosScene", Path = "Content/Chaos.scene", SceneBytes = ChaosSceneModel.SerializeActors(initialActors) }
                    }
                });
                c1.SendPacket(new ScriptManifestUploadPacket
                {
                    ResetScripts = true,
                    Files = new List<ScriptFileContentDto>
                    {
                        new ScriptFileContentDto { RelativePath = "Game/Chaos.cs", ContentUtf8 = "class Chaos { int v = 0; }", Revision = 1, LastAuthor = "Chaos1" }
                    }
                });

                await WaitUntilAsync(() =>
                {
                    lock (scriptMetaLock) return latestScriptRev == 1;
                }, description: "initial script manifest");

                Assert((await c2.ConnectAsync(new SessionConfig { Username = "Chaos2", Host = "127.0.0.1", Port = server1.BoundPort })).Success, "c2 connect");
                Assert((await c3.ConnectAsync(new SessionConfig { Username = "Chaos3", Host = "127.0.0.1", Port = server1.BoundPort })).Success, "c3 connect");
                Assert((await c4.ConnectAsync(new SessionConfig { Username = "Chaos4", Host = "127.0.0.1", Port = server1.BoundPort })).Success, "c4 connect");

                await WaitUntilAsync(
                    () => m2.HasSnapshot && !c2.IsCatchingUp && m3.HasSnapshot && !c3.IsCatchingUp && m4.HasSnapshot && !c4.IsCatchingUp,
                    description: "all 4 clients received initial snapshot");

                // 220 randomized concurrent operations across 4 clients (each client owns a disjoint actor partition so concurrent writes commute)
                var rng = new Random(42);
                var clientActors = new List<Guid>[4];
                for (int w = 0; w < 4; w++)
                    clientActors[w] = new List<Guid>();
                for (int i = 0; i < seedIds.Count; i++)
                    clientActors[i % 4].Add(seedIds[i]);

                bool c4Rejoined = false;
                var activeWriters = new[] { c1, c2, c3, c4 };
                var activeModels = new[] { m1, m2, m3, m4 };

                void SendAndApplyLocal(int wIdx, Packet pkt)
                {
                    activeModels[wIdx].ApplyPacket(pkt);
                    activeWriters[wIdx].SendPacket(pkt);
                }

                for (int op = 0; op < 220; op++)
                {
                    if (op == 90)
                    {
                        // Mid-run checkpoint request
                        server1.RequestCheckpoint("Chaos mid-run checkpoint");
                    }
                    else if (op == 120)
                    {
                        // Disconnect c4 mid-run
                        c4.Stop();
                    }
                    else if (op == 160 && !c4Rejoined)
                    {
                        // Late rejoin as a fresh client instance
                        c4 = new CollaborateClient();
                        m4 = new ChaosSceneModel();
                        AttachModel(c4, m4, trackSeed: false);
                        clients.Add(c4);
                        var (reOk, reErr) = await c4.ConnectAsync(new SessionConfig { Username = "Chaos4_Rejoin", Host = "127.0.0.1", Port = server1.BoundPort });
                        Assert(reOk, $"c4 rejoin failed: {reErr}");
                        await WaitUntilAsync(() => m4.HasSnapshot && !c4.IsCatchingUp, description: "c4 rejoin catchup complete");
                        activeWriters[3] = c4;
                        activeModels[3] = m4;
                        c4Rejoined = true;
                    }

                    // Process any pending checkpoint upload once the target client reaches TargetSequence
                    (CollaborateClient Client, ChaosSceneModel Model, long TargetSeq)? pendingCp = null;
                    lock (checkpointReqs)
                    {
                        if (checkpointReqs.Count > 0 && checkpointReqs[0].Model.MaxSequence >= checkpointReqs[0].TargetSeq)
                        {
                            pendingCp = checkpointReqs[0];
                            checkpointReqs.RemoveAt(0);
                        }
                    }
                    if (pendingCp.HasValue)
                    {
                        var cp = pendingCp.Value;
                        byte[] cpBytes = cp.Model.SerializeSnapshotAtOrCurrent();
                        cp.Client.SendPacket(new SceneSnapshotUploadPacket
                        {
                            ResetRoom = false,
                            BaseSequence = cp.TargetSeq,
                            Scenes = new List<SceneEntryDto>
                            {
                                new SceneEntryDto { SceneId = Guid.NewGuid(), Name = "ChaosScene", Path = "Content/Chaos.scene", SceneBytes = cpBytes }
                            }
                        });
                    }

                    int activeCount = (op >= 120 && !c4Rejoined) ? 3 : 4;
                    int wIdx = op % activeCount;
                    if (!activeWriters[wIdx].IsRunning) wIdx = 0;

                    int kind = rng.Next(100);
                    if (kind < 20)
                    {
                        // Spawn
                        var newId = Guid.NewGuid();
                        clientActors[wIdx].Add(newId);
                        SendAndApplyLocal(wIdx, new ActorSpawnedPacket
                        {
                            RootActorId = newId,
                            ParentId = Guid.Empty,
                            OrderInParent = op,
                            ActorBytes = Encoding.UTF8.GetBytes($"Spawned_{op}")
                        });
                    }
                    else if (kind < 30)
                    {
                        // Delete (keep at least 2 actors per partition)
                        if (clientActors[wIdx].Count > 2)
                        {
                            int idx = rng.Next(clientActors[wIdx].Count);
                            Guid delId = clientActors[wIdx][idx];
                            clientActors[wIdx].RemoveAt(idx);
                            SendAndApplyLocal(wIdx, new ActorDeletedPacket { ActorIds = new[] { delId } });
                        }
                    }
                    else if (kind < 55)
                    {
                        // Rename
                        Guid targetId = clientActors[wIdx][rng.Next(clientActors[wIdx].Count)];
                        SendAndApplyLocal(wIdx, new ActorNameChangedPacket { ActorId = targetId, Name = $"Renamed_{op}" });
                    }
                    else if (kind < 75)
                    {
                        // Transform
                        Guid targetId = clientActors[wIdx][rng.Next(clientActors[wIdx].Count)];
                        SendAndApplyLocal(wIdx, new ActorTransformPacket
                        {
                            ActorIds = new[] { targetId },
                            LocalTransforms = new[]
                            {
                                new NetTransform(
                                    new NetVec3((float)rng.NextDouble() * 100f, (float)rng.NextDouble() * 100f, (float)rng.NextDouble() * 100f),
                                    new NetQuat(0, 0, 0, 1),
                                    new NetFloat3(1, 1, 1))
                            },
                            IsFinal = true
                        });
                    }
                    else if (kind < 88)
                    {
                        // Property patch
                        Guid targetId = clientActors[wIdx][rng.Next(clientActors[wIdx].Count)];
                        SendAndApplyLocal(wIdx, new ActorPropertiesPacket
                        {
                            ActorId = targetId,
                            Name = $"PropName_{op}",
                            IsActive = (op % 2) == 0,
                            LocalTransform = new NetTransform(new NetVec3(op, 1, 2), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)),
                            ActorJson = $"{{\"Tag\":{op}}}"
                        });
                    }
                    else if (kind < 95)
                    {
                        // Edit lock acquire/release
                        Guid targetId = clientActors[wIdx][rng.Next(clientActors[wIdx].Count)];
                        activeWriters[wIdx].RequestEditLock(new[] { targetId }, (op % 2) == 0);
                    }
                    else
                    {
                        // Script commit (using latest known SHA)
                        string baseSha;
                        lock (scriptMetaLock)
                            baseSha = latestScriptSha;
                        activeWriters[wIdx].SendPacket(new ScriptCommitRequestPacket
                        {
                            RelativePath = "Game/Chaos.cs",
                            BaseSha256 = baseSha,
                            ContentUtf8 = $"class Chaos {{ int v = {op}; }}"
                        });
                    }

                    if (op % 4 == 3)
                        await Task.Delay(1);
                }

                // Wait for all 4 active clients to converge to the exact same state hash
                try
                {
                    await WaitUntilAsync(() =>
                    {
                        if (!m4.HasSnapshot || m1.ScriptCount != 1 || m4.ScriptCount != 1)
                            return false;
                        string s1 = m1.ComputeStateHash();
                        return s1 == m2.ComputeStateHash() && s1 == m3.ComputeStateHash() && s1 == m4.ComputeStateHash();
                    }, timeoutMs: 5000, description: "all 4 chaos clients converge to identical state hash");
                }
                catch (TimeoutException ex)
                {
                    throw new InvalidOperationException(
                        $"{ex.Message} | m1=(snap={m1.HasSnapshot},seq={m1.MaxSequence},scr={m1.ScriptCount},act={m1.ActorCount},h={m1.ComputeStateHash()}) " +
                        $"m2=(snap={m2.HasSnapshot},seq={m2.MaxSequence},scr={m2.ScriptCount},act={m2.ActorCount},h={m2.ComputeStateHash()}) " +
                        $"m3=(snap={m3.HasSnapshot},seq={m3.MaxSequence},scr={m3.ScriptCount},act={m3.ActorCount},h={m3.ComputeStateHash()}) " +
                        $"m4=(snap={m4.HasSnapshot},seq={m4.MaxSequence},scr={m4.ScriptCount},act={m4.ActorCount},h={m4.ComputeStateHash()}) | diff(m1,m4)={ChaosSceneModel.DescribeDiff(m1, m4)}");
                }

                string h1 = m1.ComputeStateHash();
                string h2 = m2.ComputeStateHash();
                string h3 = m3.ComputeStateHash();
                string h4 = m4.ComputeStateHash();
                Assert(h1 == h2 && h2 == h3 && h3 == h4, $"Live chaos clients diverged! h1={h1}, h2={h2}, h3={h3}, h4={h4}");

                long maxSeenSeq = new[] { m1.MaxSequence, m2.MaxSequence, m3.MaxSequence, m4.MaxSequence }.Max();

                // Stop all clients and server1, then restart server2 on the same dataDir
                foreach (var c in clients)
                    c.Stop();
                server1.Stop();

                var (started2, errStart2) = await server2.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started2, $"Server 2 restart failed: {errStart2}");

                var cLate = new CollaborateClient();
                var mLate = new ChaosSceneModel();
                clients.Add(cLate);
                AttachModel(cLate, mLate, trackSeed: false);

                var (okLate, errLate) = await cLate.ConnectAsync(new SessionConfig { Username = "PostRestartJoiner", Host = "127.0.0.1", Port = server2.BoundPort });
                Assert(okLate, $"Post-restart joiner connect failed: {errLate}");

                await WaitUntilAsync(() => mLate.HasSnapshot && mLate.MaxSequence >= maxSeenSeq && mLate.ScriptCount == 1,
                    timeoutMs: 8000, description: "post-restart joiner catches up to full state");

                string hLate = mLate.ComputeStateHash();
                Assert(hLate == h1, $"Post-restart joiner diverged from live clients! expected={h1}, got={hLate}");
            }
            finally
            {
                foreach (var c in clients)
                    c.Stop();
                server1.Stop();
                server2.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static async Task DedicatedServer_PropertiesAndTerrainPatch_JournalAndReplayAsync()
        {
            string dataDir = CreateTempDataDir();
            var server1 = new DedicatedRoomServer(_ => { });
            var server2 = new DedicatedRoomServer(_ => { });
            var hostServer = new CollaborateServer();
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();
            var c3 = new CollaborateClient();
            var cLate = new CollaborateClient();
            var cHostPeer = new CollaborateClient();

            try
            {
                // Part 1: DedicatedRoomServer live delivery, live late-join catchup, and restart persistence
                var (started1, errStart1) = await server1.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started1, $"Server 1 start failed: {errStart1}");

                var c1SeedRequests = new List<ServerSeedRequestPacket>();
                var c2Received = new List<Packet>();
                var c3Received = new List<Packet>();
                var cLateReceived = new List<Packet>();
                c1.PacketReceived += (p, _) => { if (p is ServerSeedRequestPacket sr) lock (c1SeedRequests) c1SeedRequests.Add(sr); };
                c2.PacketReceived += (p, _) => { lock (c2Received) c2Received.Add(p); };
                c3.PacketReceived += (p, _) => { lock (c3Received) c3Received.Add(p); };
                cLate.PacketReceived += (p, _) => { lock (cLateReceived) cLateReceived.Add(p); };

                var (ok1, err1) = await c1.ConnectAsync(new SessionConfig { Username = "Author", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok1, $"c1 connect failed: {err1}");
                await WaitUntilAsync(() => { lock (c1SeedRequests) return c1SeedRequests.Count == 1; }, description: "c1 seed request");

                Guid sceneId = Guid.NewGuid();
                Guid actorId = Guid.NewGuid();
                Guid scriptId = Guid.NewGuid();
                Guid terrainId = Guid.NewGuid();
                Guid matId = Guid.NewGuid();

                c1.SendPacket(new SceneSnapshotUploadPacket
                {
                    Scenes = new List<SceneEntryDto>
                    {
                        new SceneEntryDto { SceneId = sceneId, Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1, 2, 3 } }
                    }
                });

                var (ok2, err2) = await c2.ConnectAsync(new SessionConfig { Username = "LivePeer", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok2, $"c2 connect failed: {err2}");
                await WaitUntilAsync(() =>
                {
                    lock (c2Received)
                        return c2Received.Any(p => p is SceneSnapshotPacket) && !c2.IsCatchingUp;
                }, description: "c2 receives initial snapshot");

                c1.SendPacket(new ActorPropertiesPacket
                {
                    ActorId = actorId,
                    ActorJson = "{\"Brightness\":4.5}",
                    Name = "SunLight",
                    IsActive = true,
                    IsPartialPatch = true
                });
                c1.SendPacket(new ActorPropertiesPacket
                {
                    ActorId = actorId,
                    ActorJson = "{\"Name\":\"SunLightFull\",\"Brightness\":8.0}",
                    Name = "SunLightFull",
                    IsActive = false,
                    IsPartialPatch = false
                });
                c1.SendPacket(new ScriptPropertiesPacket
                {
                    ActorId = actorId,
                    ScriptId = scriptId,
                    Enabled = true,
                    OrderInParent = 2,
                    ScriptJson = "{\"Speed\":12.5}",
                    IsPartialPatch = true
                });
                c1.SendPacket(new TerrainPatchPacket
                {
                    TerrainId = terrainId,
                    Action = TerrainPatchAction.AddOrUpdatePatch,
                    PatchX = 0,
                    PatchZ = 0,
                    PatchData = "height_data_v1"
                });
                c1.SendPacket(new TerrainPatchPacket
                {
                    TerrainId = terrainId,
                    Action = TerrainPatchAction.SetChunkMaterial,
                    PatchX = 0,
                    PatchZ = 0,
                    ChunkX = 1,
                    ChunkZ = 2,
                    MaterialId = matId
                });
                c1.SendPacket(new TerrainPatchPacket
                {
                    TerrainId = terrainId,
                    Action = TerrainPatchAction.DeletePatch,
                    PatchX = 1,
                    PatchZ = -1
                });

                void AssertMutationPackets(List<Packet> received, string label)
                {
                    List<Packet> snapshot;
                    lock (received)
                        snapshot = received.ToList();

                    var actorProps = snapshot.OfType<ActorPropertiesPacket>().ToList();
                    var scriptProps = snapshot.OfType<ScriptPropertiesPacket>().ToList();
                    var patches = snapshot.OfType<TerrainPatchPacket>().ToList();

                    Assert(actorProps.Count == 2, $"{label}: expected 2 ActorPropertiesPacket, got {actorProps.Count}");
                    Assert(actorProps[0].ActorId == actorId && actorProps[0].IsPartialPatch && actorProps[0].ActorJson == "{\"Brightness\":4.5}" && actorProps[0].Name == "SunLight" && actorProps[0].IsActive, $"{label}: actorProps[0] mismatch");
                    Assert(actorProps[1].ActorId == actorId && !actorProps[1].IsPartialPatch && actorProps[1].ActorJson == "{\"Name\":\"SunLightFull\",\"Brightness\":8.0}" && actorProps[1].Name == "SunLightFull" && !actorProps[1].IsActive, $"{label}: actorProps[1] mismatch");

                    Assert(scriptProps.Count == 1, $"{label}: expected 1 ScriptPropertiesPacket, got {scriptProps.Count}");
                    Assert(scriptProps[0].ActorId == actorId && scriptProps[0].ScriptId == scriptId && scriptProps[0].Enabled && scriptProps[0].OrderInParent == 2 && scriptProps[0].IsPartialPatch && scriptProps[0].ScriptJson == "{\"Speed\":12.5}", $"{label}: scriptProps[0] mismatch");

                    Assert(patches.Count == 3, $"{label}: expected 3 TerrainPatchPacket, got {patches.Count}");
                    Assert(patches[0].TerrainId == terrainId && patches[0].Action == TerrainPatchAction.AddOrUpdatePatch && patches[0].PatchX == 0 && patches[0].PatchZ == 0 && patches[0].PatchData == "height_data_v1", $"{label}: patches[0] mismatch");
                    Assert(patches[1].TerrainId == terrainId && patches[1].Action == TerrainPatchAction.SetChunkMaterial && patches[1].PatchX == 0 && patches[1].PatchZ == 0 && patches[1].ChunkX == 1 && patches[1].ChunkZ == 2 && patches[1].MaterialId == matId, $"{label}: patches[1] mismatch");
                    Assert(patches[2].TerrainId == terrainId && patches[2].Action == TerrainPatchAction.DeletePatch && patches[2].PatchX == 1 && patches[2].PatchZ == -1, $"{label}: patches[2] mismatch");
                }

                await WaitUntilAsync(() =>
                {
                    lock (c2Received)
                    {
                        return c2Received.OfType<ActorPropertiesPacket>().Count() == 2
                            && c2Received.OfType<ScriptPropertiesPacket>().Count() == 1
                            && c2Received.OfType<TerrainPatchPacket>().Count() == 3;
                    }
                }, description: "c2 receives all property and terrain patch packets live");
                AssertMutationPackets(c2Received, "c2 live");

                // Connect live late-joiner c3 before server1 stops
                var (ok3, err3) = await c3.ConnectAsync(new SessionConfig { Username = "LiveLateJoiner", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok3, $"c3 connect failed: {err3}");
                await WaitUntilAsync(() =>
                {
                    lock (c3Received)
                    {
                        return c3Received.OfType<SceneSnapshotPacket>().Any()
                            && !c3.IsCatchingUp
                            && c3Received.OfType<ActorPropertiesPacket>().Count() == 2
                            && c3Received.OfType<ScriptPropertiesPacket>().Count() == 1
                            && c3Received.OfType<TerrainPatchPacket>().Count() == 3;
                    }
                }, description: "c3 catches up to all property and terrain patch packets live");
                AssertMutationPackets(c3Received, "c3 live late-join");

                c1.Stop();
                c2.Stop();
                c3.Stop();
                server1.Stop();

                // Restart server2 on the same dataDir and verify late-join replay
                var (started2, errStart2) = await server2.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started2, $"Server 2 restart failed: {errStart2}");

                var (okLate, errLate) = await cLate.ConnectAsync(new SessionConfig { Username = "PostRestartJoiner", Host = "127.0.0.1", Port = server2.BoundPort });
                Assert(okLate, $"cLate connect failed: {errLate}");

                await WaitUntilAsync(() =>
                {
                    lock (cLateReceived)
                    {
                        return cLateReceived.OfType<SceneSnapshotPacket>().Any()
                            && !cLate.IsCatchingUp
                            && cLateReceived.OfType<ActorPropertiesPacket>().Count() == 2
                            && cLateReceived.OfType<ScriptPropertiesPacket>().Count() == 1
                            && cLateReceived.OfType<TerrainPatchPacket>().Count() == 3;
                    }
                }, description: "cLate replays all property and terrain patch packets after restart");
                AssertMutationPackets(cLateReceived, "cLate post-restart");

                // Part 2: CollaborateServer sequence increment rules for IsSceneMutationPacket
                var (hostStarted, hostErr) = await hostServer.StartAsync(new SessionConfig { Username = "Host", Host = "127.0.0.1", Port = 0 }, IPAddress.Loopback);
                Assert(hostStarted, $"CollaborateServer start failed: {hostErr}");

                var peerPackets = new List<Packet>();
                cHostPeer.PacketReceived += (p, _) => { lock (peerPackets) peerPackets.Add(p); };
                var (peerOk, peerErr) = await cHostPeer.ConnectAsync(new SessionConfig { Username = "Peer", Host = "127.0.0.1", Port = hostServer.BoundPort });
                Assert(peerOk, $"cHostPeer connect failed: {peerErr}");

                hostServer.SendPacket(new ActorTransformPacket
                {
                    ActorIds = new[] { actorId },
                    LocalTransforms = new[] { new NetTransform() },
                    IsFinal = false
                });
                hostServer.SendPacket(new ActorTransformPacket
                {
                    ActorIds = new[] { actorId },
                    LocalTransforms = new[] { new NetTransform() },
                    IsFinal = true
                });
                hostServer.SendPacket(new ActorPropertiesPacket
                {
                    ActorId = actorId,
                    ActorJson = "{\"Brightness\":9.0}",
                    IsPartialPatch = true
                });
                hostServer.SendPacket(new ScriptPropertiesPacket
                {
                    ActorId = actorId,
                    ScriptId = scriptId,
                    Enabled = true,
                    OrderInParent = 0,
                    ScriptJson = "{\"Speed\":4.0}",
                    IsPartialPatch = true
                });
                hostServer.SendPacket(new TerrainPatchPacket
                {
                    TerrainId = terrainId,
                    Action = TerrainPatchAction.AddOrUpdatePatch,
                    PatchX = 2,
                    PatchZ = 3,
                    PatchData = "p23"
                });

                await WaitUntilAsync(() =>
                {
                    lock (peerPackets)
                        return peerPackets.OfType<TerrainPatchPacket>().Any();
                }, description: "peer receives host mutations");

                List<Packet> hostOrdered;
                lock (peerPackets)
                    hostOrdered = peerPackets.Where(p => p is ActorTransformPacket || p is ActorPropertiesPacket || p is ScriptPropertiesPacket || p is TerrainPatchPacket).ToList();

                Assert(hostOrdered.Count == 5, $"Expected 5 host packets, got {hostOrdered.Count}");
                Assert(hostOrdered[0].Sequence == 0, $"Non-final ActorTransformPacket should have Sequence 0, got {hostOrdered[0].Sequence}");
                Assert(hostOrdered[1].Sequence == 1, $"Final ActorTransformPacket should have Sequence 1, got {hostOrdered[1].Sequence}");
                Assert(hostOrdered[2].Sequence == 2, $"ActorPropertiesPacket should have Sequence 2, got {hostOrdered[2].Sequence}");
                Assert(hostOrdered[3].Sequence == 3, $"ScriptPropertiesPacket should have Sequence 3, got {hostOrdered[3].Sequence}");
                Assert(hostOrdered[4].Sequence == 4, $"TerrainPatchPacket should have Sequence 4, got {hostOrdered[4].Sequence}");
                Assert(hostServer.LastAppliedSequence == 4, $"Expected hostServer.LastAppliedSequence == 4, got {hostServer.LastAppliedSequence}");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                c3.Stop();
                cLate.Stop();
                cHostPeer.Stop();
                hostServer.Stop();
                server1.Stop();
                server2.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private static Task SettingsStore_SaveLoad_PerProject_RememberPassword_And_CorruptRecoveryAsync()
        {
            string tempDir = CreateTempDataDir();
            string settingsPath = Path.Combine(tempDir, "nested", "settings.json");

            try
            {
                string projA = Path.Combine(tempDir, "ProjectA");
                string projB = Path.Combine(tempDir, "ProjectB");
                string projC = Path.Combine(tempDir, "ProjectC");

                // 1. Missing file returns defaults
                var def = CollaborateSettingsStore.Load(settingsPath, projA, "FallbackUser", out bool rememberDef, out bool syncScriptsDef, out bool pushDef);
                Assert(rememberDef && !syncScriptsDef && pushDef, "Default workflow flags should be remember=true, syncScripts=false, push=true");
                Assert(def.Username == "FallbackUser" && def.Host == "127.0.0.1" && def.Port == 25874 && def.Password == string.Empty, "Default loaded settings mismatch");

                // 2. Save Project A with RememberPassword = true and load with trailing separator / different casing
                var cfgA = new SessionConfig
                {
                    Username = "Alice",
                    Host = "10.0.0.5",
                    Port = 26000,
                    Color = new NetColor(0.2f, 0.4f, 0.8f, 0.9f),
                    Password = "s3cr3t"
                };
                CollaborateSettingsStore.Save(settingsPath, projA, cfgA, rememberPassword: true, syncScriptDrafts: true, pushAfterPublish: false);

                string projAVariant = projA + Path.DirectorySeparatorChar;
                if (OperatingSystem.IsWindows())
                    projAVariant = projAVariant.ToUpperInvariant();

                var loadedA = CollaborateSettingsStore.Load(settingsPath, projAVariant, "FallbackUser", out bool rememberA, out bool syncScriptsA, out bool pushA);
                Assert(rememberA && syncScriptsA && !pushA, "Project A workflow flags mismatch");
                Assert(loadedA.Username == "Alice" && loadedA.Host == "10.0.0.5" && loadedA.Port == 26000 && loadedA.Password == "s3cr3t", "Project A settings mismatch");
                Assert(Math.Abs(loadedA.Color.R - 0.2f) < 0.001f && Math.Abs(loadedA.Color.G - 0.4f) < 0.001f && Math.Abs(loadedA.Color.B - 0.8f) < 0.001f && Math.Abs(loadedA.Color.A - 0.9f) < 0.001f, "Project A color mismatch");

                // 3. Save Project B with RememberPassword = false and verify password is not written while Project A remains intact
                var cfgB = new SessionConfig
                {
                    Username = "Bob",
                    Host = "192.168.1.9",
                    Port = 25875,
                    Color = new NetColor(0.9f, 0.3f, 0.1f, 1.0f),
                    Password = "topsecret"
                };
                CollaborateSettingsStore.Save(settingsPath, projB, cfgB, rememberPassword: false);

                string rawAfterB = File.ReadAllText(settingsPath);
                Assert(!rawAfterB.Contains("topsecret", StringComparison.Ordinal), "Unremembered password must not be persisted to disk");

                var loadedB = CollaborateSettingsStore.Load(settingsPath, projB, "FallbackUser", out bool rememberB);
                Assert(!rememberB && loadedB.Password == string.Empty && loadedB.Username == "Bob" && loadedB.Host == "192.168.1.9" && loadedB.Port == 25875, "Project B settings mismatch");

                var loadedAAgain = CollaborateSettingsStore.Load(settingsPath, projA, "FallbackUser", out bool rememberAAgain);
                Assert(rememberAAgain && loadedAAgain.Username == "Alice" && loadedAAgain.Password == "s3cr3t", "Project A should remain intact after saving Project B");

                // 4. Re-save Project A with RememberPassword = false and verify old password is removed from disk
                CollaborateSettingsStore.Save(settingsPath, projA, cfgA, rememberPassword: false);
                string rawAfterAClear = File.ReadAllText(settingsPath);
                Assert(!rawAfterAClear.Contains("s3cr3t", StringComparison.Ordinal), "Cleared password must be removed from disk");
                var loadedACleared = CollaborateSettingsStore.Load(settingsPath, projA, "FallbackUser", out bool rememberACleared);
                Assert(!rememberACleared && loadedACleared.Password == string.Empty, "Cleared Project A password should load as empty");

                // 5. Unknown Project C falls back to Last (most recently saved Project A settings)
                var loadedC = CollaborateSettingsStore.Load(settingsPath, projC, "FallbackUser", out bool rememberC);
                Assert(!rememberC && loadedC.Username == "Alice" && loadedC.Host == "10.0.0.5" && loadedC.Port == 26000 && loadedC.Password == string.Empty, "Unknown project should fall back to Last entry");

                // 6. Sanitization of invalid values and corrupt JSON recovery
                var invalidCfg = new SessionConfig
                {
                    Username = "   ",
                    Host = "  ",
                    Port = 99999,
                    Color = new NetColor(float.NaN, -1.0f, 2.0f, 0.0f),
                    Password = "pw"
                };
                CollaborateSettingsStore.Save(settingsPath, projC, invalidCfg, rememberPassword: true);
                var sanitizedC = CollaborateSettingsStore.Load(settingsPath, projC, "FallbackUser", out bool rememberSanitized);
                Assert(rememberSanitized && sanitizedC.Username == "User" && sanitizedC.Host == "127.0.0.1" && sanitizedC.Port == 25874, "Invalid string/port sanitization mismatch");
                Assert(sanitizedC.Color.R >= 0.0f && sanitizedC.Color.R <= 1.0f && sanitizedC.Color.G == 0.0f && sanitizedC.Color.B == 1.0f && sanitizedC.Color.A == 1.0f, "Invalid color sanitization mismatch");

                File.WriteAllText(settingsPath, "{not json");
                var corruptFallback = CollaborateSettingsStore.Load(settingsPath, projA, "SafeUser", out bool rememberCorrupt);
                Assert(rememberCorrupt && corruptFallback.Username == "SafeUser" && corruptFallback.Host == "127.0.0.1" && corruptFallback.Port == 25874 && corruptFallback.Password == string.Empty, "Corrupt JSON recovery failed");
            }
            finally
            {
                DeleteTempDataDir(tempDir);
            }

            return Task.CompletedTask;
        }

        private static Task GitHelper_PublishOnlyScenes_PreservesStagedCode_And_PullFastForwardAsync()
        {
            string tempDir = CreateTempDataDir();
            string bareDir = Path.Combine(tempDir, "remote.git");
            string cloneA = Path.Combine(tempDir, "cloneA");
            string cloneB = Path.Combine(tempDir, "cloneB");

            static void RunGitOrThrow(string cwd, params string[] args)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = cwd
                };
                psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
                foreach (string a in args)
                    psi.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(psi);
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(15000);
                if (p.ExitCode != 0)
                    throw new InvalidOperationException($"git {string.Join(" ", args)} failed ({p.ExitCode}): {stderr}\n{stdout}");
            }

            try
            {
                Directory.CreateDirectory(bareDir);
                RunGitOrThrow(bareDir, "init", "--bare");
                RunGitOrThrow(tempDir, "clone", bareDir, cloneA);
                RunGitOrThrow(cloneA, "config", "user.name", "Alice");
                RunGitOrThrow(cloneA, "config", "user.email", "alice@example.com");
                RunGitOrThrow(cloneA, "checkout", "-b", "main");

                Directory.CreateDirectory(Path.Combine(cloneA, "Content"));
                Directory.CreateDirectory(Path.Combine(cloneA, "Source"));
                File.WriteAllText(Path.Combine(cloneA, "Content", "Main.scene"), "scene_v1");
                File.WriteAllText(Path.Combine(cloneA, "Source", "Player.cs"), "class Player {}");
                RunGitOrThrow(cloneA, "add", "-A");
                RunGitOrThrow(cloneA, "commit", "-m", "Initial commit");
                RunGitOrThrow(cloneA, "push", "-u", "origin", "main");

                RunGitOrThrow(tempDir, "clone", "-b", "main", bareDir, cloneB);
                RunGitOrThrow(cloneB, "config", "user.name", "Bob");
                RunGitOrThrow(cloneB, "config", "user.email", "bob@example.com");

                // Alice stages C# edits, modifies Main.scene, and creates an untracked NewSub.scene
                File.WriteAllText(Path.Combine(cloneA, "Source", "Player.cs"), "class Player { int hp; }");
                RunGitOrThrow(cloneA, "add", "Source/Player.cs");
                File.WriteAllText(Path.Combine(cloneA, "Content", "Main.scene"), "scene_v2");
                File.WriteAllText(Path.Combine(cloneA, "Content", "NewSub.scene"), "subscene_v1");

                var relPaths = GitHelper.ToRepoRelativePaths(cloneA, new[]
                {
                    Path.Combine(cloneA, "Content", "Main.scene"),
                    Path.Combine(cloneA, "Content", "NewSub.scene")
                });
                Assert(relPaths.Count == 2, $"Expected 2 relative paths, got {relPaths.Count}");

                GitOperationResult pubRes = GitHelper.PublishScenePaths(
                    cloneA,
                    relPaths,
                    "Update level geometry",
                    new[] { "Bob", "Alice" },
                    push: true);
                Assert(pubRes.Success && pubRes.Pushed && !pubRes.NothingToCommit, $"Publish failed: {pubRes.Message}");
                Assert(pubRes.Branch == "main" && !string.IsNullOrEmpty(pubRes.CommitSha), "Publish branch/sha missing");

                // Repeat publish should report NothingToCommit and leave staged Source/Player.cs dirty
                GitOperationResult repeatRes = GitHelper.PublishScenePaths(cloneA, relPaths, "Noop", null, push: true);
                Assert(repeatRes.Success && repeatRes.NothingToCommit, $"Expected NothingToCommit, got {repeatRes.Message}");

                var stateA = GitHelper.InspectRepo(cloneA);
                Assert(stateA.DirtyPaths.Contains("Source/Player.cs"), "Staged Source/Player.cs should remain uncommitted after scene-only publish");
                Assert(!stateA.DirtyPaths.Contains("Content/Main.scene") && !stateA.DirtyPaths.Contains("Content/NewSub.scene"), "Scene files should be clean after publish");

                // Bob accidentally saved Main.scene locally and also edited Source/Player.cs
                File.WriteAllText(Path.Combine(cloneB, "Content", "Main.scene"), "accidental_local_save");
                File.WriteAllText(Path.Combine(cloneB, "Source", "Player.cs"), "class Player { float speed; }");

                var dirtySceneB = GitHelper.FindDirtyPaths(cloneB, new[] { "Content/Main.scene" }, includeUntracked: false);
                Assert(dirtySceneB.Count == 1 && dirtySceneB[0] == "Content/Main.scene", "Expected Main.scene to be dirty on Clone B");

                GitOperationResult pullRes = GitHelper.DiscardPathsAndPullFastForward(cloneB, dirtySceneB, allowDiscard: true);
                Assert(pullRes.Success, $"Clone B pull failed: {pullRes.Message}");
                Assert(pullRes.CommitSha == pubRes.CommitSha, $"Clone B HEAD {pullRes.CommitSha} != Alice {pubRes.CommitSha}");
                Assert(File.ReadAllText(Path.Combine(cloneB, "Content", "Main.scene")) == "scene_v2", "Clone B Main.scene should match remote after pull");
                Assert(File.ReadAllText(Path.Combine(cloneB, "Source", "Player.cs")) == "class Player { float speed; }", "Clone B dirty Source/Player.cs should be preserved");
                Assert(GitHelper.CompareCommits(cloneB, pullRes.CommitSha, pubRes.CommitSha) == GitCommitRelation.Same, "Expected Same commit relation");
            }
            finally
            {
                DeleteTempDataDir(tempDir);
            }

            return Task.CompletedTask;
        }

        private static async Task DedicatedServer_GitState_SeedPersistAndPublishBroadcastAsync()
        {
            string dataDir = CreateTempDataDir();
            var server1 = new DedicatedRoomServer(_ => { });
            var server2 = new DedicatedRoomServer(_ => { });
            var c1 = new CollaborateClient();
            var c2 = new CollaborateClient();
            var cLate = new CollaborateClient();

            try
            {
                var (started1, err1) = await server1.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started1, $"Server 1 start failed: {err1}");

                int c1Seeds = 0;
                c1.PacketReceived += (p, _) => { if (p is ServerSeedRequestPacket) Interlocked.Increment(ref c1Seeds); };
                var (ok1, ce1) = await c1.ConnectAsync(new SessionConfig { Username = "Alice", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok1, $"c1 connect failed: {ce1}");
                await WaitUntilAsync(() => Volatile.Read(ref c1Seeds) == 1, description: "c1 seed request");

                Guid sceneId = Guid.NewGuid();
                var scenes = new List<SceneEntryDto>
                {
                    new SceneEntryDto { SceneId = sceneId, Name = "Main", Path = "Content/Main.scene", SceneBytes = new byte[] { 1, 2, 3 } }
                };
                c1.UploadSceneSnapshot(scenes, resetRoom: false, gitBranch: "main", gitCommitSha: "1111111111111111", updateGitBase: true);
                await WaitUntilAsync(() => c1.ServerGitCommitSha == "1111111111111111", description: "c1 receives initial GitState broadcast");

                // Connect c2 and verify HandshakeResponse populated ServerGitBranch/Sha
                var (ok2, ce2) = await c2.ConnectAsync(new SessionConfig { Username = "Bob", Host = "127.0.0.1", Port = server1.BoundPort });
                Assert(ok2, $"c2 connect failed: {ce2}");
                Assert(c2.ServerGitBranch == "main" && c2.ServerGitCommitSha == "1111111111111111", $"c2 handshake Git state mismatch: {c2.ServerGitBranch}@{c2.ServerGitCommitSha}");

                // Periodic compaction with updateGitBase:false must NOT overwrite existing Git base
                c1.UploadSceneSnapshot(scenes, resetRoom: false, gitBranch: "other", gitCommitSha: "9999999999999999", updateGitBase: false);
                await Task.Delay(100);

                // Publish updates GitStatePacket -> broadcasts to both c1 and c2 and persists
                c1.SendPacket(new GitStatePacket
                {
                    Branch = "feature/level",
                    CommitSha = "2222222222222222",
                    PublishedBy = "Alice",
                    CommitMessage = "Published new level",
                    TimestampUtcTicks = DateTime.UtcNow.Ticks
                });

                await WaitUntilAsync(() => c2.ServerGitBranch == "feature/level" && c2.ServerGitCommitSha == "2222222222222222",
                    description: "c2 receives published GitStatePacket");

                c1.Stop();
                c2.Stop();
                server1.Stop();

                // Restart server2 on the same dataDir and verify meta.json preserved the published Git base
                var (started2, err2) = await server2.StartAsync(new ServerConfig
                {
                    BindAddress = "127.0.0.1",
                    Port = 0,
                    DataDir = dataDir,
                    CheckpointDeltaThreshold = 0,
                    CheckpointIntervalSeconds = 0
                }, IPAddress.Loopback);
                Assert(started2, $"Server 2 start failed: {err2}");

                var (okLate, ceLate) = await cLate.ConnectAsync(new SessionConfig { Username = "Charlie", Host = "127.0.0.1", Port = server2.BoundPort });
                Assert(okLate, $"cLate connect failed: {ceLate}");
                Assert(cLate.ServerGitBranch == "feature/level" && cLate.ServerGitCommitSha == "2222222222222222",
                    $"Post-restart Git state mismatch: {cLate.ServerGitBranch}@{cLate.ServerGitCommitSha}");
            }
            finally
            {
                c1.Stop();
                c2.Stop();
                cLate.Stop();
                server1.Stop();
                server2.Stop();
                DeleteTempDataDir(dataDir);
            }
        }

        private sealed class ChaosActor
        {
            public Guid Id { get; set; }
            public string Name { get; set; }
            public int OrderInParent { get; set; }
            public bool IsActive { get; set; }
            public NetTransform Transform { get; set; }
            public string ActorJson { get; set; }
        }

        private sealed class ChaosSceneModel
        {
            private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { IncludeFields = true };
            private readonly object _lock = new object();
            private readonly Dictionary<Guid, ChaosActor> _actors = new Dictionary<Guid, ChaosActor>();
            private readonly Dictionary<Guid, List<string>> _trace = new Dictionary<Guid, List<string>>();
            private readonly Dictionary<string, string> _scripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            private void AddTrace(Guid id, string msg)
            {
                if (!_trace.TryGetValue(id, out var list))
                {
                    list = new List<string>();
                    _trace[id] = list;
                }
                list.Add(msg);
            }
            private long _maxSequence;
            private bool _hasSnapshot;

            public long MaxSequence { get { lock (_lock) return _maxSequence; } }
            public bool HasSnapshot { get { lock (_lock) return _hasSnapshot; } }
            public int ScriptCount { get { lock (_lock) return _scripts.Count; } }
            public int ActorCount { get { lock (_lock) return _actors.Count; } }

            public static byte[] SerializeActors(List<ChaosActor> actors)
            {
                return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(actors, JsonOpts));
            }

            public void SeedInitial(List<ChaosActor> actors)
            {
                lock (_lock)
                {
                    _actors.Clear();
                    foreach (var a in actors)
                        _actors[a.Id] = new ChaosActor
                        {
                            Id = a.Id,
                            Name = a.Name,
                            OrderInParent = a.OrderInParent,
                            IsActive = a.IsActive,
                            Transform = a.Transform,
                            ActorJson = a.ActorJson
                        };
                    _hasSnapshot = true;
                }
            }

            public byte[] SerializeSnapshotAtOrCurrent()
            {
                lock (_lock)
                    return SerializeActors(_actors.Values.OrderBy(a => a.Id).ToList());
            }

            public void ApplyPacket(Packet p)
            {
                lock (_lock)
                {
                    if (p.Sequence > _maxSequence)
                        _maxSequence = p.Sequence;

                    switch (p)
                    {
                        case SceneSnapshotPacket snap:
                        {
                            _actors.Clear();
                            if (snap.Scenes != null && snap.Scenes.Count > 0 && snap.Scenes[0].SceneBytes != null)
                            {
                                var list = JsonSerializer.Deserialize<List<ChaosActor>>(Encoding.UTF8.GetString(snap.Scenes[0].SceneBytes), JsonOpts);
                                if (list != null)
                                {
                                    foreach (var a in list)
                                    {
                                        _actors[a.Id] = a;
                                        AddTrace(a.Id, $"snap(seq={snap.Sequence},x={a.Transform.Translation.X:F2},tag={a.ActorJson})");
                                    }
                                }
                            }
                            _hasSnapshot = true;
                            break;
                        }
                        case ActorSpawnedPacket spawned:
                        {
                            _actors[spawned.RootActorId] = new ChaosActor
                            {
                                Id = spawned.RootActorId,
                                Name = spawned.ActorBytes != null ? Encoding.UTF8.GetString(spawned.ActorBytes) : "Spawned",
                                OrderInParent = spawned.OrderInParent,
                                IsActive = true,
                                Transform = new NetTransform(new NetVec3(0, 0, 0), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)),
                                ActorJson = "{}"
                            };
                            break;
                        }
                        case ActorDeletedPacket deleted:
                        {
                            if (deleted.ActorIds != null)
                            {
                                foreach (var id in deleted.ActorIds)
                                    _actors.Remove(id);
                            }
                            break;
                        }
                        case ActorNameChangedPacket renamed:
                        {
                            if (_actors.TryGetValue(renamed.ActorId, out var a))
                                a.Name = renamed.Name;
                            break;
                        }
                        case ActorTransformPacket xform:
                        {
                            if (xform.ActorIds != null && xform.LocalTransforms != null)
                            {
                                int count = Math.Min(xform.ActorIds.Length, xform.LocalTransforms.Length);
                                for (int i = 0; i < count; i++)
                                {
                                    if (_actors.TryGetValue(xform.ActorIds[i], out var a))
                                    {
                                        a.Transform = xform.LocalTransforms[i];
                                        AddTrace(a.Id, $"xform(seq={xform.Sequence},x={a.Transform.Translation.X:F2})");
                                    }
                                }
                            }
                            break;
                        }
                        case ActorPropertiesPacket props:
                        {
                            if (_actors.TryGetValue(props.ActorId, out var a))
                            {
                                a.Name = props.Name;
                                a.IsActive = props.IsActive;
                                a.Transform = props.LocalTransform;
                                a.ActorJson = props.ActorJson;
                                AddTrace(a.Id, $"props(seq={props.Sequence},x={a.Transform.Translation.X:F2},tag={a.ActorJson})");
                            }
                            break;
                        }
                        case ScriptManifestPacket sm:
                        {
                            _scripts.Clear();
                            if (sm.Files != null)
                            {
                                foreach (var f in sm.Files)
                                    _scripts[f.RelativePath] = $"{f.Revision}:{f.Sha256}";
                            }
                            break;
                        }
                        case ScriptCommittedPacket sc:
                        {
                            if (sc.IsDeleted)
                                _scripts.Remove(sc.RelativePath);
                            else
                                _scripts[sc.RelativePath] = $"{sc.NewRevision}:{sc.NewSha256}";
                            break;
                        }
                    }
                }
            }

            public string ComputeStateHash()
            {
                lock (_lock)
                {
                    var sb = new StringBuilder();
                    foreach (var a in _actors.Values.OrderBy(x => x.Id))
                    {
                        sb.Append(a.Id).Append('|')
                          .Append(a.Name).Append('|')
                          .Append(a.OrderInParent).Append('|')
                          .Append(a.IsActive).Append('|')
                          .Append(a.Transform.Translation.X.ToString("R")).Append(',')
                          .Append(a.Transform.Translation.Y.ToString("R")).Append(',')
                          .Append(a.Transform.Translation.Z.ToString("R")).Append('|')
                          .Append(a.ActorJson).Append('\n');
                    }
                    foreach (var s in _scripts.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                        sb.Append(s.Key).Append('=').Append(s.Value).Append('\n');

                    byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
                    return Convert.ToHexString(hash);
                }
            }

            public static string DescribeDiff(ChaosSceneModel a, ChaosSceneModel b)
            {
                lock (a._lock)
                lock (b._lock)
                {
                    foreach (var kv in a._actors)
                    {
                        if (!b._actors.TryGetValue(kv.Key, out var other))
                            return $"missing_in_b:{kv.Key}";
                        string sa = JsonSerializer.Serialize(kv.Value, JsonOpts);
                        string sb = JsonSerializer.Serialize(other, JsonOpts);
                        if (sa != sb)
                        {
                            string ta = a._trace.TryGetValue(kv.Key, out var la) ? string.Join(";", la) : "";
                            string tb = b._trace.TryGetValue(kv.Key, out var lb) ? string.Join(";", lb) : "";
                            return $"actor_diff:{kv.Key} A={sa} B={sb} | traceA=[{ta}] | traceB=[{tb}]";
                        }
                    }
                    foreach (var kv in b._actors)
                    {
                        if (!a._actors.ContainsKey(kv.Key))
                            return $"extra_in_b:{kv.Key}";
                    }
                    return "scripts_diff";
                }
            }
        }

        private sealed class TrickleStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _maxReadBytes;
            private int _pos;

            public TrickleStream(byte[] data, int maxReadBytes)
            {
                _data = data;
                _maxReadBytes = maxReadBytes;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int remaining = _data.Length - _pos;
                if (remaining <= 0) return 0;
                int toRead = Math.Min(Math.Min(count, _maxReadBytes), remaining);
                Buffer.BlockCopy(_data, _pos, buffer, offset, toRead);
                _pos += toRead;
                return toRead;
            }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int remaining = _data.Length - _pos;
                if (remaining <= 0) return ValueTask.FromResult(0);
                int toRead = Math.Min(Math.Min(buffer.Length, _maxReadBytes), remaining);
                _data.AsSpan(_pos, toRead).CopyTo(buffer.Span);
                _pos += toRead;
                return ValueTask.FromResult(toRead);
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
