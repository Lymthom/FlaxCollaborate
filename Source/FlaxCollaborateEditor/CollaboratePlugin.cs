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
        private bool _settingsSaveDirty;
        private float _settingsSaveTimer;

        /// <summary>Gets the active plugin instance.</summary>
        public static CollaboratePlugin Instance { get; private set; }

        /// <inheritdoc />
        public ICollaborateSession Session => _session;

        /// <inheritdoc />
        public SessionConfig LastConfig => _lastConfig;

        /// <inheritdoc />
        public bool RememberPassword => _rememberPassword;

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
        public void SaveSettings(SessionConfig config, bool rememberPassword, bool immediate = true)
        {
            if (config == null)
                return;

            _lastConfig = CloneConfig(config);
            _rememberPassword = rememberPassword;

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

            var server = new CollaborateServer(DispatchToMainThread)
            {
                CaptureSceneSnapshotProvider = SceneSnapshotManager.CaptureLoadedScenes,
                ScriptManifestProvider = () => _drafts.BuildHostManifest(),
                OnScriptCommitRequested = (senderId, req) =>
                {
                    _drafts.HandleCommitRequestOnHost(senderId, req);
                    return Task.CompletedTask;
                },
                OnScriptPullRequested = (senderId, req) =>
                {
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
            _drafts.Attach(server);
            SyncPeerVisuals();
            _cameraRenderer?.ResetLocalPoseBroadcast();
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
            _drafts.Attach(client);
            SyncPeerVisuals();
            _cameraRenderer?.ResetLocalPoseBroadcast();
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

            var res = MessageBox.Show(
                "Replace the dedicated server's stored scenes and scripts with your current local editor state and push it to all connected teammates?",
                "Reset Dedicated Server",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (res != DialogResult.Yes)
                return;

            var scenes = SceneSnapshotManager.CaptureLoadedScenes();
            var scripts = _drafts.BuildFullScriptFilesSnapshot();
            client.UploadSceneSnapshot(scenes, resetRoom: true);
            client.UploadScriptManifest(scripts, resetScripts: true);
            client.LogActivity("reset the dedicated server state from local Git checkout");
            Editor.Instance.UI.AddStatusMessage("Uploaded local scenes & scripts to reset Dedicated Server.");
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
                    _drafts?.HandleManifest(manifest);
                    break;

                case ScriptCommittedPacket committed:
                    _drafts?.HandleCommitted(committed);
                    break;

                case ScriptCommitConflictPacket conflict:
                    _drafts?.HandleConflict(conflict);
                    Editor.Instance.UI.AddStatusMessage($"Script conflict on {conflict.RelativePath} (Host rev {conflict.HostRevision})");
                    break;

                case ScriptPullResponsePacket pullResp:
                    _drafts?.HandlePullResponse(pullResp);
                    break;

                case ScriptDraftStatusPacket draftStatus:
                    _drafts?.HandleDraftStatus(draftStatus);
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
                        seedClient.UploadSceneSnapshot(scenes, resetRoom: false);
                        if (seedReq.IsInitialSeed && _drafts != null)
                        {
                            var scripts = _drafts.BuildFullScriptFilesSnapshot();
                            seedClient.UploadScriptManifest(scripts, resetScripts: true);
                        }
                        Editor.Instance.UI.AddStatusMessage(seedReq.IsInitialSeed
                            ? "Seeded empty Dedicated Server with local scenes & scripts."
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
                _lastConfig = CollaborateSettingsStore.Load(path, Globals.ProjectFolder, fallbackUser, out _rememberPassword);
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
                CollaborateSettingsStore.Save(path, Globals.ProjectFolder, _lastConfig, _rememberPassword);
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
