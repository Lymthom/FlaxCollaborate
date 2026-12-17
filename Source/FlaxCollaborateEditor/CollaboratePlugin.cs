using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Presence;
using FlaxCollaborate.Protocol;
using FlaxCollaborate.Sync;
using FlaxCollaborate.UI;
using FlaxEditor;
using FlaxEditor.GUI.ContextMenu;
using FlaxEngine;

namespace FlaxCollaborate
{
    /// <summary>
    /// Flax Engine 1.13.2 Editor Plugin providing Roblox Studio Team Create-style
    /// real-time collaborative scene editing, presence, and script draft syncing.
    /// </summary>
    public sealed class CollaboratePlugin : EditorPlugin, ICollaborateUIHost
    {
        private const string ReconnectDataKey = "FlaxCollaborate.Reconnect";
        private const float StatusRefreshIntervalSeconds = 1.0f;
        private const float ChecksumIntervalSeconds = 12.0f;
        private const float MissingAssetScanDebounceSeconds = 1.0f;
        private const float SettingsSaveDebounceSeconds = 0.25f;
        private static readonly int[] ReconnectBackoffSeconds = { 2, 4, 8, 15, 15 };

        private readonly Dictionary<int, PeerSelectionOutline> _peerOutlines = new Dictionary<int, PeerSelectionOutline>();

        private ICollaborateSession _session;
        private SessionConfig _lastConfig = new SessionConfig
        {
            Username = !string.IsNullOrWhiteSpace(Environment.UserName) ? Environment.UserName : "User"
        };
        private PeerCameraRenderer _cameraRenderer;
        private ViewportPresenceOverlay _presenceOverlay;
        private CameraFollowController _cameraFollow;
        private SceneSyncController _sceneSync;
        private ScriptDraftManager _drafts;
        private CollaborateWindow _window;
        private StatusBarIndicator _statusBar;
        private ContextMenuButton _menuButton;

        private float _statusRefreshTimer;
        private float _checksumTimer;
        private float _missingAssetScanTimer;
        private bool _pendingMissingAssetScan;
        private IReadOnlyList<Guid> _missingAssets = Array.Empty<Guid>();
        private IReadOnlyList<string> _missingAssetDetails = Array.Empty<string>();

        private bool _manualDisconnect;
        private CancellationTokenSource _reconnectCts;
        private bool _isReconnecting;
        private int _reconnectAttempt;
        private bool _isDisposing;
        private bool _rememberPassword = true;
        private bool _syncScriptDrafts;
        private bool _pushAfterPublish = true;
        private bool _settingsSaveDirty;
        private float _settingsSaveTimer;

        private GitRepoState _localGitState = new GitRepoState();
        private GitCommitRelation _gitRelation = GitCommitRelation.Unknown;
        private string _gitStatusText = string.Empty;
        private bool _isGitWarning;
        private bool _canGitPull;
        private string _lastGitNotice = string.Empty;

        /// <summary>Gets the active plugin instance.</summary>
        public static CollaboratePlugin Instance { get; private set; }

        /// <inheritdoc />
        public ICollaborateSession Session => _session;

        /// <inheritdoc />
        public SessionConfig LastConfig => _lastConfig;

        /// <inheritdoc />
        public bool RememberPassword => _rememberPassword;

        /// <inheritdoc />
        public bool SyncScriptDrafts => _syncScriptDrafts;

        /// <inheritdoc />
        public bool PushAfterPublish => _pushAfterPublish;

        /// <inheritdoc />
        public string GitStatusText => _gitStatusText;

        /// <inheritdoc />
        public bool IsGitWarning => _isGitWarning;

        /// <inheritdoc />
        public bool IsGitRepo => _localGitState != null && _localGitState.IsGitRepo;

        /// <inheritdoc />
        public bool CanGitPull => _canGitPull;

        /// <inheritdoc />
        public string LastGitNotice => _lastGitNotice;

        /// <inheritdoc />
        public ScriptDraftManager Drafts => _drafts;

        /// <inheritdoc />
        public CameraFollowController CameraFollow => _cameraFollow;

        /// <inheritdoc />
        public bool IsConnected => _session != null && _session.IsRunning;

        /// <inheritdoc />
        public bool IsHosting => _session != null && _session.IsRunning && _session.IsHost;

        /// <inheritdoc />
        public bool IsConnectedToDedicatedServer => _session != null && _session.IsRunning && _session.IsDedicatedServer;

        /// <inheritdoc />
        public IReadOnlyList<Guid> MissingAssets => _missingAssets;

        /// <inheritdoc />
        public IReadOnlyList<string> MissingAssetDetails => _missingAssetDetails;

        /// <inheritdoc />
        public bool IsReconnecting => _isReconnecting;

        /// <inheritdoc />
        public int ReconnectAttempt => _reconnectAttempt;

        /// <summary>Initializes plugin metadata.</summary>
        public CollaboratePlugin()
        {
            _description = new PluginDescription
            {
                Name = "FlaxCollaborate",
                Category = "Collaboration",
                Author = "FlaxCollaborate",
                Description = "Real-time multi-user Team Create plugin for Flax Engine 1.13.2.",
                Version = new Version(2, 0, 0),
                IsAlpha = false,
                IsBeta = false
            };
        }

