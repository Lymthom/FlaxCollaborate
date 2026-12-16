using System;
using System.Collections.Generic;
using System.IO;

namespace FlaxCollaborate.Protocol
{
    public sealed class ScriptFileEntryDto
    {
        public string RelativePath { get; set; }
        public string Sha256 { get; set; }
        public int Revision { get; set; }
        public int ByteLength { get; set; }
        public string LastAuthor { get; set; }
        public string[] ActiveEditors { get; set; }

        public void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(RelativePath);
            bw.WriteNullableString(Sha256);
            bw.Write(Revision);
            bw.Write(ByteLength);
            bw.WriteNullableString(LastAuthor);
            bw.WriteStringArray(ActiveEditors);
        }

        public void Read(BinaryReader br)
        {
            RelativePath = br.ReadNullableString();
            Sha256 = br.ReadNullableString();
            Revision = br.ReadInt32();
            ByteLength = br.ReadInt32();
            LastAuthor = br.ReadNullableString();
            ActiveEditors = br.ReadStringArray();
        }
    }

    public sealed class ScriptManifestPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptManifest;

        public List<ScriptFileEntryDto> Files { get; set; } = new List<ScriptFileEntryDto>();

        public override void Write(BinaryWriter bw)
        {
            if (Files == null)
            {
                bw.Write(0);
                return;
            }

            bw.Write(Files.Count);
            for (int i = 0; i < Files.Count; i++)
            {
                Files[i].Write(bw);
            }
        }

        public override void Read(BinaryReader br)
        {
            int count = br.ReadInt32();
            Files = new List<ScriptFileEntryDto>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new ScriptFileEntryDto();
                entry.Read(br);
                Files.Add(entry);
            }
        }
    }

    public sealed class ScriptManifestUploadPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptManifestUpload;

        public List<ScriptFileContentDto> Files { get; set; } = new List<ScriptFileContentDto>();
        public bool ResetScripts { get; set; }

        public override void Write(BinaryWriter bw)
        {
            if (Files == null)
            {
                bw.Write(0);
            }
            else
            {
                bw.Write(Files.Count);
                for (int i = 0; i < Files.Count; i++)
                {
                    Files[i].Write(bw);
                }
            }
            bw.Write(ResetScripts);
        }

        public override void Read(BinaryReader br)
        {
            int count = br.ReadInt32();
            Files = new List<ScriptFileContentDto>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new ScriptFileContentDto();
                entry.Read(br);
                Files.Add(entry);
            }
            ResetScripts = br.ReadBoolean();
        }
    }

    public sealed class ScriptDraftStatusPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptDraftStatus;

        public int UserId { get; set; }
        public string Username { get; set; }
        public string RelativePath { get; set; }
        public bool IsEditing { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(UserId);
            bw.WriteNullableString(Username);
            bw.WriteNullableString(RelativePath);
            bw.Write(IsEditing);
        }

        public override void Read(BinaryReader br)
        {
            UserId = br.ReadInt32();
            Username = br.ReadNullableString();
            RelativePath = br.ReadNullableString();
            IsEditing = br.ReadBoolean();
        }
    }

    public sealed class ScriptCommitRequestPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptCommitRequest;

        public string RelativePath { get; set; }
        public string BaseSha256 { get; set; }
        public string ContentUtf8 { get; set; }
        public bool IsDeleted { get; set; }
        public bool ForceOverwrite { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(RelativePath);
            bw.WriteNullableString(BaseSha256);
            bw.WriteNullableString(ContentUtf8);
            bw.Write(IsDeleted);
            bw.Write(ForceOverwrite);
        }

        public override void Read(BinaryReader br)
        {
            RelativePath = br.ReadNullableString();
            BaseSha256 = br.ReadNullableString();
            ContentUtf8 = br.ReadNullableString();
            IsDeleted = br.ReadBoolean();
            ForceOverwrite = br.ReadBoolean();
        }
    }

    public sealed class ScriptCommittedPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptCommitted;

        public string RelativePath { get; set; }
        public string NewSha256 { get; set; }
        public int NewRevision { get; set; }
        public string ContentUtf8 { get; set; }
        public bool IsDeleted { get; set; }
        public string AuthorName { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(RelativePath);
            bw.WriteNullableString(NewSha256);
            bw.Write(NewRevision);
            bw.WriteNullableString(ContentUtf8);
            bw.Write(IsDeleted);
            bw.WriteNullableString(AuthorName);
        }

        public override void Read(BinaryReader br)
        {
            RelativePath = br.ReadNullableString();
            NewSha256 = br.ReadNullableString();
            NewRevision = br.ReadInt32();
            ContentUtf8 = br.ReadNullableString();
            IsDeleted = br.ReadBoolean();
            AuthorName = br.ReadNullableString();
        }
    }

    public sealed class ScriptCommitConflictPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptCommitConflict;

        public string RelativePath { get; set; }
        public string HostSha256 { get; set; }
        public int HostRevision { get; set; }
        public string HostContentUtf8 { get; set; }
        public string LastAuthor { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(RelativePath);
            bw.WriteNullableString(HostSha256);
            bw.Write(HostRevision);
            bw.WriteNullableString(HostContentUtf8);
            bw.WriteNullableString(LastAuthor);
        }

        public override void Read(BinaryReader br)
        {
            RelativePath = br.ReadNullableString();
            HostSha256 = br.ReadNullableString();
            HostRevision = br.ReadInt32();
            HostContentUtf8 = br.ReadNullableString();
            LastAuthor = br.ReadNullableString();
        }
    }

    public sealed class ScriptPullRequestPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptPullRequest;

        public string[] RelativePaths { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteStringArray(RelativePaths);
        }

        public override void Read(BinaryReader br)
        {
            RelativePaths = br.ReadStringArray();
        }
    }

    public sealed class ScriptFileContentDto
    {
        public string RelativePath { get; set; }
        public string Sha256 { get; set; }
        public int Revision { get; set; }
        public string ContentUtf8 { get; set; }
        public bool IsDeleted { get; set; }
        public string LastAuthor { get; set; }

        public void Write(BinaryWriter bw)
        {
            bw.WriteNullableString(RelativePath);
            bw.WriteNullableString(Sha256);
            bw.Write(Revision);
            bw.WriteNullableString(ContentUtf8);
            bw.Write(IsDeleted);
            bw.WriteNullableString(LastAuthor);
        }

        public void Read(BinaryReader br)
        {
            RelativePath = br.ReadNullableString();
            Sha256 = br.ReadNullableString();
            Revision = br.ReadInt32();
            ContentUtf8 = br.ReadNullableString();
            IsDeleted = br.ReadBoolean();
            LastAuthor = br.ReadNullableString();
        }
    }

    public sealed class ScriptPullResponsePacket : Packet
    {
        public override PacketId Id => PacketId.ScriptPullResponse;

        public List<ScriptFileContentDto> Files { get; set; } = new List<ScriptFileContentDto>();

        public override void Write(BinaryWriter bw)
        {
            if (Files == null)
            {
                bw.Write(0);
                return;
            }

            bw.Write(Files.Count);
            for (int i = 0; i < Files.Count; i++)
            {
                Files[i].Write(bw);
            }
        }

        public override void Read(BinaryReader br)
        {
            int count = br.ReadInt32();
            Files = new List<ScriptFileContentDto>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new ScriptFileContentDto();
                entry.Read(br);
                Files.Add(entry);
            }
        }
    }
}
