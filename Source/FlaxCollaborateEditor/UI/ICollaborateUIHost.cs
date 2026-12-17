using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Presence;
using FlaxCollaborate.Sync;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Bridge interface between the Team Create UI controls and <c>CollaboratePlugin</c>.
    /// </summary>
    public interface ICollaborateUIHost
    {
        /// <summary>Gets the active collaboration session, or <c>null</c> when offline.</summary>
        ICollaborateSession Session { get; }

        /// <summary>Gets the last used session configuration.</summary>
        SessionConfig LastConfig { get; }

        /// <summary>Gets a value indicating whether the room password is saved locally.</summary>
        bool RememberPassword { get; }

        /// <summary>Gets a value indicating whether live C# script draft synchronization is enabled.</summary>
        bool SyncScriptDrafts { get; }

        /// <summary>Gets a value indicating whether Publish Scene runs git push after committing.</summary>
        bool PushAfterPublish { get; }

        /// <summary>Gets a human-readable summary of local vs. server Git state.</summary>
        string GitStatusText { get; }

        /// <summary>Gets a value indicating whether local Git state differs from or is behind the server.</summary>
        bool IsGitWarning { get; }

        /// <summary>Gets a value indicating whether the current project is inside a Git repository.</summary>
        bool IsGitRepo { get; }

        /// <summary>Gets a value indicating whether a Git pull action is recommended or available.</summary>
        bool CanGitPull { get; }

        /// <summary>Gets the latest remote Git publish notification message, if any.</summary>
        string LastGitNotice { get; }

        /// <summary>Saves connection and workflow settings locally (optionally debounced).</summary>
        void SaveSettings(SessionConfig config, bool rememberPassword, bool syncScriptDrafts, bool pushAfterPublish, bool immediate = true);

        /// <summary>Re-inspects local Git state and compares it against the server's scene base commit.</summary>
        System.Threading.Tasks.Task RefreshGitStatusAsync();

        /// <summary>Saves open scenes, commits only scene files to Git, optionally pushes, and notifies teammates.</summary>
        System.Threading.Tasks.Task<(bool ok, string message)> PublishSceneToGitAsync(string commitMessage, bool push);

        /// <summary>Fast-forward pulls from Git (discarding local disk copies of open scenes if confirmed).</summary>
        System.Threading.Tasks.Task<(bool ok, string message)> PullFromGitAsync();

        /// <summary>Gets the script draft manager for Team Create script synchronization.</summary>
        ScriptDraftManager Drafts { get; }

        /// <summary>Gets the camera follow and teleport controller.</summary>
        CameraFollowController CameraFollow { get; }

        /// <summary>Gets a value indicating whether a collaboration session is currently active.</summary>
        bool IsConnected { get; }

        /// <summary>Gets a value indicating whether the local editor is hosting the active session.</summary>
        bool IsHosting { get; }

        /// <summary>Gets a value indicating whether the local editor is connected to a dedicated headless server.</summary>
        bool IsConnectedToDedicatedServer { get; }

        /// <summary>Gets the list of missing local asset IDs referenced by loaded scenes.</summary>
        IReadOnlyList<Guid> MissingAssets { get; }

        /// <summary>Gets human-readable details for missing local asset references.</summary>
        IReadOnlyList<string> MissingAssetDetails { get; }

        /// <summary>Gets a value indicating whether the client is currently attempting to reconnect.</summary>
        bool IsReconnecting { get; }

        /// <summary>Gets the current 1-based reconnect attempt number, or 0 when not reconnecting.</summary>
        int ReconnectAttempt { get; }

        /// <summary>Starts hosting a new collaboration session with the specified configuration.</summary>
        Task<(bool ok, string error)> StartHostAsync(SessionConfig config);

        /// <summary>Joins an existing collaboration session with the specified configuration.</summary>
        Task<(bool ok, string error)> JoinAsync(SessionConfig config);

        /// <summary>Disconnects from the active collaboration session.</summary>
        void Disconnect();

        /// <summary>Requests a full scene resynchronization from the host.</summary>
        void RequestResync();

        /// <summary>Requests saving all open scenes.</summary>
        void RequestSave();

        /// <summary>Replaces the dedicated server's stored scene and script state with the local editor's state.</summary>
        void ResetDedicatedServerFromLocal();

        /// <summary>Opens or focuses the Team Create editor window.</summary>
        void OpenCollaborateWindow();

        /// <summary>Re-scans loaded scenes for missing local asset references.</summary>
        void RecheckMissingAssets();
    }
}