        /// <inheritdoc />
        public override void InitializeEditor()
        {
            base.InitializeEditor();
            Instance = this;
            _isDisposing = false;
            LoadSavedSettings();

            _cameraRenderer = new PeerCameraRenderer();
            _cameraRenderer.Initialize();
            _cameraRenderer.LocalCameraMoved += OnLocalCameraMoved;

            _cameraFollow = new CameraFollowController(_cameraRenderer);
            _cameraFollow.FollowingChanged += _ => _window?.RefreshUsers();

            _presenceOverlay = new ViewportPresenceOverlay();
            _presenceOverlay.Configure(_cameraRenderer, PopulateLockedActorTags);
            _presenceOverlay.Attach();

            _sceneSync = new SceneSyncController();
            _sceneSync.SceneMutatedRemotely += OnSceneMutatedRemotely;
            _drafts = new ScriptDraftManager();
            _drafts.DraftsChanged += OnDraftsChanged;

            _window = new CollaborateWindow(Editor.Instance, this);
            _statusBar = new StatusBarIndicator(this);
            _menuButton = Editor.UI.AddMenuButton("Window", "Team Create (Collaborate)", OpenCollaborateWindow);

            Scripting.Update += OnUpdate;
            ScriptsBuilder.ScriptsReloadBegin += OnScriptsReloadBegin;

            TryRestoreAfterHotReload();
        }

        /// <inheritdoc />
        public override void DeinitializeEditor()
        {
            _isDisposing = true;
            if (_window != null && !IsConnected && !_isReconnecting)
                _window.FlushSettings();

            CancelReconnect();

            if (_settingsSaveDirty)
            {
                _settingsSaveDirty = false;
                _settingsSaveTimer = 0.0f;
                PersistSettingsNow();
            }

            Scripting.Update -= OnUpdate;
            ScriptsBuilder.ScriptsReloadBegin -= OnScriptsReloadBegin;

            if (_sceneSync != null)
            {
                _sceneSync.SceneMutatedRemotely -= OnSceneMutatedRemotely;
            }

            TearDownSession(saveReconnectState: false);

            if (_drafts != null)
            {
                _drafts.DraftsChanged -= OnDraftsChanged;
                _drafts.Dispose();
                _drafts = null;
            }

            if (_presenceOverlay != null)
            {
                _presenceOverlay.Detach();
                _presenceOverlay.Dispose();
                _presenceOverlay = null;
            }

            if (_cameraRenderer != null)
            {
                _cameraRenderer.LocalCameraMoved -= OnLocalCameraMoved;
                _cameraRenderer.Dispose();
                _cameraRenderer = null;
            }

            if (_statusBar != null)
            {
                _statusBar.Dispose();
                _statusBar = null;
            }

            if (_menuButton != null)
            {
                _menuButton.Dispose();
                _menuButton = null;
            }

            if (_window != null)
            {
                _window.Dispose();
                _window = null;
            }

            Instance = null;
            base.DeinitializeEditor();
        }

        /// <inheritdoc />
        public void OpenCollaborateWindow()
        {
            if (_window == null)
                return;

            if (_window.IsHidden)
            {
                Editor.Windows.Open(_window);
            }
            else
            {
                _window.SelectTab(true);
                _window.BringToFront();
                _window.Focus();
            }

            _window.RefreshAll();
        }

        /// <inheritdoc />
        public void RecheckMissingAssets()
        {
            RunMissingAssetScan();
        }

        /// <inheritdoc />
        public void SaveSettings(SessionConfig config, bool rememberPassword, bool syncScriptDrafts, bool pushAfterPublish, bool immediate = true)
        {
            if (config == null)
                return;

            _lastConfig = CloneConfig(config);
            _rememberPassword = rememberPassword;
            _syncScriptDrafts = syncScriptDrafts;
            _pushAfterPublish = pushAfterPublish;

            if (immediate)
            {
                _settingsSaveDirty = false;
                _settingsSaveTimer = 0.0f;
                PersistSettingsNow();
            }
            else
            {
                _settingsSaveDirty = true;
                _settingsSaveTimer = 0.0f;
            }
        }

        /// <inheritdoc />
        public async Task RefreshGitStatusAsync()
        {
            string projectFolder = Globals.ProjectFolder;
            string serverSha = _session?.ServerGitCommitSha;

            var (repoState, relation) = await Task.Run(() =>
            {
                GitRepoState state = GitHelper.InspectRepo(projectFolder);
                GitCommitRelation rel = (state.IsGitRepo && !string.IsNullOrWhiteSpace(serverSha))
                    ? GitHelper.CompareCommits(state.RepoRoot, state.CommitSha, serverSha)
                    : GitCommitRelation.Unknown;
                return (state, rel);
            });

            if (_isDisposing)
                return;

            _localGitState = repoState;
            _gitRelation = relation;
            UpdateGitStatusSummary();
            _window?.RefreshSessionState();
        }

