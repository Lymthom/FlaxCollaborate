using System;
using System.Collections.Generic;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Networking
{
    /// <summary>
    /// Common interface implemented by both host (<see cref="CollaborateServer"/>) and client (<see cref="CollaborateClient"/>) sessions.
    /// </summary>
    public interface ICollaborateSession
    {
        bool IsRunning { get; }
        bool IsHost { get; }
        bool IsDedicatedServer { get; }
        bool ServerHasState { get; }
        bool IsCatchingUp { get; }
        CollaboratorInfo LocalUser { get; }
        SessionConfig Config { get; }
        int LocalPingMs { get; }
        long LastAppliedSequence { get; }
        bool? IsInSync { get; }
        string SyncHealthSummary { get; }
        string ServerGitBranch { get; }
        string ServerGitCommitSha { get; }
        SessionFeedStore Feed { get; }

        IReadOnlyList<CollaboratorInfo> GetUsersSnapshot();
        CollaboratorInfo GetUser(int userId);
        IReadOnlyDictionary<Guid, int> GetLocksSnapshot();
        bool TryGetLockOwner(Guid actorId, out int ownerUserId);

        void SendPacket(Packet packet);
        void SendChat(string text);
        void LogActivity(string summary, bool broadcast = true);
        void KickUser(int userId, string reason = "Kicked by host");
        void Stop(string reason = "Session closed");

        event Action<Packet, int> PacketReceived;
        event Action UsersChanged;
        event Action LocksChanged;
        event Action<string> Disconnected;
        event Action<string> LogMessage;
        event Action SyncHealthChanged;
        event Action GitStateChanged;
    }
}
