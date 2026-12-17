using System;

namespace FlaxCollaborate.Protocol
{
    public enum PacketId : ushort
    {
        // Session/Control
        HandshakeRequest = 1,
        HandshakeResponse = 2,
        HeartbeatPing = 3,
        HeartbeatPong = 4,
        UserJoined = 5,
        UserLeft = 6,
        UsersList = 7,
        UserStatusChanged = 8,
        KickNotice = 9,
        ChatMessage = 10,
        ActivityLog = 11,
        SaveRequest = 12,
        SaveStatus = 13,
        GitState = 14,

        // Presence/Locks
        CameraPose = 30,
        SelectionChanged = 31,
        EditLockRequest = 32,
        EditLockState = 33,
        EditLockDenied = 34,

        // Scene Sync
        SceneSnapshot = 50,
        ResyncRequest = 51,
        ActorSpawned = 52,
        ActorDeleted = 53,
        ActorTransform = 54,
        ActorParentChanged = 55,
        ActorOrderChanged = 56,
        ActorNameChanged = 57,
        ActorActiveChanged = 58,
        ActorProperties = 59,
        ScriptAdded = 60,
        ScriptRemoved = 61,
        ScriptProperties = 62,
        ActorPrefabLink = 63,
        ServerSeedRequest = 64,
        SceneSnapshotUpload = 65,
        SceneChecksum = 66,
        SyncHealth = 67,
        SceneLifecycle = 68,
        TerrainPatch = 69,

        // Script Drafts
        ScriptManifest = 90,
        ScriptDraftStatus = 91,
        ScriptCommitRequest = 92,
        ScriptCommitted = 93,
        ScriptCommitConflict = 94,
        ScriptPullRequest = 95,
        ScriptPullResponse = 96,
        ScriptManifestUpload = 97
    }
}