        /// <inheritdoc />
        public async Task<(bool ok, string message)> PublishSceneToGitAsync(string commitMessage, bool push)
        {
            if (_session == null || !_session.IsRunning || (!IsHosting && !IsConnectedToDedicatedServer))
                return (false, "Connect as Host or to a Dedicated Server to publish.");

            string projectFolder = Globals.ProjectFolder;
            GitRepoState state = await Task.Run(() => GitHelper.InspectRepo(projectFolder));
            if (!state.IsGitRepo)
            {
                _localGitState = state;
                UpdateGitStatusSummary();
                return (false, "Project folder is not inside a Git repository.");
            }

            _localGitState = state;
            if (!string.IsNullOrEmpty(_session.ServerGitCommitSha))
            {
                _gitRelation = await Task.Run(() => GitHelper.CompareCommits(state.RepoRoot, state.CommitSha, _session.ServerGitCommitSha));
                UpdateGitStatusSummary();

                bool branchDiffers = !string.IsNullOrEmpty(_session.ServerGitBranch)
                    && !string.Equals(_session.ServerGitBranch, state.Branch, StringComparison.Ordinal);

                if (branchDiffers ||
                    _gitRelation == GitCommitRelation.LocalBehind ||
                    _gitRelation == GitCommitRelation.Diverged ||
                    _gitRelation == GitCommitRelation.RemoteCommitMissing)
                {
                    DialogResult confirm = MessageBox.Show(
                        "Your local Git branch/commit is behind or differs from the server's scene base. Publish anyway?",
                        "Publish Scene to Git",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);

                    if (confirm != DialogResult.Yes)
                        return (false, "Publish cancelled.");
                }
            }

            Editor.Instance.Scene.SaveScenes();

            var rawPaths = new List<string>();
            int sceneCount = Level.ScenesCount;
            for (int i = 0; i < sceneCount; i++)
            {
                Scene scene = Level.GetScene(i);
                if (scene == null || !scene)
                    continue;

                if (!string.IsNullOrWhiteSpace(scene.Path))
                    rawPaths.Add(scene.Path);
                if (!string.IsNullOrWhiteSpace(scene.DataFolderPath))
                    rawPaths.Add(scene.DataFolderPath);
            }

            List<string> relativePaths = GitHelper.ToRepoRelativePaths(state.RepoRoot, rawPaths);
            if (relativePaths.Count == 0)
                return (false, "No saved scene files found inside the Git repository.");

            int localUserId = _session.LocalUser?.Id ?? -1;
            var otherCollaborators = _session.GetUsersSnapshot()
                .Where(u => u.Id != localUserId && !string.IsNullOrWhiteSpace(u.Name))
                .Select(u => u.Name)
                .ToList();

            GitOperationResult result = await Task.Run(() =>
                GitHelper.PublishScenePaths(state.RepoRoot, relativePaths, commitMessage, otherCollaborators, push));

            if (!result.Success || result.NothingToCommit)
                return (result.Success, result.Message);

            _pushAfterPublish = push;
            PersistSettingsNow();

            string localName = _session.LocalUser?.Name ?? "User";
            string subject = string.IsNullOrWhiteSpace(commitMessage) ? "Update scene via Team Create" : commitMessage.Trim();

            if (_session is CollaborateClient client && client.IsDedicatedServer)
            {
                var scenes = SceneSnapshotManager.CaptureLoadedScenes();
                client.UploadSceneSnapshot(scenes, resetRoom: false, gitBranch: result.Branch, gitCommitSha: result.CommitSha, updateGitBase: true);
                client.SendPacket(new GitStatePacket
                {
                    Branch = result.Branch,
                    CommitSha = result.CommitSha,
                    PublishedBy = localName,
                    CommitMessage = subject,
                    TimestampUtcTicks = DateTime.UtcNow.Ticks
                });
            }
            else if (_session is CollaborateServer server)
            {
                server.SendPacket(new GitStatePacket
                {
                    Branch = result.Branch,
                    CommitSha = result.CommitSha,
                    PublishedBy = localName,
                    CommitMessage = subject,
                    TimestampUtcTicks = DateTime.UtcNow.Ticks
                });
            }

            _session.LogActivity($"published scene to Git ({result.Branch} @ {GitHelper.ShortenSha(result.CommitSha)}): {subject}");
            _lastGitNotice = string.Empty;
            await RefreshGitStatusAsync();
            return (true, result.Message);
        }

