using System;
using System.Collections.Generic;
using System.IO;

namespace FlaxCollaborate.Protocol
{
    public sealed class SceneEntryDto
    {
        public Guid SceneId { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public byte[] SceneBytes { get; set; }

        public void Write(BinaryWriter bw)
        {
            bw.Write(SceneId);
            bw.WriteNullableString(Name);
            bw.WriteNullableString(Path);
            bw.WriteNullableBytes(SceneBytes);
        }

        public void Read(BinaryReader br)
        {
            SceneId = br.ReadGuid();
            Name = br.ReadNullableString();
            Path = br.ReadNullableString();
            SceneBytes = br.ReadNullableBytes();
        }
    }

    public sealed class SceneSnapshotPacket : Packet
    {
        public override PacketId Id => PacketId.SceneSnapshot;

        public List<SceneEntryDto> Scenes { get; set; } = new List<SceneEntryDto>();
        public bool IsResync { get; set; }

        public override void Write(BinaryWriter bw)
        {
            if (Scenes == null)
            {
                bw.Write(0);
            }
            else
            {
                bw.Write(Scenes.Count);
                for (int i = 0; i < Scenes.Count; i++)
                {
                    Scenes[i].Write(bw);
                }
            }
            bw.Write(IsResync);
        }

        public override void Read(BinaryReader br)
        {
            int count = br.ReadInt32();
            Scenes = new List<SceneEntryDto>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new SceneEntryDto();
                entry.Read(br);
                Scenes.Add(entry);
            }
            IsResync = br.ReadBoolean();
        }
    }

    public sealed class ServerSeedRequestPacket : Packet
    {
        public override PacketId Id => PacketId.ServerSeedRequest;

        public bool IsInitialSeed { get; set; }
        public string Reason { get; set; }
        public long TargetSequence { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(IsInitialSeed);
            bw.WriteNullableString(Reason);
            bw.Write(TargetSequence);
        }

        public override void Read(BinaryReader br)
        {
            IsInitialSeed = br.ReadBoolean();
            Reason = br.ReadNullableString();
            TargetSequence = br.ReadInt64();
        }
    }

    public sealed class SceneSnapshotUploadPacket : Packet
    {
        public override PacketId Id => PacketId.SceneSnapshotUpload;

        public List<SceneEntryDto> Scenes { get; set; } = new List<SceneEntryDto>();
        public bool ResetRoom { get; set; }
        public long BaseSequence { get; set; }
        public bool UpdateGitBase { get; set; }
        public string GitBranch { get; set; }
        public string GitCommitSha { get; set; }

        public override void Write(BinaryWriter bw)
        {
            if (Scenes == null)
            {
                bw.Write(0);
            }
            else
            {
                bw.Write(Scenes.Count);
                for (int i = 0; i < Scenes.Count; i++)
                {
                    Scenes[i].Write(bw);
                }
            }
            bw.Write(ResetRoom);
            bw.Write(BaseSequence);
            bw.Write(UpdateGitBase);
            bw.WriteNullableString(GitBranch);
            bw.WriteNullableString(GitCommitSha);
        }

