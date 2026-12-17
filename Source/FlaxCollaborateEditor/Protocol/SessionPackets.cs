using System;
using System.Collections.Generic;
using System.IO;

namespace FlaxCollaborate.Protocol
{
    public sealed class HandshakeRequestPacket : Packet
    {
        public override PacketId Id => PacketId.HandshakeRequest;

        public int ProtocolVersion { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public NetColor Color { get; set; }
        public NetVec3 Position { get; set; }
        public NetQuat Orientation { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ProtocolVersion);
            bw.WriteNullableString(Username);
            bw.WriteNullableString(Password);
            bw.Write(Color);
            bw.Write(Position);
            bw.Write(Orientation);
        }

        public override void Read(BinaryReader br)
        {
            ProtocolVersion = br.ReadInt32();
            Username = br.ReadNullableString();
            Password = br.ReadNullableString();
            Color = br.ReadNetColor();
            Position = br.ReadNetVec3();
            Orientation = br.ReadNetQuat();
        }
    }

    public sealed class HandshakeResponsePacket : Packet
    {
        public override PacketId Id => PacketId.HandshakeResponse;

        public bool Accepted { get; set; }
        public string RejectReason { get; set; }
        public int AssignedUserId { get; set; }
        public string HostName { get; set; }
        public int ProtocolVersion { get; set; }
        public bool IsDedicatedServer { get; set; }
        public bool ServerHasState { get; set; }
        public string GitBranch { get; set; }
        public string GitCommitSha { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(Accepted);
            bw.WriteNullableString(RejectReason);
            bw.Write(AssignedUserId);
            bw.WriteNullableString(HostName);
            bw.Write(ProtocolVersion);
            bw.Write(IsDedicatedServer);
            bw.Write(ServerHasState);
            bw.WriteNullableString(GitBranch);
            bw.WriteNullableString(GitCommitSha);
        }

        public override void Read(BinaryReader br)
        {
            Accepted = br.ReadBoolean();
            RejectReason = br.ReadNullableString();
            AssignedUserId = br.ReadInt32();
            HostName = br.ReadNullableString();
            ProtocolVersion = br.ReadInt32();
            IsDedicatedServer = br.ReadBoolean();
            ServerHasState = br.ReadBoolean();
            GitBranch = br.ReadNullableString();
            GitCommitSha = br.ReadNullableString();
        }
    }

    public sealed class HeartbeatPingPacket : Packet
    {
        public override PacketId Id => PacketId.HeartbeatPing;

        public long TimestampUtcTicks { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(TimestampUtcTicks);
        }

        public override void Read(BinaryReader br)
        {
            TimestampUtcTicks = br.ReadInt64();
        }
    }

    public sealed class HeartbeatPongPacket : Packet
    {
        public override PacketId Id => PacketId.HeartbeatPong;

        public long TimestampUtcTicks { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(TimestampUtcTicks);
        }

        public override void Read(BinaryReader br)
        {
            TimestampUtcTicks = br.ReadInt64();
        }
    }

    public sealed class UserInfoDto
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public NetColor Color { get; set; }
        public bool IsHost { get; set; }
        public UserActivityStatus Status { get; set; }
        public NetVec3 Position { get; set; }
        public NetQuat Orientation { get; set; }
        public Guid[] Selection { get; set; }
        public string[] EditingScripts { get; set; }

        public void Write(BinaryWriter bw)
        {
            bw.Write(Id);
            bw.WriteNullableString(Name);
            bw.Write(Color);
            bw.Write(IsHost);
            bw.Write((byte)Status);
            bw.Write(Position);
            bw.Write(Orientation);
            bw.WriteGuidArray(Selection);
            bw.WriteStringArray(EditingScripts);
        }

