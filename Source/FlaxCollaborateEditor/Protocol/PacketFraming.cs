using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlaxCollaborate.Protocol
{
    public abstract class Packet
    {
        public abstract PacketId Id { get; }
        public int SenderId { get; set; }
        public long Sequence { get; set; }

        public abstract void Write(BinaryWriter bw);
        public abstract void Read(BinaryReader br);
    }

    public static class PacketRegistry
    {
        private static readonly Dictionary<PacketId, Func<Packet>> Factories = new Dictionary<PacketId, Func<Packet>>
        {
            // Session/Control
            { PacketId.HandshakeRequest, () => new HandshakeRequestPacket() },
            { PacketId.HandshakeResponse, () => new HandshakeResponsePacket() },
            { PacketId.HeartbeatPing, () => new HeartbeatPingPacket() },
            { PacketId.HeartbeatPong, () => new HeartbeatPongPacket() },
            { PacketId.UserJoined, () => new UserJoinedPacket() },
            { PacketId.UserLeft, () => new UserLeftPacket() },
            { PacketId.UsersList, () => new UsersListPacket() },
            { PacketId.UserStatusChanged, () => new UserStatusChangedPacket() },
            { PacketId.KickNotice, () => new KickNoticePacket() },
            { PacketId.ChatMessage, () => new ChatMessagePacket() },
            { PacketId.ActivityLog, () => new ActivityLogPacket() },
            { PacketId.SaveRequest, () => new SaveRequestPacket() },
            { PacketId.SaveStatus, () => new SaveStatusPacket() },
            { PacketId.GitState, () => new GitStatePacket() },

            // Presence/Locks
            { PacketId.CameraPose, () => new CameraPosePacket() },
            { PacketId.SelectionChanged, () => new SelectionChangedPacket() },
            { PacketId.EditLockRequest, () => new EditLockRequestPacket() },
            { PacketId.EditLockState, () => new EditLockStatePacket() },
            { PacketId.EditLockDenied, () => new EditLockDeniedPacket() },

            // Scene Sync
            { PacketId.SceneSnapshot, () => new SceneSnapshotPacket() },
            { PacketId.ResyncRequest, () => new ResyncRequestPacket() },
            { PacketId.ActorSpawned, () => new ActorSpawnedPacket() },
            { PacketId.ActorDeleted, () => new ActorDeletedPacket() },
            { PacketId.ActorTransform, () => new ActorTransformPacket() },
            { PacketId.ActorParentChanged, () => new ActorParentChangedPacket() },
            { PacketId.ActorOrderChanged, () => new ActorOrderChangedPacket() },
            { PacketId.ActorNameChanged, () => new ActorNameChangedPacket() },
            { PacketId.ActorActiveChanged, () => new ActorActiveChangedPacket() },
            { PacketId.ActorProperties, () => new ActorPropertiesPacket() },
            { PacketId.ScriptAdded, () => new ScriptAddedPacket() },
            { PacketId.ScriptRemoved, () => new ScriptRemovedPacket() },
            { PacketId.ScriptProperties, () => new ScriptPropertiesPacket() },
            { PacketId.ActorPrefabLink, () => new ActorPrefabLinkPacket() },
            { PacketId.ServerSeedRequest, () => new ServerSeedRequestPacket() },
            { PacketId.SceneSnapshotUpload, () => new SceneSnapshotUploadPacket() },
            { PacketId.SceneChecksum, () => new SceneChecksumPacket() },
            { PacketId.SyncHealth, () => new SyncHealthPacket() },
            { PacketId.SceneLifecycle, () => new SceneLifecyclePacket() },
            { PacketId.TerrainPatch, () => new TerrainPatchPacket() },

            // Script Drafts
            { PacketId.ScriptManifest, () => new ScriptManifestPacket() },
            { PacketId.ScriptDraftStatus, () => new ScriptDraftStatusPacket() },
            { PacketId.ScriptCommitRequest, () => new ScriptCommitRequestPacket() },
            { PacketId.ScriptCommitted, () => new ScriptCommittedPacket() },
            { PacketId.ScriptCommitConflict, () => new ScriptCommitConflictPacket() },
            { PacketId.ScriptPullRequest, () => new ScriptPullRequestPacket() },
            { PacketId.ScriptPullResponse, () => new ScriptPullResponsePacket() },
            { PacketId.ScriptManifestUpload, () => new ScriptManifestUploadPacket() }
        };

        public static Packet Create(PacketId id)
        {
            if (Factories.TryGetValue(id, out Func<Packet> factory))
            {
                return factory();
            }

            throw new InvalidDataException($"Unknown packet ID: {(ushort)id} ({id}).");
        }
    }

    public static class PacketFraming
    {
        public static byte[] EncodeFrame(Packet packet)
        {
            if (packet == null)
                throw new ArgumentNullException(nameof(packet));

            byte[] bodyBytes;
            using (var bodyStream = new MemoryStream())
            using (var bw = new BinaryWriter(bodyStream, Encoding.UTF8, leaveOpen: true))
            {
                packet.Write(bw);
                bw.Flush();
                bodyBytes = bodyStream.ToArray();
            }

            int payloadLength = 2 + 4 + 8 + bodyBytes.Length;
            if (payloadLength > ProtocolConstants.MaxPacketBytes)
                throw new InvalidDataException($"Encoded packet length {payloadLength} exceeds MaxPacketBytes ({ProtocolConstants.MaxPacketBytes}).");

            byte[] frame = new byte[4 + payloadLength];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payloadLength);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), (ushort)packet.Id);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6, 4), packet.SenderId);
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(10, 8), packet.Sequence);
            Buffer.BlockCopy(bodyBytes, 0, frame, 18, bodyBytes.Length);
            return frame;
        }

        public static long ReadFrameSequence(byte[] frame)
        {
            if (frame == null || frame.Length < 18)
                return 0;

            return BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(10, 8));
        }

        public static async Task WriteFrameAsync(Stream stream, byte[] frame, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));

            await stream.WriteAsync(frame, 0, frame.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<Packet> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            byte[] lengthBuffer = new byte[4];
            bool hasHeader = await ReadHeaderOrEofAsync(stream, lengthBuffer, ct).ConfigureAwait(false);
            if (!hasHeader)
                return null;

            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
            if (payloadLength < 14 || payloadLength > ProtocolConstants.MaxPacketBytes)
                throw new InvalidDataException($"Invalid packet payload length: {payloadLength}.");

            byte[] payload = new byte[payloadLength];
            await ReadExactAsync(stream, payload, payloadLength, ct).ConfigureAwait(false);

            ushort rawId = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(0, 2));
            int senderId = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(2, 4));
            long sequence = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(6, 8));

            Packet packet = PacketRegistry.Create((PacketId)rawId);
            packet.SenderId = senderId;
            packet.Sequence = sequence;

            using (var ms = new MemoryStream(payload, 14, payloadLength - 14, writable: false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false))
            {
                packet.Read(br);
            }

            return packet;
        }

        private static async Task<bool> ReadHeaderOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    if (offset == 0)
                        return false;
                    throw new EndOfStreamException("Unexpected end of stream while reading packet length header.");
                }
                offset += read;
            }
            return true;
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Unexpected end of stream while reading packet payload.");
                offset += read;
            }
        }
    }

    public static class BinaryIOExtensions
    {
        public static void Write(this BinaryWriter bw, Guid value)
        {
            bw.Write(value.ToByteArray());
        }

        public static Guid ReadGuid(this BinaryReader br)
        {
            byte[] bytes = br.ReadBytes(16);
            if (bytes.Length != 16)
                throw new EndOfStreamException("Unexpected end of stream while reading Guid.");
            return new Guid(bytes);
        }

        public static void Write(this BinaryWriter bw, NetVec3 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
        }

        public static NetVec3 ReadNetVec3(this BinaryReader br)
        {
            return new NetVec3(br.ReadDouble(), br.ReadDouble(), br.ReadDouble());
        }

        public static void Write(this BinaryWriter bw, NetFloat3 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
        }

        public static NetFloat3 ReadNetFloat3(this BinaryReader br)
        {
            return new NetFloat3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        }

        public static void Write(this BinaryWriter bw, NetQuat q)
        {
            bw.Write(q.X);
            bw.Write(q.Y);
            bw.Write(q.Z);
            bw.Write(q.W);
        }

        public static NetQuat ReadNetQuat(this BinaryReader br)
        {
            return new NetQuat(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        }

        public static void Write(this BinaryWriter bw, NetTransform t)
        {
            bw.Write(t.Translation);
            bw.Write(t.Orientation);
            bw.Write(t.Scale);
        }

        public static NetTransform ReadNetTransform(this BinaryReader br)
        {
            return new NetTransform(br.ReadNetVec3(), br.ReadNetQuat(), br.ReadNetFloat3());
        }

        public static void Write(this BinaryWriter bw, NetColor c)
        {
            bw.Write(c.R);
            bw.Write(c.G);
            bw.Write(c.B);
            bw.Write(c.A);
        }

        public static NetColor ReadNetColor(this BinaryReader br)
        {
            return new NetColor(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        }

        public static void WriteNullableString(this BinaryWriter bw, string s)
        {
            if (s == null)
            {
                bw.Write(false);
            }
            else
            {
                bw.Write(true);
                bw.Write(s);
            }
        }

        public static string ReadNullableString(this BinaryReader br)
        {
            bool hasValue = br.ReadBoolean();
            return hasValue ? br.ReadString() : null;
        }

        public static void WriteGuidArray(this BinaryWriter bw, Guid[] arr)
        {
            if (arr == null)
            {
                bw.Write(-1);
                return;
            }

            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                bw.Write(arr[i]);
            }
        }

        public static Guid[] ReadGuidArray(this BinaryReader br)
        {
            int count = br.ReadInt32();
            if (count < 0)
                return null;

            Guid[] arr = new Guid[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = br.ReadGuid();
            }
            return arr;
        }

        public static void WriteStringArray(this BinaryWriter bw, string[] arr)
        {
            if (arr == null)
            {
                bw.Write(-1);
                return;
            }

            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                bw.WriteNullableString(arr[i]);
            }
        }

        public static string[] ReadStringArray(this BinaryReader br)
        {
            int count = br.ReadInt32();
            if (count < 0)
                return null;

            string[] arr = new string[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = br.ReadNullableString();
            }
            return arr;
        }

        public static void WriteNullableBytes(this BinaryWriter bw, byte[] data)
        {
            if (data == null)
            {
                bw.Write(-1);
                return;
            }

            bw.Write(data.Length);
            if (data.Length > 0)
            {
                bw.Write(data);
            }
        }

        public static byte[] ReadNullableBytes(this BinaryReader br)
        {
            int length = br.ReadInt32();
            if (length < 0)
                return null;
            if (length == 0)
                return Array.Empty<byte>();

            byte[] data = br.ReadBytes(length);
            if (data.Length != length)
                throw new EndOfStreamException($"Unexpected end of stream while reading {length} bytes.");
            return data;
        }
    }
}
