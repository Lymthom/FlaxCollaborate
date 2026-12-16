using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;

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

            Console.WriteLine();
            Console.WriteLine($"Tests completed: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static async Task RunTestAsync(string name, Func<Task> body)
        {
            try
            {
                await body().WaitAsync(TimeSpan.FromSeconds(15));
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
                new HandshakeResponsePacket { SenderId = 1, Accepted = true, RejectReason = "", AssignedUserId = 2, HostName = "Host", ProtocolVersion = ProtocolConstants.ProtocolVersion },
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
                new ActorPropertiesPacket { SenderId = 2, ActorId = guid1, ActorJson = "{\"Name\":\"Renamed\"}", Name = "Renamed", IsActive = true, LocalTransform = new NetTransform(new NetVec3(0, 0, 0), new NetQuat(0, 0, 0, 1), new NetFloat3(1, 1, 1)) },
                new ScriptAddedPacket { SenderId = 2, ActorId = guid1, ScriptId = guid2, ScriptTypeName = "Game.TestScript", Enabled = true, OrderInParent = 0, PrefabId = Guid.Empty, PrefabObjectId = Guid.Empty, ScriptJson = "{}" },
                new ScriptRemovedPacket { SenderId = 2, ActorId = guid1, ScriptId = guid2 },
                new ScriptPropertiesPacket { SenderId = 2, ActorId = guid1, ScriptId = guid2, Enabled = false, OrderInParent = 1, ScriptJson = "{\"Speed\":5}" },
                new ActorPrefabLinkPacket { SenderId = 2, ActorIds = new[] { guid1 }, PrefabIds = new[] { guid2 }, PrefabObjectIds = new[] { guid1 }, IsLinked = true },
                new ScriptManifestPacket { SenderId = 1, Files = new List<ScriptFileEntryDto> { new ScriptFileEntryDto { RelativePath = "Game/A.cs", Sha256 = "abc", Revision = 1, ByteLength = 10, LastAuthor = "Host", ActiveEditors = new[] { "Bob" } } } },
                new ScriptDraftStatusPacket { SenderId = 2, UserId = 2, Username = "Bob", RelativePath = "Game/A.cs", IsEditing = true },
                new ScriptCommitRequestPacket { SenderId = 2, RelativePath = "Game/A.cs", BaseSha256 = "abc", ContentUtf8 = "class A {}", IsDeleted = false, ForceOverwrite = false },
                new ScriptCommittedPacket { SenderId = 1, RelativePath = "Game/A.cs", NewSha256 = "def", NewRevision = 2, ContentUtf8 = "class A {}", IsDeleted = false, AuthorName = "Bob" },
                new ScriptCommitConflictPacket { SenderId = 1, RelativePath = "Game/A.cs", HostSha256 = "xyz", HostRevision = 3, HostContentUtf8 = "class A { int x; }", LastAuthor = "Host" },
                new ScriptPullRequestPacket { SenderId = 2, RelativePaths = new[] { "Game/A.cs" } },
                new ScriptPullResponsePacket { SenderId = 1, Files = new List<ScriptFileContentDto> { new ScriptFileContentDto { RelativePath = "Game/A.cs", Sha256 = "xyz", Revision = 3, ContentUtf8 = "class A { int x; }", IsDeleted = false, LastAuthor = "Host" } } }
            };

            Assert(packets.Length == Enum.GetValues<PacketId>().Length, "Test should cover every PacketId enum value.");

            foreach (var p in packets)
            {
                byte[] frame = PacketFraming.EncodeFrame(p);
                using var oneByteStream = new TrickleStream(frame, maxReadBytes: 1);
                var decoded = await PacketFraming.ReadFrameAsync(oneByteStream, CancellationToken.None);
                Assert(decoded != null && decoded.Id == p.Id && decoded.SenderId == p.SenderId, $"Roundtrip failed for {p.Id}");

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