        public void Read(BinaryReader br)
        {
            Id = br.ReadInt32();
            Name = br.ReadNullableString();
            Color = br.ReadNetColor();
            IsHost = br.ReadBoolean();
            Status = (UserActivityStatus)br.ReadByte();
            Position = br.ReadNetVec3();
            Orientation = br.ReadNetQuat();
            Selection = br.ReadGuidArray();
            EditingScripts = br.ReadStringArray();
        }
    }

    public sealed class UserJoinedPacket : Packet
    {
        public override PacketId Id => PacketId.UserJoined;

        public UserInfoDto User { get; set; } = new UserInfoDto();

        public override void Write(BinaryWriter bw)
        {
            bool hasUser = User != null;
            bw.Write(hasUser);
            if (hasUser)
            {
                User.Write(bw);
            }
        }

        public override void Read(BinaryReader br)
        {
            bool hasUser = br.ReadBoolean();
            if (hasUser)
            {
                User = new UserInfoDto();
                User.Read(br);
            }
            else
            {
                User = null;
            }
        }
    }

    public sealed class UserLeftPacket : Packet
    {
        public override PacketId Id => PacketId.UserLeft;

        public int UserId { get; set; }
        public string Reason { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.WriteNullableString(Reason);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            Reason = br.ReadNullableString();
        }
    }

    public sealed class UsersListPacket : Packet
    {
        public override PacketId Id => PacketId.UsersList;

        public List<UserInfoDto> Users { get; set; } = new List<UserInfoDto>();

        public override void Write(BinaryWriter bw)
        {
            if (Users == null)
            {
                bw.Write(0);
                return;
            }

            bw.Write(Users.Count);
            for (int i = 0; i < Users.Count; i++)
            {
                Users[i].Write(bw);
            }
        }

        public override void Read(BinaryReader br)
        {
            int count = br.ReadInt32();
            Users = new List<UserInfoDto>(count);
            for (int i = 0; i < count; i++)
            {
                var dto = new UserInfoDto();
                dto.Read(br);
                Users.Add(dto);
            }
        }
    }

    public sealed class UserStatusChangedPacket : Packet
    {
        public override PacketId Id => PacketId.UserStatusChanged;

        public int UserId { get; set; }
        public UserActivityStatus Status { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.Write((byte)Status);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            Status = (UserActivityStatus)br.ReadByte();
        }
    }

    public sealed class KickNoticePacket : Packet
    {
        public override PacketId Id => PacketId.KickNotice;

        public string Reason { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(Reason);
        }

        public override void Read(BinaryReader br)
        {
            Reason = br.ReadNullableString();
        }
    }

    public sealed class ChatMessagePacket : Packet
    {
        public override PacketId Id => PacketId.ChatMessage;

        public int UserId { get; set; }
        public string Username { get; set; }
        public NetColor Color { get; set; }
        public string Message { get; set; }
        public long TimestampUtcTicks { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.WriteNullableString(Username);
            bw.Write(Color);
            bw.WriteNullableString(Message);
            bw.Write(TimestampUtcTicks);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            Username = br.ReadNullableString();
            Color = br.ReadNetColor();
            Message = br.ReadNullableString();
            TimestampUtcTicks = br.ReadInt64();
        }
    }

    public sealed class ActivityLogPacket : Packet
    {
        public override PacketId Id => PacketId.ActivityLog;

        public int UserId { get; set; }
        public string Username { get; set; }
        public string Summary { get; set; }
        public long TimestampUtcTicks { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.WriteNullableString(Username);
            bw.WriteNullableString(Summary);
            bw.Write(TimestampUtcTicks);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            Username = br.ReadNullableString();
            Summary = br.ReadNullableString();
            TimestampUtcTicks = br.ReadInt64();
        }
    }

    public sealed class SaveRequestPacket : Packet
    {
        public override PacketId Id => PacketId.SaveRequest;

        public string RequestedBy { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(RequestedBy);
        }

        public override void Read(BinaryReader br)
        {
            RequestedBy = br.ReadNullableString();
        }
    }

    public sealed class SaveStatusPacket : Packet
    {
        public override PacketId Id => PacketId.SaveStatus;

        public bool Success { get; set; }
        public string Message { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(Success);
            bw.WriteNullableString(Message);
        }

        public override void Read(BinaryReader br)
        {
            Success = br.ReadBoolean();
            Message = br.ReadNullableString();
        }
    }

    public sealed class GitStatePacket : Packet
    {
        public override PacketId Id => PacketId.GitState;

        public string Branch { get; set; }
        public string CommitSha { get; set; }
        public string PublishedBy { get; set; }
        public string CommitMessage { get; set; }
        public long TimestampUtcTicks { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(Branch);
            bw.WriteNullableString(CommitSha);
            bw.WriteNullableString(PublishedBy);
            bw.WriteNullableString(CommitMessage);
            bw.Write(TimestampUtcTicks);
        }

        public override void Read(BinaryReader br)
        {
            Branch = br.ReadNullableString();
            CommitSha = br.ReadNullableString();
            PublishedBy = br.ReadNullableString();
            CommitMessage = br.ReadNullableString();
            TimestampUtcTicks = br.ReadInt64();
        }
    }
}