        public override void Read(BinaryReader br)
        {
            int count = br.ReadInt32();
            Scenes = new List<SceneEntryDto>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new SceneEntryDto();
                entry.Read(br);
                Scenes.Add(entry);
            }
            ResetRoom = br.ReadBoolean();
            BaseSequence = br.ReadInt64();
            UpdateGitBase = br.ReadBoolean();
            GitBranch = br.ReadNullableString();
            GitCommitSha = br.ReadNullableString();
        }
    }

    public sealed class ResyncRequestPacket : Packet
    {
        public override PacketId Id => PacketId.ResyncRequest;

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

    public sealed class ActorSpawnedPacket : Packet
    {
        public override PacketId Id => PacketId.ActorSpawned;

        public Guid RootActorId { get; set; }
        public Guid ParentId { get; set; }
        public int OrderInParent { get; set; }
        public Guid PrefabId { get; set; }
        public Guid PrefabObjectId { get; set; }
        public byte[] ActorBytes { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(RootActorId);
            bw.Write(ParentId);
            bw.Write(OrderInParent);
            bw.Write(PrefabId);
            bw.Write(PrefabObjectId);
            bw.WriteNullableBytes(ActorBytes);
        }

        public override void Read(BinaryReader br)
        {
            RootActorId = br.ReadGuid();
            ParentId = br.ReadGuid();
            OrderInParent = br.ReadInt32();
            PrefabId = br.ReadGuid();
            PrefabObjectId = br.ReadGuid();
            ActorBytes = br.ReadNullableBytes();
        }
    }

    public sealed class ActorDeletedPacket : Packet
    {
        public override PacketId Id => PacketId.ActorDeleted;

        public Guid[] ActorIds { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteGuidArray(ActorIds);
        }

        public override void Read(BinaryReader br)
        {
            ActorIds = br.ReadGuidArray();
        }
    }

    public sealed class ActorTransformPacket : Packet
    {
        public override PacketId Id => PacketId.ActorTransform;

        public Guid[] ActorIds { get; set; }
        public NetTransform[] LocalTransforms { get; set; }
        public bool IsFinal { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteGuidArray(ActorIds);
            if (LocalTransforms == null)
            {
                bw.Write(-1);
            }
            else
            {
                bw.Write(LocalTransforms.Length);
                for (int i = 0; i < LocalTransforms.Length; i++)
                {
                    bw.Write(LocalTransforms[i]);
                }
            }
            bw.Write(IsFinal);
        }

        public override void Read(BinaryReader br)
        {
            ActorIds = br.ReadGuidArray();
            int count = br.ReadInt32();
            if (count < 0)
            {
                LocalTransforms = null;
            }
            else
            {
                LocalTransforms = new NetTransform[count];
                for (int i = 0; i < count; i++)
                {
                    LocalTransforms[i] = br.ReadNetTransform();
                }
            }
            IsFinal = br.ReadBoolean();
        }
    }

    public sealed class ActorParentChangedPacket : Packet
    {
        public override PacketId Id => PacketId.ActorParentChanged;

        public Guid ActorId { get; set; }
        public Guid NewParentId { get; set; }
        public int NewOrderInParent { get; set; }
        public NetTransform LocalTransform { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.Write(NewParentId);
            bw.Write(NewOrderInParent);
            bw.Write(LocalTransform);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            NewParentId = br.ReadGuid();
            NewOrderInParent = br.ReadInt32();
            LocalTransform = br.ReadNetTransform();
        }
    }

    public sealed class ActorOrderChangedPacket : Packet
    {
        public override PacketId Id => PacketId.ActorOrderChanged;

        public Guid ActorId { get; set; }
        public int OrderInParent { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.Write(OrderInParent);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            OrderInParent = br.ReadInt32();
        }
    }

    public sealed class ActorNameChangedPacket : Packet
    {
        public override PacketId Id => PacketId.ActorNameChanged;

        public Guid ActorId { get; set; }
        public string Name { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.WriteNullableString(Name);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            Name = br.ReadNullableString();
        }
    }

    public sealed class ActorActiveChangedPacket : Packet
    {
        public override PacketId Id => PacketId.ActorActiveChanged;

        public Guid ActorId { get; set; }
        public bool IsActive { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.Write(IsActive);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            IsActive = br.ReadBoolean();
        }
    }

    public sealed class ActorPropertiesPacket : Packet
    {
        public override PacketId Id => PacketId.ActorProperties;

        public Guid ActorId { get; set; }
        public string ActorJson { get; set; }
        public string Name { get; set; }
        public bool IsActive { get; set; }
        public NetTransform LocalTransform { get; set; }
        public bool IsPartialPatch { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.WriteNullableString(ActorJson);
            bw.WriteNullableString(Name);
            bw.Write(IsActive);
            bw.Write(LocalTransform);
            bw.Write(IsPartialPatch);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            ActorJson = br.ReadNullableString();
            Name = br.ReadNullableString();
            IsActive = br.ReadBoolean();
            LocalTransform = br.ReadNetTransform();
            IsPartialPatch = br.ReadBoolean();
        }
    }

    public sealed class ScriptAddedPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptAdded;

        public Guid ActorId { get; set; }
        public Guid ScriptId { get; set; }
        public string ScriptTypeName { get; set; }
        public bool Enabled { get; set; }
        public int OrderInParent { get; set; }
        public Guid PrefabId { get; set; }
        public Guid PrefabObjectId { get; set; }
        public string ScriptJson { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.Write(ScriptId);
            bw.WriteNullableString(ScriptTypeName);
            bw.Write(Enabled);
            bw.Write(OrderInParent);
            bw.Write(PrefabId);
            bw.Write(PrefabObjectId);
            bw.WriteNullableString(ScriptJson);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            ScriptId = br.ReadGuid();
            ScriptTypeName = br.ReadNullableString();
            Enabled = br.ReadBoolean();
            OrderInParent = br.ReadInt32();
            PrefabId = br.ReadGuid();
            PrefabObjectId = br.ReadGuid();
            ScriptJson = br.ReadNullableString();
        }
    }

    public sealed class ScriptRemovedPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptRemoved;

        public Guid ActorId { get; set; }
        public Guid ScriptId { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.Write(ScriptId);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            ScriptId = br.ReadGuid();
        }
    }

    public sealed class ScriptPropertiesPacket : Packet
    {
        public override PacketId Id => PacketId.ScriptProperties;

        public Guid ActorId { get; set; }
        public Guid ScriptId { get; set; }
        public bool Enabled { get; set; }
        public int OrderInParent { get; set; }
        public string ScriptJson { get; set; }
        public bool IsPartialPatch { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(ActorId);
            bw.Write(ScriptId);
            bw.Write(Enabled);
            bw.Write(OrderInParent);
            bw.WriteNullableString(ScriptJson);
            bw.Write(IsPartialPatch);
        }

        public override void Read(BinaryReader br)
        {
            ActorId = br.ReadGuid();
            ScriptId = br.ReadGuid();
            Enabled = br.ReadBoolean();
            OrderInParent = br.ReadInt32();
            ScriptJson = br.ReadNullableString();
            IsPartialPatch = br.ReadBoolean();
        }
    }

    public sealed class ActorPrefabLinkPacket : Packet
    {
        public override PacketId Id => PacketId.ActorPrefabLink;

        public Guid[] ActorIds { get; set; }
        public Guid[] PrefabIds { get; set; }
        public Guid[] PrefabObjectIds { get; set; }
        public bool IsLinked { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.WriteGuidArray(ActorIds);
            bw.WriteGuidArray(PrefabIds);
            bw.WriteGuidArray(PrefabObjectIds);
            bw.Write(IsLinked);
        }

        public override void Read(BinaryReader br)
        {
            ActorIds = br.ReadGuidArray();
            PrefabIds = br.ReadGuidArray();
            PrefabObjectIds = br.ReadGuidArray();
            IsLinked = br.ReadBoolean();
        }
    }

    public sealed class SceneChecksumPacket : Packet
    {
        public override PacketId Id => PacketId.SceneChecksum;

        public string ChecksumSha256 { get; set; }
        public int SceneCount { get; set; }
        public int ActorCount { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(Sequence);
            bw.WriteNullableString(ChecksumSha256);
            bw.Write(SceneCount);
            bw.Write(ActorCount);
        }

        public override void Read(BinaryReader br)
        {
            Sequence = br.ReadInt64();
            ChecksumSha256 = br.ReadNullableString();
            SceneCount = br.ReadInt32();
            ActorCount = br.ReadInt32();
        }
    }

    public sealed class SyncHealthPacket : Packet
    {
        public override PacketId Id => PacketId.SyncHealth;

        public bool InSync { get; set; }
        public string Summary { get; set; }
        public long ExpectedSequence { get; set; }
        public string ExpectedChecksum { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(InSync);
            bw.WriteNullableString(Summary);
            bw.Write(ExpectedSequence);
            bw.WriteNullableString(ExpectedChecksum);
        }

        public override void Read(BinaryReader br)
        {
            InSync = br.ReadBoolean();
            Summary = br.ReadNullableString();
            ExpectedSequence = br.ReadInt64();
            ExpectedChecksum = br.ReadNullableString();
        }
    }

    public sealed class SceneLifecyclePacket : Packet
    {
        public override PacketId Id => PacketId.SceneLifecycle;

        public bool IsOpened { get; set; }
        public Guid SceneId { get; set; }
        public SceneEntryDto Scene { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(IsOpened);
            bw.Write(SceneId);
            bw.Write(Scene != null);
            if (Scene != null)
                Scene.Write(bw);
        }

        public override void Read(BinaryReader br)
        {
            IsOpened = br.ReadBoolean();
            SceneId = br.ReadGuid();
            bool hasScene = br.ReadBoolean();
            if (hasScene)
            {
                Scene = new SceneEntryDto();
                Scene.Read(br);
            }
            else
            {
                Scene = null;
            }
        }
    }

    public enum TerrainPatchAction : byte
    {
        AddOrUpdatePatch = 0,
        DeletePatch = 1,
        SetChunkMaterial = 2,
    }

    public sealed class TerrainPatchPacket : Packet
    {
        public override PacketId Id => PacketId.TerrainPatch;

        public Guid TerrainId { get; set; }
        public TerrainPatchAction Action { get; set; }
        public int PatchX { get; set; }
        public int PatchZ { get; set; }
        public int ChunkX { get; set; }
        public int ChunkZ { get; set; }
        public string PatchData { get; set; }
        public Guid MaterialId { get; set; }

        public override void Write(BinaryWriter bw)
        {
            bw.Write(TerrainId);
            bw.Write((byte)Action);
            bw.Write(PatchX);
            bw.Write(PatchZ);
            bw.Write(ChunkX);
            bw.Write(ChunkZ);
            bw.WriteNullableString(PatchData);
            bw.Write(MaterialId);
        }

        public override void Read(BinaryReader br)
        {
            TerrainId = br.ReadGuid();
            Action = (TerrainPatchAction)br.ReadByte();
            PatchX = br.ReadInt32();
            PatchZ = br.ReadInt32();
            ChunkX = br.ReadInt32();
            ChunkZ = br.ReadInt32();
            PatchData = br.ReadNullableString();
            MaterialId = br.ReadGuid();
        }
    }
}