        /// <inheritdoc />
        public async Task<(bool ok, string message)> PullFromGitAsync()
        {
            string projectFolder = Globals.ProjectFolder;
            GitRepoState state = await Task.Run(() => GitHelper.InspectRepo(projectFolder));
            if (!state.IsGitRepo)
            {
                _localGitState = state;
                UpdateGitStatusSummary();
                return (false, "Project folder is not inside a Git repository.");
            }

            var rawPaths = new List<string>();
            int sceneCount = Level.ScenesCount;
            for (int i = 0; i < sceneCount; i++)
            {
                Scene scene = Level.GetScene(i);
                if (scene == null || !scene)
                    continue;

                if (!string.IsNullOrWhiteSpace(scene.Path))
                    rawPaths.Add(scene.Path);
                if (!string.IsNullOrWhiteSpace(scene.DataFolderPath))
                    rawPaths.Add(scene.DataFolderPath);
            }

            List<string> relScenePaths = GitHelper.ToRepoRelativePaths(state.RepoRoot, rawPaths);
            List<string> dirtyTracked = relScenePaths.Count > 0
                ? await Task.Run(() => GitHelper.FindDirtyPaths(state.RepoRoot, relScenePaths, includeUntracked: false))
                : new List<string>();

            if (dirtyTracked.Count > 0)
            {
                DialogResult answer = MessageBox.Show(
                    $"Discard local disk changes to:\n{string.Join("\n", dirtyTracked)}\n\nso 'git pull --ff-only' can succeed? (Your live session and unrelated files will not be touched.)",
                    "Git Pull",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (answer != DialogResult.Yes)
                    return (false, "Git pull cancelled.");
            }

            GitOperationResult result = await Task.Run(() =>
                GitHelper.DiscardPathsAndPullFastForward(state.RepoRoot, dirtyTracked, allowDiscard: dirtyTracked.Count > 0));

            if (result.Success)
            {
                _lastGitNotice = string.Empty;
                RunMissingAssetScan();
                await RefreshGitStatusAsync();
            }

            return (result.Success, result.Message);
        }

        /// <inheritdoc />
        public async Task<(bool ok, string error)> StartHostAsync(SessionConfig config)
        {
            if (config == null)
                return (false, "Invalid configuration.");

            CancelReconnect();
            _manualDisconnect = false;
            TearDownSession(saveReconnectState: false);
            _lastConfig = CloneConfig(config);
            _settingsSaveDirty = false;
            _settingsSaveTimer = 0.0f;
            PersistSettingsNow();
            _localGitState = GitHelper.InspectRepo(Globals.ProjectFolder);
            _lastGitNotice = string.Empty;

            var server = new CollaborateServer(DispatchToMainThread)
            {
                CaptureSceneSnapshotProvider = SceneSnapshotManager.CaptureLoadedScenes,
                ScriptManifestProvider = () => (_syncScriptDrafts && _drafts != null) ? _drafts.BuildHostManifest() : new ScriptManifestPacket(),
                GitStateProvider = () => (_localGitState?.Branch ?? string.Empty, _localGitState?.CommitSha ?? string.Empty),
                OnScriptCommitRequested = (senderId, req) =>
                {
                    if (_syncScriptDrafts && _drafts != null)
                        _drafts.HandleCommitRequestOnHost(senderId, req);
                    return Task.CompletedTask;
                },
                OnScriptPullRequested = (senderId, req) =>
                {
                    if (_syncScriptDrafts && _drafts != null)
                        _drafts.HandlePullRequestOnHost(senderId, req);
                    return Task.CompletedTask;
                },
                OnSaveRequested = requestedBy =>
                {
                    Editor.Instance.Scene.SaveScenes();
                    _session?.LogActivity($"Scenes saved by host (requested by {requestedBy})");
                    return true;
                }
            };

            AttachSessionEvents(server);
            var (success, error) = await server.StartAsync(config);
            if (!success)
            {
                DetachSessionEvents(server);
                return (false, error ?? "Failed to start host.");
            }

            _session = server;
            _sceneSync.Attach(server);
            if (_syncScriptDrafts)
                _drafts.Attach(server);
            SyncPeerVisuals();
            _cameraRenderer?.ResetLocalPoseBroadcast();
            UpdateGitStatusSummary();
            _window?.RefreshAll();
            _statusBar?.Refresh();
            return (true, null);
        }

        /// <inheritdoc />
        public async Task<(bool ok, string error)> JoinAsync(SessionConfig config)
        {
            if (config == null)
                return (false, "Invalid configuration.");

            CancelReconnect();
            _manualDisconnect = false;
            return await JoinCoreAsync(config);
        }

        private async Task<(bool ok, string error)> JoinCoreAsync(SessionConfig config)
        {
            TearDownSession(saveReconnectState: false);
            _lastConfig = CloneConfig(config);
            _settingsSaveDirty = false;
            _settingsSaveTimer = 0.0f;
            PersistSettingsNow();

            var client = new CollaborateClient(DispatchToMainThread);
            AttachSessionEvents(client);

            var (success, error) = await client.ConnectAsync(config);
            if (!success)
            {
                DetachSessionEvents(client);
                return (false, error ?? "Failed to connect to host.");
            }

            _session = client;
            _sceneSync.Attach(client);
            if (_syncScriptDrafts)
                _drafts.Attach(client);
            SyncPeerVisuals();
            _cameraRenderer?.ResetLocalPoseBroadcast();
            _ = RefreshGitStatusAsync();
            _window?.RefreshAll();
            _statusBar?.Refresh();
            return (true, null);
        }

        /// <inheritdoc />
        public void Disconnect()
        {
            _manualDisconnect = true;
            CancelReconnect();
            TearDownSession(saveReconnectState: false);
            _window?.RefreshAll();
            _statusBar?.Refresh();
        }

        /// <inheritdoc />
        public void RequestResync()
        {
            if (_session is CollaborateClient client && client.IsRunning)
            {
                client.RequestResync("Manual resync requested");
            }
        }

        /// <inheritdoc />
        public void RequestSave()
        {
            if (_session == null || !_session.IsRunning)
                return;

            if (_session.IsHost || _session.IsDedicatedServer)
            {
                Editor.Instance.Scene.SaveScenes();
                string who = _session.LocalUser?.Name ?? "User";
                _session.LogActivity($"{who} saved scenes locally (ready for Git)");
                if (_session.IsHost)
                    _session.SendPacket(new SaveStatusPacket { Success = true, Message = "Host saved all scenes." });
                else
                    Editor.Instance.UI.AddStatusMessage("Saved synced scenes locally (ready for Git).");
            }
            else if (_session is CollaborateClient client)
            {
                client.RequestHostSave();
            }
        }

        /// <inheritdoc />
        public void ResetDedicatedServerFromLocal()
        {
            if (_session is not CollaborateClient client || !client.IsRunning || !client.IsDedicatedServer)
                return;

            string targetDesc = _syncScriptDrafts ? "scenes and scripts" : "scenes";
            var res = MessageBox.Show(
                $"Replace the dedicated server's stored {targetDesc} with your current local editor state and push it to all connected teammates?",
                "Reset Dedicated Server",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (res != DialogResult.Yes)
                return;

            _localGitState = GitHelper.InspectRepo(Globals.ProjectFolder);
            var scenes = SceneSnapshotManager.CaptureLoadedScenes();
            client.UploadSceneSnapshot(
                scenes,
                resetRoom: true,
                gitBranch: _localGitState.Branch,
                gitCommitSha: _localGitState.CommitSha,
                updateGitBase: _localGitState.IsGitRepo);

            if (_syncScriptDrafts && _drafts != null)
            {
                var scripts = _drafts.BuildFullScriptFilesSnapshot();
                client.UploadScriptManifest(scripts, resetScripts: true);
            }

            _lastGitNotice = string.Empty;
            UpdateGitStatusSummary();
            client.LogActivity("reset the dedicated server state from local Git checkout");
            Editor.Instance.UI.AddStatusMessage(_syncScriptDrafts
                ? "Uploaded local scenes & scripts to reset Dedicated Server."
                : "Uploaded local scenes to reset Dedicated Server.");
        }

        private void OnUpdate()
        {
            float dt = Time.UnscaledDeltaTime;
            _cameraRenderer?.Update(dt, sendLocalPose: IsConnected);
            _cameraFollow?.Update(dt);

            if (_settingsSaveDirty)
            {
                _settingsSaveTimer += dt;
                if (_settingsSaveTimer >= SettingsSaveDebounceSeconds)
                {
                    _settingsSaveDirty = false;
                    _settingsSaveTimer = 0.0f;
                    PersistSettingsNow();
                }
            }

            _statusRefreshTimer += dt;
            if (_statusRefreshTimer >= StatusRefreshIntervalSeconds)
            {
                _statusRefreshTimer = 0.0f;
                _statusBar?.Refresh();
            }

            if (_pendingMissingAssetScan)
            {
                _missingAssetScanTimer += dt;
                if (_missingAssetScanTimer >= MissingAssetScanDebounceSeconds)
                {
                    RunMissingAssetScan();
                }
            }

            if (_session != null && _session.IsRunning && _sceneSync != null && _sceneSync.IsLocalIdleForChecksum)
            {
                _checksumTimer += dt;
                if (_checksumTimer >= ChecksumIntervalSeconds)
                {
                    _checksumTimer = 0.0f;
                    SendSceneChecksum();
                }
            }
            else
            {
                _checksumTimer = 0.0f;
            }
        }

        private void OnScriptsReloadBegin()
        {
            CancelReconnect();
            TearDownSession(saveReconnectState: true);
        }

        private void TryRestoreAfterHotReload()
        {
            var customData = Editor.Instance?.CustomData;
            if (customData == null || !customData.TryGetValue(ReconnectDataKey, out string serialized) || string.IsNullOrEmpty(serialized))
                return;

            customData.Remove(ReconnectDataKey);
            string[] parts = serialized.Split('\n');
            if (parts.Length < 6)
                return;

            bool wasHost = parts[0] == "H";
            var config = new SessionConfig
            {
                Username = parts[1],
                Host = parts[2],
                Port = int.TryParse(parts[3], out int port) ? port : 25874,
                Password = parts[4],
                Color = ParseNetColor(parts[5])
            };
            _lastConfig = config;

            Scripting.InvokeOnUpdate(async () =>
            {
                if (_isDisposing)
                    return;

                if (wasHost)
                    await StartHostAsync(config);
                else
                    await JoinAsync(config);
            });
        }

        private void TearDownSession(bool saveReconnectState)
        {
            if (saveReconnectState && _session != null && _session.IsRunning)
            {
                var cfg = _lastConfig ?? _session.Config;
                string c = $"{cfg.Color.R:R},{cfg.Color.G:R},{cfg.Color.B:R},{cfg.Color.A:R}";
                Editor.Instance.CustomData[ReconnectDataKey] = string.Join("\n",
                    _session.IsHost ? "H" : "C",
                    cfg.Username ?? "User",
                    cfg.Host ?? "127.0.0.1",
                    cfg.Port.ToString(),
                    cfg.Password ?? string.Empty,
                    c);
            }

            if (!saveReconnectState && _session is CollaborateClient client && client.IsRunning && client.IsDedicatedServer)
            {
                try
                {
                    var scenes = SceneSnapshotManager.CaptureLoadedScenes();
                    client.UploadSceneSnapshot(scenes, resetRoom: false);
                }
                catch
                {
                    // Best-effort checkpoint on disconnect.
                }
            }

            _cameraFollow?.StopFollowing();
            _sceneSync?.Detach();
            _drafts?.Detach();

            _checksumTimer = 0.0f;
            _pendingMissingAssetScan = false;
            _missingAssetScanTimer = 0.0f;
            _missingAssets = Array.Empty<Guid>();
            _missingAssetDetails = Array.Empty<string>();
            _sceneSync?.TrackedMissingAssets.Clear();

            if (_session != null)
            {
                var old = _session;
                _session = null;
                DetachSessionEvents(old);
                old.Stop("Session closed");
            }

            ClearPeerVisuals();
        }

        private void AttachSessionEvents(ICollaborateSession session)
        {
            session.PacketReceived += OnPacketReceived;
            session.UsersChanged += OnUsersChanged;
            session.LocksChanged += OnLocksChanged;
            session.SyncHealthChanged += OnSyncHealthChanged;
            session.Disconnected += OnSessionDisconnected;
            session.LogMessage += OnSessionLogMessage;
            session.Feed.FeedUpdated += OnFeedUpdated;
            session.GitStateChanged += OnGitStateChanged;
        }

        private void DetachSessionEvents(ICollaborateSession session)
        {
            session.PacketReceived -= OnPacketReceived;
            session.UsersChanged -= OnUsersChanged;
            session.LocksChanged -= OnLocksChanged;
            session.SyncHealthChanged -= OnSyncHealthChanged;
            session.Disconnected -= OnSessionDisconnected;
            session.LogMessage -= OnSessionLogMessage;
            session.Feed.FeedUpdated -= OnFeedUpdated;
            session.GitStateChanged -= OnGitStateChanged;
        }

        private void OnPacketReceived(Packet packet, int senderId)
        {
            if (_isDisposing || packet == null)
                return;

            switch (packet)
            {
                case CameraPosePacket pose:
                    if (_session == null || pose.UserId != _session.LocalUser?.Id)
                    {
                        _cameraRenderer?.UpdateRemoteCamera(
                            pose.UserId,
                            FlaxSerializationBridge.ToFlaxVector3(pose.Position),
                            FlaxSerializationBridge.ToFlaxQuaternion(pose.Orientation));
                    }
                    break;

                case ScriptManifestPacket manifest:
                    if (_syncScriptDrafts)
                        _drafts?.HandleManifest(manifest);
                    break;

                case ScriptCommittedPacket committed:
                    if (_syncScriptDrafts)
                        _drafts?.HandleCommitted(committed);
                    break;

                case ScriptCommitConflictPacket conflict:
                    if (_syncScriptDrafts)
                    {
                        _drafts?.HandleConflict(conflict);
                        Editor.Instance.UI.AddStatusMessage($"Script conflict on {conflict.RelativePath} (Host rev {conflict.HostRevision})");
                    }
                    break;

                case ScriptPullResponsePacket pullResp:
                    if (_syncScriptDrafts)
                        _drafts?.HandlePullResponse(pullResp);
                    break;

                case ScriptDraftStatusPacket draftStatus:
                    if (_syncScriptDrafts)
                        _drafts?.HandleDraftStatus(draftStatus);
                    break;

                case GitStatePacket gitState:
                    if (!string.IsNullOrWhiteSpace(gitState.PublishedBy) &&
                        !string.Equals(gitState.PublishedBy, _session?.LocalUser?.Name, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(gitState.CommitSha))
                    {
                        _lastGitNotice = $"{gitState.PublishedBy} published scene to Git ({GitHelper.ShortenSha(gitState.CommitSha)}): {gitState.CommitMessage}";
                        Editor.Instance.UI.AddStatusMessage(_lastGitNotice);
                    }
                    _ = RefreshGitStatusAsync();
                    break;

                case EditLockDeniedPacket denied:
                    Editor.Instance.UI.AddStatusMessage($"Actor locked by {denied.HolderName}");
                    break;

                case SaveStatusPacket saveStatus:
                    Editor.Instance.UI.AddStatusMessage(saveStatus.Message);
                    break;

                case ServerSeedRequestPacket seedReq:
                    if (_session is CollaborateClient seedClient && seedClient.IsRunning)
                    {
                        var scenes = SceneSnapshotManager.CaptureLoadedScenes();
                        if (seedReq.IsInitialSeed)
                        {
                            GitRepoState gs = GitHelper.InspectRepo(Globals.ProjectFolder);
                            _localGitState = gs;
                            seedClient.UploadSceneSnapshot(
                                scenes,
                                resetRoom: false,
                                gitBranch: gs.Branch,
                                gitCommitSha: gs.CommitSha,
                                updateGitBase: gs.IsGitRepo);
                            UpdateGitStatusSummary();

                            if (_syncScriptDrafts && _drafts != null)
                            {
                                var scripts = _drafts.BuildFullScriptFilesSnapshot();
                                seedClient.UploadScriptManifest(scripts, resetScripts: true);
                            }
                        }
                        else
                        {
                            seedClient.UploadSceneSnapshot(scenes, resetRoom: false);
                        }

                        Editor.Instance.UI.AddStatusMessage(seedReq.IsInitialSeed
                            ? "Seeded empty Dedicated Server with local scenes."
                            : "Uploaded checkpoint snapshot to Dedicated Server.");
                    }
                    break;

                default:
                    _sceneSync?.ApplyRemotePacket(packet);
                    break;
            }
        }

        private void OnUsersChanged()
        {
            SyncPeerVisuals();
            _window?.RefreshUsers();
            _statusBar?.Refresh();
        }

        private void OnLocksChanged()
        {
            _window?.RefreshUsers();
        }

        private void OnFeedUpdated()
        {
            _window?.RefreshFeed();
        }

        private void OnDraftsChanged()
        {
            _window?.RefreshDrafts();
        }

        private void OnSyncHealthChanged()
        {
            _window?.RefreshSessionState();
            _statusBar?.Refresh();
        }

        private void OnGitStateChanged()
        {
            _ = RefreshGitStatusAsync();
        }

        private void UpdateGitStatusSummary()
        {
            if (_localGitState == null || !_localGitState.IsGitRepo)
            {
                _gitStatusText = "Git: Not a Git repository (or git not installed)";
                _isGitWarning = false;
                _canGitPull = false;
                return;
            }

            if (_session == null || !_session.IsRunning)
            {
                _gitStatusText = $"Git: {_localGitState.Branch} @ {_localGitState.ShortSha}";
                _isGitWarning = false;
                _canGitPull = false;
                return;
            }

            string serverSha = _session.ServerGitCommitSha;
            string serverBranch = _session.ServerGitBranch;
            if (string.IsNullOrEmpty(serverSha))
            {
                _gitStatusText = $"Git: {_localGitState.Branch} @ {_localGitState.ShortSha} (server unanchored)";
                _isGitWarning = false;
                _canGitPull = false;
                return;
            }

            if (!string.IsNullOrEmpty(serverBranch) && !string.Equals(serverBranch, _localGitState.Branch, StringComparison.Ordinal))
            {
                _gitStatusText = $"Git: Different branch! Server is on '{serverBranch} @ {GitHelper.ShortenSha(serverSha)}', you are on '{_localGitState.Branch} @ {_localGitState.ShortSha}'";
                _isGitWarning = true;
                _canGitPull = false;
                return;
            }

            switch (_gitRelation)
            {
                case GitCommitRelation.Same:
                    _gitStatusText = $"Git: {_localGitState.Branch} @ {_localGitState.ShortSha} (in sync)";
                    _isGitWarning = false;
                    _canGitPull = _missingAssets.Count > 0;
                    break;
                case GitCommitRelation.LocalBehind:
                    _gitStatusText = $"Git: Behind server (yours {_localGitState.ShortSha}, server {GitHelper.ShortenSha(serverSha)}) — click Git Pull";
                    _isGitWarning = true;
                    _canGitPull = true;
                    break;
                case GitCommitRelation.RemoteCommitMissing:
                    _gitStatusText = $"Git: Server commit {GitHelper.ShortenSha(serverSha)} not fetched locally — click Git Pull";
                    _isGitWarning = true;
                    _canGitPull = true;
                    break;
                case GitCommitRelation.LocalAhead:
                    _gitStatusText = $"Git: Ahead of server (yours {_localGitState.ShortSha}, server {GitHelper.ShortenSha(serverSha)}) — click Reset Server if you pulled offline scene edits";
                    _isGitWarning = true;
                    _canGitPull = false;
                    break;
                case GitCommitRelation.Diverged:
                    _gitStatusText = $"Git: Diverged from server (yours {_localGitState.ShortSha}, server {GitHelper.ShortenSha(serverSha)}) — pull/merge in Git";
                    _isGitWarning = true;
                    _canGitPull = false;
                    break;
                default:
                    _gitStatusText = $"Git: {_localGitState.Branch} @ {_localGitState.ShortSha} (server {GitHelper.ShortenSha(serverSha)})";
                    _isGitWarning = false;
                    _canGitPull = _missingAssets.Count > 0;
                    break;
            }
        }

        private void OnSceneMutatedRemotely()
        {
            _pendingMissingAssetScan = true;
            _missingAssetScanTimer = 0.0f;
        }

        private void RunMissingAssetScan()
        {
            _pendingMissingAssetScan = false;
            _missingAssetScanTimer = 0.0f;
            try
            {
                MissingAssetScanner.CollectMissingAssets(
                    _sceneSync?.TrackedMissingAssets,
                    out List<Guid> missing,
                    out List<string> details);

                bool changed = !_missingAssets.SequenceEqual(missing);
                _missingAssets = missing;
                _missingAssetDetails = details;

                if (changed && missing.Count > 0)
                {
                    int previewCount = Math.Min(details.Count, 10);
                    string preview = string.Join(", ", details.Take(previewCount));
                    string suffix = details.Count > previewCount ? $" (+{details.Count - previewCount} more)" : string.Empty;
                    Debug.LogWarning($"[FlaxCollaborate] Missing {missing.Count} local asset(s) (run git pull): {preview}{suffix}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FlaxCollaborate] Missing asset scan failed: {ex.Message}");
            }
            _window?.RefreshSessionState();
        }

        private void SendSceneChecksum()
        {
            if (_session == null || !_session.IsRunning)
                return;

            try
            {
                var (checksum, sceneCount, actorCount) = SceneChecksumCalculator.ComputeLoadedScenesChecksum();
                _session.SendPacket(new SceneChecksumPacket
                {
                    Sequence = _session.LastAppliedSequence,
                    ChecksumSha256 = checksum,
                    SceneCount = sceneCount,
                    ActorCount = actorCount
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FlaxCollaborate] Failed to compute/send scene checksum: {ex.Message}");
            }
        }

        private void OnSessionDisconnected(string reason)
        {
            if (_isDisposing)
                return;

            var oldClient = _session;
            bool shouldReconnect = !_manualDisconnect &&
                                   oldClient is CollaborateClient c &&
                                   !c.WasKickedOrRejected &&
                                   _lastConfig != null;

            Editor.Instance.UI.AddStatusMessage($"Team Create disconnected: {reason}");
            TearDownSession(saveReconnectState: false);

            if (shouldReconnect && !_isReconnecting)
            {
                _reconnectCts = new CancellationTokenSource();
                _ = ReconnectLoopAsync(CloneConfig(_lastConfig), _reconnectCts.Token);
            }

            _window?.RefreshAll();
            _statusBar?.Refresh();
        }

        private void CancelReconnect()
        {
            if (_reconnectCts != null)
            {
                try
                {
                    _reconnectCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                _reconnectCts.Dispose();
                _reconnectCts = null;
            }
            _isReconnecting = false;
            _reconnectAttempt = 0;
        }

        private async Task ReconnectLoopAsync(SessionConfig config, CancellationToken ct)
        {
            _isReconnecting = true;
            _reconnectAttempt = 0;

            try
            {
                for (int i = 0; i < ReconnectBackoffSeconds.Length; i++)
                {
                    if (ct.IsCancellationRequested || _isDisposing)
                        break;

                    _reconnectAttempt = i + 1;
                    DispatchToMainThread(() =>
                    {
                        if (_isDisposing)
                            return;
                        _window?.RefreshSessionState();
                        _statusBar?.Refresh();
                    });

                    int delaySeconds = ReconnectBackoffSeconds[i];
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (ct.IsCancellationRequested || _isDisposing)
                        break;

                    var (ok, error) = await RunOnMainThreadAsync(() => JoinCoreAsync(config), ct);
                    if (ok)
                    {
                        int attempt = _reconnectAttempt;
                        DispatchToMainThread(() =>
                        {
                            if (!_isDisposing)
                                Editor.Instance.UI.AddStatusMessage($"Team Create reconnected on attempt {attempt}.");
                        });
                        return;
                    }

                    Debug.LogWarning($"[FlaxCollaborate] Reconnect attempt {_reconnectAttempt}/{ReconnectBackoffSeconds.Length} failed: {error}");
                }

                if (!ct.IsCancellationRequested && !_isDisposing)
                {
                    DispatchToMainThread(() =>
                    {
                        if (!_isDisposing)
                            Editor.Instance.UI.AddStatusMessage($"Team Create failed to reconnect after {ReconnectBackoffSeconds.Length} attempts.");
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by user or plugin teardown.
            }
            finally
            {
                _isReconnecting = false;
                _reconnectAttempt = 0;
                DispatchToMainThread(() =>
                {
                    if (_isDisposing)
                        return;
                    _window?.RefreshAll();
                    _statusBar?.Refresh();
                });
            }
        }

        private static Task<T> RunOnMainThreadAsync<T>(Func<Task<T>> func, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            DispatchToMainThread(async () =>
            {
                try
                {
                    if (ct.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(ct);
                        return;
                    }
                    var result = await func();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    reg.Dispose();
                }
            });
            return tcs.Task;
        }

        private void OnSessionLogMessage(string message)
        {
            if (!string.IsNullOrEmpty(message))
                Debug.Log($"[FlaxCollaborate] {message}");
        }

        private void OnLocalCameraMoved(Vector3 pos, Quaternion rot)
        {
            if (_session == null || !_session.IsRunning || _session.LocalUser == null)
                return;

            _session.SendPacket(new CameraPosePacket
            {
                UserId = _session.LocalUser.Id,
                Position = FlaxSerializationBridge.ToNet(pos),
                Orientation = FlaxSerializationBridge.ToNet(rot)
            });
        }

        private void SyncPeerVisuals()
        {
            if (_session == null || _cameraRenderer == null)
            {
                ClearPeerVisuals();
                return;
            }

            int localId = _session.LocalUser?.Id ?? -1;
            var users = _session.GetUsersSnapshot();
            var activeRemoteIds = new HashSet<int>();

            foreach (var user in users)
            {
                if (user.Id == localId)
                    continue;

                activeRemoteIds.Add(user.Id);
                Color color = FlaxSerializationBridge.ToFlaxColor(user.Color);
                _cameraRenderer.AddOrUpdatePeer(user.Id, user.Name, color);
                _cameraRenderer.UpdateRemoteCamera(
                    user.Id,
                    FlaxSerializationBridge.ToFlaxVector3(user.TargetPosition),
                    FlaxSerializationBridge.ToFlaxQuaternion(user.TargetOrientation));

                if (!_peerOutlines.TryGetValue(user.Id, out var outline))
                {
                    int capturedId = user.Id;
                    outline = PeerSelectionOutline.Create(color, () => GetPeerSelection(capturedId));
                    outline.Attach();
                    _peerOutlines[user.Id] = outline;
                }
                else
                {
                    outline.SetColor(color);
                }
            }

            var toRemove = new List<int>();
            foreach (var kvp in _peerOutlines)
            {
                if (!activeRemoteIds.Contains(kvp.Key))
                    toRemove.Add(kvp.Key);
            }

            foreach (int id in toRemove)
            {
                _cameraRenderer.RemovePeer(id);
                if (_peerOutlines.TryGetValue(id, out var outline))
                {
                    PeerSelectionOutline.DestroyOutline(ref outline);
                    _peerOutlines.Remove(id);
                }
            }
        }

        private IReadOnlyList<Guid> GetPeerSelection(int userId)
        {
            var user = _session?.GetUser(userId);
            return user?.Selection;
        }

        private void ClearPeerVisuals()
        {
            _cameraRenderer?.ClearPeers();
            foreach (var kvp in _peerOutlines)
            {
                var outline = kvp.Value;
                PeerSelectionOutline.DestroyOutline(ref outline);
            }
            _peerOutlines.Clear();
        }

        private void PopulateLockedActorTags(List<LockedActorTag> tags)
        {
            if (_session == null || !_session.IsRunning || _session.LocalUser == null)
                return;

            int localId = _session.LocalUser.Id;
            var locks = _session.GetLocksSnapshot();
            foreach (var kvp in locks)
            {
                if (kvp.Value == localId)
                    continue;

                var owner = _session.GetUser(kvp.Value);
                if (owner == null)
                    continue;

                tags.Add(new LockedActorTag(kvp.Key, owner.Name, FlaxSerializationBridge.ToFlaxColor(owner.Color)));
            }
        }

        private static void DispatchToMainThread(Action action)
        {
            if (action == null)
                return;
            Scripting.InvokeOnUpdate(action);
        }

        private void LoadSavedSettings()
        {
            try
            {
                string path = CollaborateSettingsStore.GetDefaultFilePath();
                string fallbackUser = !string.IsNullOrWhiteSpace(Environment.UserName) ? Environment.UserName : "User";
                _lastConfig = CollaborateSettingsStore.Load(
                    path,
                    Globals.ProjectFolder,
                    fallbackUser,
                    out _rememberPassword,
                    out _syncScriptDrafts,
                    out _pushAfterPublish);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FlaxCollaborate] Failed to load saved settings: {ex.Message}");
            }
        }

        private void PersistSettingsNow()
        {
            if (_lastConfig == null)
                return;

            try
            {
                string path = CollaborateSettingsStore.GetDefaultFilePath();
                CollaborateSettingsStore.Save(path, Globals.ProjectFolder, _lastConfig, _rememberPassword, _syncScriptDrafts, _pushAfterPublish);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FlaxCollaborate] Failed to save settings: {ex.Message}");
            }
        }

        private static SessionConfig CloneConfig(SessionConfig cfg)
        {
            return new SessionConfig
            {
                Username = cfg.Username,
                Color = cfg.Color,
                Host = cfg.Host,
                Port = cfg.Port,
                Password = cfg.Password,
                HeartbeatIntervalMs = cfg.HeartbeatIntervalMs,
                HeartbeatTimeoutMs = cfg.HeartbeatTimeoutMs
            };
        }

        private static NetColor ParseNetColor(string s)
        {
            if (string.IsNullOrEmpty(s))
                return SessionConfig.GenerateDistinctColor(1);

            string[] p = s.Split(',');
            if (p.Length == 4 &&
                float.TryParse(p[0], out float r) &&
                float.TryParse(p[1], out float g) &&
                float.TryParse(p[2], out float b) &&
                float.TryParse(p[3], out float a))
            {
                return new NetColor(r, g, b, a);
            }
            return SessionConfig.GenerateDistinctColor(1);
        }
    }
}
