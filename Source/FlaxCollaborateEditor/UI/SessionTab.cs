using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Sync;
using FlaxEditor.GUI.Input;
using FlaxEditor.GUI.Tabs;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Tab for configuring connection settings, hosting or joining a session, and managing active session actions.
    /// </summary>
    public sealed class SessionTab : Tab
    {
        private static readonly Color GreenColor = new Color(0.45f, 0.9f, 0.5f, 1.0f);
        private static readonly Color AmberColor = new Color(1.0f, 0.78f, 0.3f, 1.0f);
        private static readonly Color RedColor = new Color(1.0f, 0.45f, 0.45f, 1.0f);

        private readonly ICollaborateUIHost _host;

        private readonly VerticalPanel _connectPanel;
        private readonly TextBox _usernameBox;
        private readonly ColorValueBox _colorBox;
        private readonly TextBox _hostIpBox;
        private readonly IntValueBox _portBox;
        private readonly TextBox _passwordBox;
        private readonly CheckBox _rememberPasswordBox;
        private readonly CheckBox _syncScriptDraftsBox;
        private readonly Button _hostButton;
        private readonly Button _joinButton;
        private readonly Label _statusLabel;
        private readonly Button _cancelReconnectButton;

        private readonly VerticalPanel _activePanel;
        private readonly Label _summaryLabel;
        private readonly Label _syncHealthLabel;
        private readonly Label _gitStatusLabel;
        private readonly HorizontalPanel _gitActionRow;
        private readonly Button _gitPullButton;
        private readonly Button _gitRefreshButton;
        private readonly HorizontalPanel _missingAssetsPanel;
        private readonly Label _missingAssetsLabel;
        private readonly Button _recheckAssetsButton;
        private readonly Button _resyncButton;
        private readonly Button _saveButton;
        private readonly Button _resetServerButton;
        private readonly Button _disconnectButton;
        private readonly VerticalPanel _publishGitPanel;
        private readonly TextBox _commitMessageBox;
        private readonly CheckBox _pushAfterCommitBox;
        private readonly Button _publishButton;
        private readonly Label _gitFeedbackLabel;

        private bool _isConnecting;
        private bool _wasReconnecting;
        private bool _hasUnsavedEdits;
        private bool _isGitBusy;
        private bool _hasExplicitGitFeedback;

        /// <summary>
        /// Initializes a new <see cref="SessionTab"/>.
        /// </summary>
        public SessionTab(ICollaborateUIHost host)
            : base("Session")
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            var scrollPanel = new Panel(ScrollBars.Vertical)
            {
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = Margin.Zero,
                Parent = this
            };

            var root = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(10, 10, 10, 10),
                Margin = new Margin(4),
                AutoSize = true,
                Spacing = 8,
                Parent = scrollPanel
            };

            var lastConfig = _host.LastConfig;

            // Connection form
            _connectPanel = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                AutoSize = true,
                Spacing = 6,
                Parent = root
            };

            _usernameBox = new TextBox
            {
                Text = !string.IsNullOrWhiteSpace(lastConfig?.Username) ? lastConfig.Username : Environment.UserName,
                WatermarkText = "Enter username",
                Height = 22
            };
            AddLabeledRow(_connectPanel, "Username", _usernameBox);

            _colorBox = new ColorValueBox
            {
                Value = lastConfig != null ? FlaxSerializationBridge.ToFlaxColor(lastConfig.Color) : new Color(0.25f, 0.65f, 1.0f, 1.0f),
                Height = 22
            };
            AddLabeledRow(_connectPanel, "Color", _colorBox);

            _hostIpBox = new TextBox
            {
                Text = lastConfig != null && !string.IsNullOrEmpty(lastConfig.Host) ? lastConfig.Host : "127.0.0.1",
                WatermarkText = "127.0.0.1",
                Height = 22
            };
            AddLabeledRow(_connectPanel, "Host IP", _hostIpBox);

            _portBox = new IntValueBox(lastConfig != null && lastConfig.Port > 0 ? lastConfig.Port : 25874, 0, 0, 120, 1, 65535)
            {
                Height = 22
            };
            AddLabeledRow(_connectPanel, "Port", _portBox);

            _passwordBox = new TextBox
            {
                Text = lastConfig?.Password ?? string.Empty,
                WatermarkText = "Optional",
                ObfuscateText = true,
                Height = 22
            };
            AddLabeledRow(_connectPanel, "Password", _passwordBox);

            var rememberRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 22,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 8,
                Parent = _connectPanel
            };

            _ = new Label
            {
                Text = string.Empty,
                Width = 85,
                Height = 22,
                Parent = rememberRow
            };

            _rememberPasswordBox = new CheckBox(0, 3, _host.RememberPassword, 16)
            {
                TooltipText = "Save the room password locally on this machine (outside the Git repository)",
                Parent = rememberRow
            };

            _ = new Label
            {
                Text = "Remember password",
                Width = 200,
                Height = 22,
                HorizontalAlignment = TextAlignment.Near,
                VerticalAlignment = TextAlignment.Center,
                TooltipText = "Save the room password locally on this machine (outside the Git repository)",
                Parent = rememberRow
            };

            var scriptSyncRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 22,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 8,
                Parent = _connectPanel
            };

            _ = new Label
            {
                Text = string.Empty,
                Width = 85,
                Height = 22,
                Parent = scriptSyncRow
            };

            _syncScriptDraftsBox = new CheckBox(0, 3, _host.SyncScriptDrafts, 16)
            {
                TooltipText = "When unchecked (recommended), C# scripts stay managed solely by Git instead of syncing via the Drafts tab",
                Parent = scriptSyncRow
            };

            _ = new Label
            {
                Text = "Sync script drafts (off = Git only)",
                Width = 240,
                Height = 22,
                HorizontalAlignment = TextAlignment.Near,
                VerticalAlignment = TextAlignment.Center,
                TooltipText = "When unchecked (recommended), C# scripts stay managed solely by Git instead of syncing via the Drafts tab",
                Parent = scriptSyncRow
            };

            _usernameBox.TextChanged += () => _hasUnsavedEdits = true;
            _usernameBox.EditEnd += () => SaveDraftSettings(immediate: true);
            _hostIpBox.TextChanged += () => _hasUnsavedEdits = true;
            _hostIpBox.EditEnd += () => SaveDraftSettings(immediate: true);
            _passwordBox.TextChanged += () => _hasUnsavedEdits = true;
            _passwordBox.EditEnd += () => SaveDraftSettings(immediate: true);
            _portBox.ValueChanged += () => _hasUnsavedEdits = true;
            _portBox.EditEnd += () => SaveDraftSettings(immediate: true);
            _portBox.SlidingEnd += () => SaveDraftSettings(immediate: true);
            _colorBox.ValueChanged += () => SaveDraftSettings(immediate: false);
            _rememberPasswordBox.StateChanged += _ => SaveDraftSettings(immediate: true);
            _syncScriptDraftsBox.StateChanged += _ => SaveDraftSettings(immediate: true);

            var actionRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 30,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 8,
                Margin = new Margin(0, 0, 4, 0),
                Parent = _connectPanel
            };

            _hostButton = new Button
            {
                Text = "Host Session",
                Width = 130,
                Height = 26,
                Parent = actionRow
            };
            _hostButton.Clicked += () => _ = ConnectAsync(isHost: true);

            _joinButton = new Button
            {
                Text = "Join Session",
                Width = 130,
                Height = 26,
                Parent = actionRow
            };
            _joinButton.Clicked += () => _ = ConnectAsync(isHost: false);

            _statusLabel = new Label
            {
                Text = string.Empty,
                Pivot = Float2.Zero,
                AutoHeight = true,
                Wrapping = TextWrapping.WrapWords,
                TextColor = Style.Current.ForegroundGrey,
                Parent = root
            };

            _cancelReconnectButton = new Button
            {
                Text = "Disconnect",
                Width = 120,
                Height = 26,
                TextColor = RedColor,
                Visible = false,
                Parent = root
            };
            _cancelReconnectButton.Clicked += () => _host.Disconnect();

            // Active session controls
            _activePanel = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                AutoSize = true,
                Spacing = 6,
                Visible = false,
                Parent = root
            };

            _summaryLabel = new Label
            {
                Text = string.Empty,
                Pivot = Float2.Zero,
                AutoHeight = true,
                Wrapping = TextWrapping.WrapWords,
                Parent = _activePanel
            };

            _syncHealthLabel = new Label
            {
                Text = "Sync: Checking...",
                Pivot = Float2.Zero,
                AutoHeight = true,
                Wrapping = TextWrapping.WrapWords,
                TextColor = Style.Current.ForegroundGrey,
                Parent = _activePanel
            };

            _gitStatusLabel = new Label
            {
                Text = string.Empty,
                Pivot = Float2.Zero,
                AutoHeight = true,
                Wrapping = TextWrapping.WrapWords,
                TextColor = Style.Current.ForegroundGrey,
                Visible = false,
                Parent = _activePanel
            };

            _gitActionRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 26,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 6,
                Visible = false,
                Parent = _activePanel
            };

            _gitPullButton = new Button
            {
                Text = "Git Pull",
                Width = 75,
                Height = 24,
                TooltipText = "Run git pull --ff-only (prompts before discarding any local disk edits to open scenes)",
                Visible = false,
                Parent = _gitActionRow
            };
            _gitPullButton.Clicked += () => _ = PullFromGitAsync();

            _gitRefreshButton = new Button
            {
                Text = "Refresh Git",
                Width = 85,
                Height = 24,
                TooltipText = "Re-check local Git branch/commit against the server",
                Parent = _gitActionRow
            };
            _gitRefreshButton.Clicked += () => _ = RefreshGitAsync();

            _missingAssetsPanel = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 28,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 8,
                Visible = false,
                Parent = _activePanel
            };

            _missingAssetsLabel = new Label
            {
                Text = string.Empty,
                Width = 280,
                Height = 24,
                HorizontalAlignment = TextAlignment.Near,
                VerticalAlignment = TextAlignment.Center,
                TextColor = AmberColor,
                Parent = _missingAssetsPanel
            };

            _recheckAssetsButton = new Button
            {
                Text = "Recheck",
                Width = 80,
                Height = 24,
                Parent = _missingAssetsPanel
            };
            _recheckAssetsButton.Clicked += () => _host.RecheckMissingAssets();

            var activeActions = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 30,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 8,
                Parent = _activePanel
            };

            _resyncButton = new Button
            {
                Text = "Resync Scene from Host",
                Width = 165,
                Height = 26,
                TooltipText = "Discard local scene divergence and request a full snapshot from the host",
                Parent = activeActions
            };
            _resyncButton.Clicked += () => _host.RequestResync();

            _saveButton = new Button
            {
                Text = "Save All Scenes",
                Width = 120,
                Height = 26,
                Parent = activeActions
            };
            _saveButton.Clicked += () => _host.RequestSave();

            _resetServerButton = new Button
            {
                Text = "Reset Server",
                Width = 105,
                Height = 26,
                TooltipText = "Replace the dedicated server's stored scenes and scripts with your current local editor state",
                Visible = false,
                Parent = activeActions
            };
            _resetServerButton.Clicked += () => _host.ResetDedicatedServerFromLocal();

            _disconnectButton = new Button
            {
                Text = "Disconnect",
                Width = 100,
                Height = 26,
                TextColor = new Color(1.0f, 0.45f, 0.45f, 1.0f),
                Parent = activeActions
            };
            _disconnectButton.Clicked += () => _host.Disconnect();

            _publishGitPanel = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                AutoSize = true,
                Spacing = 4,
                Visible = false,
                Parent = _activePanel
            };

            var publishRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 28,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 6,
                Parent = _publishGitPanel
            };

            _commitMessageBox = new TextBox
            {
                Width = 215,
                Height = 24,
                WatermarkText = "Scene commit message...",
                Parent = publishRow
            };

            _pushAfterCommitBox = new CheckBox(0, 4, _host.PushAfterPublish, 16)
            {
                TooltipText = "Run git push automatically after committing the scene",
                Parent = publishRow
            };
            _pushAfterCommitBox.StateChanged += _ => SaveDraftSettings(immediate: true);

            _ = new Label
            {
                Text = "Push",
                Width = 34,
                Height = 24,
                HorizontalAlignment = TextAlignment.Near,
                VerticalAlignment = TextAlignment.Center,
                Parent = publishRow
            };

            _publishButton = new Button
            {
                Text = "Publish Scene",
                Width = 105,
                Height = 24,
                TooltipText = "Save open scenes, commit only scene files to Git, optionally push, and update the server base",
                Parent = publishRow
            };
            _publishButton.Clicked += () => _ = PublishSceneAsync();

            _gitFeedbackLabel = new Label
            {
                Text = string.Empty,
                Pivot = Float2.Zero,
                AutoHeight = true,
                Wrapping = TextWrapping.WrapWords,
                TextColor = Style.Current.ForegroundGrey,
                Visible = false,
                Parent = _publishGitPanel
            };

            Refresh();
        }

        /// <summary>
        /// Refreshes the visibility and state of connection and active session controls.
        /// </summary>
        public void Refresh()
        {
            var connected = _host.IsConnected && _host.Session != null;
            var reconnecting = !connected && _host.IsReconnecting;

            _connectPanel.Visible = !connected;
            _connectPanel.Enabled = !reconnecting;
            _activePanel.Visible = connected;

            var canInteract = !_isConnecting && !connected && !reconnecting;
            _hostButton.Enabled = canInteract;
            _joinButton.Enabled = canInteract;
            _cancelReconnectButton.Visible = reconnecting;

            if (reconnecting)
            {
                _wasReconnecting = true;
                _statusLabel.TextColor = AmberColor;
                _statusLabel.Text = $"Connection lost — reconnecting (attempt {_host.ReconnectAttempt}/5)...";
                return;
            }

            if (_wasReconnecting)
            {
                _wasReconnecting = false;
                if (connected)
                {
                    _statusLabel.Text = string.Empty;
                }
                else
                {
                    _statusLabel.TextColor = Style.Current.ForegroundGrey;
                    _statusLabel.Text = "Disconnected.";
                }
            }

            if (!connected)
                return;

            var session = _host.Session;
            var config = _host.LastConfig;
            var hostIp = config != null && !string.IsNullOrEmpty(config.Host) ? config.Host : "127.0.0.1";
            var port = config?.Port ?? _portBox.Value;
            var userCount = session.GetUsersSnapshot().Count;

            if (_host.IsHosting)
            {
                _summaryLabel.Text = $"Hosting session on port {port} | {userCount} collaborator(s) online";
                _saveButton.Text = "Save All Scenes";
                _saveButton.TooltipText = "Save all open scenes on the host";
            }
            else if (_host.IsConnectedToDedicatedServer)
            {
                _summaryLabel.Text = $"Connected to Dedicated Server {hostIp}:{port} | {userCount} collaborator(s) online | Ping: {session.LocalPingMs} ms";
                _saveButton.Text = "Save Local (Git)";
                _saveButton.TooltipText = "Save synced scenes to your local disk (only one person should commit & push)";
            }
            else
            {
                _summaryLabel.Text = $"Connected to {hostIp}:{port} | {userCount} collaborator(s) online | Ping: {session.LocalPingMs} ms";
                _saveButton.Text = "Save All Scenes";
                _saveButton.TooltipText = "Request the host to save all open scenes";
            }

            if (session.IsInSync == true)
            {
                _syncHealthLabel.Text = "Sync: In Sync";
                _syncHealthLabel.TextColor = GreenColor;
            }
            else if (session.IsInSync == false)
            {
                _syncHealthLabel.Text = "Sync: Drift detected — click Resync";
                _syncHealthLabel.TextColor = AmberColor;
            }
            else
            {
                _syncHealthLabel.Text = "Sync: Checking...";
                _syncHealthLabel.TextColor = Style.Current.ForegroundGrey;
            }

            int missingCount = _host.MissingAssets?.Count ?? 0;
            _missingAssetsPanel.Visible = missingCount > 0;
            if (missingCount > 0)
            {
                _missingAssetsLabel.Text = $"Missing {missingCount} local asset(s) — run git pull";
                var details = _host.MissingAssetDetails;
                if (details != null && details.Count > 0)
                {
                    int maxShown = Math.Min(details.Count, 15);
                    var lines = new List<string>(maxShown + 1);
                    for (int i = 0; i < maxShown; i++)
                        lines.Add(details[i]);
                    if (details.Count > maxShown)
                        lines.Add($"...and {details.Count - maxShown} more (see Output Log)");
                    _missingAssetsLabel.TooltipText = string.Join("\n", lines);
                }
                else
                {
                    _missingAssetsLabel.TooltipText = string.Empty;
                }
            }
            else
            {
                _missingAssetsLabel.TooltipText = string.Empty;
            }

            _resyncButton.Visible = !_host.IsHosting;
            _resetServerButton.Visible = _host.IsConnectedToDedicatedServer;

            string gitText = _host.GitStatusText;
            _gitStatusLabel.Visible = !string.IsNullOrEmpty(gitText);
            if (_gitStatusLabel.Visible)
            {
                _gitStatusLabel.Text = gitText;
                if (_host.IsGitWarning)
                    _gitStatusLabel.TextColor = AmberColor;
                else if (gitText.Contains("(in sync)", StringComparison.Ordinal))
                    _gitStatusLabel.TextColor = GreenColor;
                else
                    _gitStatusLabel.TextColor = Style.Current.ForegroundGrey;
            }

            bool isGitRepo = _host.IsGitRepo;
            _gitActionRow.Visible = isGitRepo;
            _gitPullButton.Visible = isGitRepo && _host.CanGitPull;
            _gitPullButton.Enabled = !_isGitBusy;
            _gitRefreshButton.Visible = isGitRepo;
            _gitRefreshButton.Enabled = !_isGitBusy;

            _publishGitPanel.Visible = isGitRepo && (_host.IsHosting || _host.IsConnectedToDedicatedServer);
            _publishButton.Enabled = !_isGitBusy;

            if (!_isGitBusy && !_hasExplicitGitFeedback)
            {
                string notice = _host.LastGitNotice;
                if (!string.IsNullOrEmpty(notice))
                {
                    _gitFeedbackLabel.TextColor = AmberColor;
                    _gitFeedbackLabel.Text = notice;
                    _gitFeedbackLabel.Visible = true;
                }
                else
                {
                    _gitFeedbackLabel.Visible = false;
                }
            }
        }

        /// <summary>
        /// Flushes any uncommitted connection form edits to disk.
        /// </summary>
        public void FlushSettings()
        {
            if (_hasUnsavedEdits)
                SaveDraftSettings(immediate: true);
        }

        private void SaveDraftSettings(bool immediate)
        {
            _hasUnsavedEdits = false;
            bool push = _pushAfterCommitBox != null ? _pushAfterCommitBox.Checked : _host.PushAfterPublish;
            _host.SaveSettings(BuildConfig(), _rememberPasswordBox.Checked, _syncScriptDraftsBox.Checked, push, immediate);
        }

        private async Task PublishSceneAsync()
        {
            if (_isGitBusy)
                return;

            _isGitBusy = true;
            _hasExplicitGitFeedback = true;
            _gitFeedbackLabel.TextColor = Style.Current.ForegroundGrey;
            _gitFeedbackLabel.Text = _pushAfterCommitBox.Checked ? "Publishing & pushing scene..." : "Committing scene...";
            _gitFeedbackLabel.Visible = true;
            Refresh();

            try
            {
                var (ok, message) = await _host.PublishSceneToGitAsync(_commitMessageBox.Text, _pushAfterCommitBox.Checked);
                _gitFeedbackLabel.TextColor = ok ? GreenColor : RedColor;
                _gitFeedbackLabel.Text = message ?? string.Empty;
                _gitFeedbackLabel.Visible = !string.IsNullOrEmpty(_gitFeedbackLabel.Text);
                if (ok)
                    _commitMessageBox.Text = string.Empty;
            }
            catch (Exception ex)
            {
                _gitFeedbackLabel.TextColor = RedColor;
                _gitFeedbackLabel.Text = ex.Message;
                _gitFeedbackLabel.Visible = true;
            }
            finally
            {
                _isGitBusy = false;
                Refresh();
            }
        }

        private async Task PullFromGitAsync()
        {
            if (_isGitBusy)
                return;

            _isGitBusy = true;
            _hasExplicitGitFeedback = true;
            _gitFeedbackLabel.TextColor = Style.Current.ForegroundGrey;
            _gitFeedbackLabel.Text = "Running git pull --ff-only...";
            _gitFeedbackLabel.Visible = true;
            Refresh();

            try
            {
                var (ok, message) = await _host.PullFromGitAsync();
                _gitFeedbackLabel.TextColor = ok ? GreenColor : RedColor;
                _gitFeedbackLabel.Text = message ?? string.Empty;
                _gitFeedbackLabel.Visible = !string.IsNullOrEmpty(_gitFeedbackLabel.Text);
            }
            catch (Exception ex)
            {
                _gitFeedbackLabel.TextColor = RedColor;
                _gitFeedbackLabel.Text = ex.Message;
                _gitFeedbackLabel.Visible = true;
            }
            finally
            {
                _isGitBusy = false;
                Refresh();
            }
        }

        private async Task RefreshGitAsync()
        {
            if (_isGitBusy)
                return;

            _isGitBusy = true;
            Refresh();
            try
            {
                await _host.RefreshGitStatusAsync();
            }
            finally
            {
                _isGitBusy = false;
                Refresh();
            }
        }

        private SessionConfig BuildConfig()
        {
            var username = string.IsNullOrWhiteSpace(_usernameBox.Text)
                ? Environment.UserName
                : _usernameBox.Text.Trim();

            var hostIp = string.IsNullOrWhiteSpace(_hostIpBox.Text)
                ? "127.0.0.1"
                : _hostIpBox.Text.Trim();

            return new SessionConfig
            {
                Username = username,
                Color = FlaxSerializationBridge.ToNet(_colorBox.Value),
                Host = hostIp,
                Port = Mathf.Clamp(_portBox.Value, 1, 65535),
                Password = _passwordBox.Text ?? string.Empty
            };
        }

        private async Task ConnectAsync(bool isHost)
        {
            if (_isConnecting || _host.IsConnected)
                return;

            _isConnecting = true;
            _hostButton.Enabled = false;
            _joinButton.Enabled = false;
            _statusLabel.TextColor = Style.Current.ForegroundGrey;
            _statusLabel.Text = isHost ? "Starting host..." : "Connecting to host...";

            try
            {
                var config = BuildConfig();
                _hasUnsavedEdits = false;
                _host.SaveSettings(config, _rememberPasswordBox.Checked, _syncScriptDraftsBox.Checked, _pushAfterCommitBox.Checked, immediate: true);
                var result = isHost
                    ? await _host.StartHostAsync(config)
                    : await _host.JoinAsync(config);

                if (!result.ok)
                {
                    _statusLabel.TextColor = new Color(1.0f, 0.45f, 0.45f, 1.0f);
                    _statusLabel.Text = string.IsNullOrEmpty(result.error) ? "Connection failed." : result.error;
                }
                else
                {
                    _statusLabel.Text = string.Empty;
                }
            }
            catch (Exception ex)
            {
                _statusLabel.TextColor = new Color(1.0f, 0.45f, 0.45f, 1.0f);
                _statusLabel.Text = ex.Message;
            }
            finally
            {
                _isConnecting = false;
                Refresh();
            }
        }

        private static void AddLabeledRow(VerticalPanel parent, string labelText, Control inputControl)
        {
            var row = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 28,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 8,
                Parent = parent
            };

            var label = new Label
            {
                Text = labelText,
                Width = 85,
                Height = 22,
                HorizontalAlignment = TextAlignment.Near,
                VerticalAlignment = TextAlignment.Center,
                Parent = row
            };

            inputControl.Width = 260;
            inputControl.Parent = row;
        }
    }
}
