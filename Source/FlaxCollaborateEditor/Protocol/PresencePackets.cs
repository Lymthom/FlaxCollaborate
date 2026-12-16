using System;
using System.IO;

namespace FlaxCollaborate.Protocol
{
    public sealed class CameraPosePacket : Packet
    {
        public override PacketId Id => PacketId.CameraPose;

        public int UserId { get; set; }
        public NetVec3 Position { get; set; }
        public NetQuat Orientation { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.Write(Position);
            bw.Write(Orientation);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            Position = br.ReadNetVec3();
            Orientation = br.ReadNetQuat();
        }
    }

    public sealed class SelectionChangedPacket : Packet
    {
        public override PacketId Id => PacketId.SelectionChanged;

        public int UserId { get; set; }
        public Guid[] SelectedActorIds { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.WriteGuidArray(SelectedActorIds);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            SelectedActorIds = br.ReadGuidArray();
        }
    }

    public sealed class EditLockRequestPacket : Packet
    {
        public override PacketId Id => PacketId.EditLockRequest;

        public Guid[] ActorIds { get; set; }
        public bool Acquire { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteGuidArray(ActorIds);
            bw.Write(Acquire);
        }

        public override void Read(BinaryReader br)
        {
            ActorIds = br.ReadGuidArray();
            Acquire = br.ReadBoolean();
        }
    }

    public sealed class EditLockStatePacket : Packet
    {
        public override PacketId Id => PacketId.EditLockState;

        public int OwnerUserId { get; set; }
        public Guid[] ActorIds { get; set; }
        public bool Locked { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(OwnerUserId);
            bw.WriteGuidArray(ActorIds);
            bw.Write(Locked);
        }

        public override void Read(BinaryReader br)
        {
            OwnerUserId = br.ReadInt32();
            ActorIds = br.ReadGuidArray();
            Locked = br.ReadBoolean();
        }
    }

    public sealed class EditLockDeniedPacket : Packet
    {
        public override PacketId Id => PacketId.EditLockDenied;

        public Guid[] ActorIds { get; set; }
        public int HolderUserId { get; set; }
        public string HolderName { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteGuidArray(ActorIds);
            bw.Write(HolderUserId);
            bw.WriteNullableString(HolderName);
        }

        public override void Read(BinaryReader br)
        {
            ActorIds = br.ReadGuidArray();
            HolderUserId = br.ReadInt32();
            HolderName = br.ReadNullableString();
        }
    }
}
