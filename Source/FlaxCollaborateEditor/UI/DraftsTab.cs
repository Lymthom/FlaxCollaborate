using System;
using System.IO;
using System.Threading.Tasks;
using FlaxCollaborate.Protocol;
using FlaxCollaborate.Sync;
using FlaxEditor.GUI.Tabs;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Roblox Team Create-style Drafts &amp; Commit tab for managing local script changes and remote conflicts.
    /// </summary>
    public sealed class DraftsTab : Tab
    {
        private readonly ICollaborateUIHost _host;
        private readonly Button _refreshButton;
        private readonly Button _commitAllButton;
        private readonly Button _pullAllButton;
        private readonly Label _statusLabel;
        private readonly VerticalPanel _listPanel;
        private readonly Label _emptyLabel;
        private bool _isBusy;

        /// <summary>
        /// Initializes a new <see cref="DraftsTab"/>.
        /// </summary>
        public DraftsTab(ICollaborateUIHost host)
            : base("Drafts")
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            var toolbar = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(6, 6, 6, 28),
                Height = 28,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 6,
                Parent = this
            };

            _refreshButton = new Button
            {
                Text = "Refresh",
                Width = 75,
                Height = 24,
                Parent = toolbar
            };
            _refreshButton.Clicked += () =>
            {
                _host.Drafts?.Refresh();
                Refresh();
            };

            _commitAllButton = new Button
            {
                Text = "Commit All",
                Width = 90,
                Height = 24,
                Parent = toolbar
            };
            _commitAllButton.Clicked += () => _ = RunActionAsync(async () =>
            {
                if (_host.Drafts != null)
                    await _host.Drafts.CommitAllAsync();
            });

            _pullAllButton = new Button
            {
                Text = "Pull All",
                Width = 80,
                Height = 24,
                Parent = toolbar
            };
            _pullAllButton.Clicked += () => _ = RunActionAsync(async () =>
            {
                if (_host.Drafts != null)
                    await _host.Drafts.PullAllAsync();
            });

            _statusLabel = new Label
            {
                Text = string.Empty,
                Width = 180,
                Height = 24,
                VerticalAlignment = TextAlignment.Center,
                TextColor = Style.Current.ForegroundGrey,
                Parent = toolbar
            };

            var scrollPanel = new Panel(ScrollBars.Vertical)
            {
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = new Margin(0, 0, 36, 0),
                Parent = this
            };

            _listPanel = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(6, 6, 4, 6),
                AutoSize = true,
                Spacing = 4,
                Parent = scrollPanel
            };

            _emptyLabel = new Label
            {
                Text = "No pending script drafts.",
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(10, 10, 44, 0),
                Height = 22,
                HorizontalAlignment = TextAlignment.Near,
                TextColor = Style.Current.ForegroundGrey,
                Parent = this
            };

            Refresh();
        }

        /// <summary>
        /// Rebuilds the script drafts list from <see cref="ICollaborateUIHost.Drafts"/>.
        /// </summary>
        public void Refresh()
        {
            _listPanel.DisposeChildren();

            var drafts = _host.Drafts;
            var connected = _host.IsConnected;

            if (!_host.SyncScriptDrafts)
            {
                _refreshButton.Enabled = false;
                _commitAllButton.Enabled = false;
                _pullAllButton.Enabled = false;
                _emptyLabel.Wrapping = TextWrapping.WrapWords;
                _emptyLabel.AutoHeight = true;
                _emptyLabel.Text = "Script draft sync is off — C# scripts stay managed by your normal Git workflow.\nTo share drafts live, disconnect and enable 'Sync script drafts' in the Session tab.";
                _emptyLabel.Visible = true;
                return;
            }

            _refreshButton.Enabled = !_isBusy && drafts != null;
            _commitAllButton.Enabled = !_isBusy && connected && drafts != null;
            _pullAllButton.Enabled = !_isBusy && connected && drafts != null;

            if (drafts == null || drafts.Drafts == null || drafts.Drafts.Count == 0)
            {
                _emptyLabel.Text = connected ? "No pending script drafts." : "Connect to a session to sync script drafts.";
                _emptyLabel.Visible = true;
                return;
            }

            _emptyLabel.Visible = false;
            foreach (var item in drafts.Drafts)
                BuildDraftRow(drafts, item, connected);
        }

        private void BuildDraftRow(ScriptDraftManager drafts, ScriptDraftItem item, bool connected)
        {
            var container = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                AutoSize = true,
                Spacing = 3,
                Margin = new Margin(6, 6, 4, 4),
                BackgroundColor = Style.Current.BackgroundNormal,
                Parent = _listPanel
            };

            var topRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 28,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 6,
                Parent = container
            };

            var fileName = Path.GetFileName(item.RelativePath);
            var pathLabel = new Label
            {
                Text = string.IsNullOrEmpty(fileName) ? item.RelativePath : fileName,
                TooltipText = item.RelativePath,
                Width = 170,
                Height = 22,
                HorizontalAlignment = TextAlignment.Near,
                VerticalAlignment = TextAlignment.Center,
                Parent = topRow
            };

            var stateLabel = new Label
            {
                Text = item.State.ToString(),
                Width = 75,
                Height = 22,
                HorizontalAlignment = TextAlignment.Center,
                VerticalAlignment = TextAlignment.Center,
                TextColor = GetStateColor(item.State),
                Parent = topRow
            };

            if (item.ActiveEditors != null && item.ActiveEditors.Count > 0)
            {
                var editorsLabel = new Label
                {
                    Text = $"Editing: {string.Join(", ", item.ActiveEditors)}",
                    Width = 160,
                    Height = 22,
                    VerticalAlignment = TextAlignment.Center,
                    TextColor = Style.Current.ForegroundGrey,
                    Parent = topRow
                };
            }

            var actionsRow = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 28,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 6,
                Parent = container
            };

            var path = item.RelativePath;
            var canCommit = item.State == ScriptDraftState.Modified || item.State == ScriptDraftState.Added || item.State == ScriptDraftState.Deleted;
            var canPull = item.State == ScriptDraftState.Outdated || item.State == ScriptDraftState.Conflict;
            var canForceCommit = item.State == ScriptDraftState.Conflict;
            var canDiscard = item.State != ScriptDraftState.Synced;

            if (canCommit)
            {
                var commitBtn = new Button
                {
                    Text = "Commit",
                    Width = 70,
                    Height = 22,
                    Enabled = !_isBusy && connected,
                    Parent = actionsRow
                };
                commitBtn.Clicked += () => _ = RunActionAsync(() => drafts.CommitAsync(path));
            }

            if (canPull)
            {
                var pullBtn = new Button
                {
                    Text = "Pull",
                    Width = 60,
                    Height = 22,
                    Enabled = !_isBusy && connected,
                    Parent = actionsRow
                };
                pullBtn.Clicked += () => _ = RunActionAsync(() => drafts.PullAsync(path));
            }

            if (canForceCommit)
            {
                var forceBtn = new Button
                {
                    Text = "Force Commit",
                    Width = 95,
                    Height = 22,
                    TextColor = new Color(1.0f, 0.7f, 0.3f, 1.0f),
                    Enabled = !_isBusy && connected,
                    Parent = actionsRow
                };
                forceBtn.Clicked += () => _ = RunActionAsync(() => drafts.ForceCommitAsync(path));
            }

            if (canDiscard)
            {
                var discardBtn = new Button
                {
                    Text = "Discard",
                    Width = 65,
                    Height = 22,
                    TextColor = new Color(1.0f, 0.45f, 0.45f, 1.0f),
                    Enabled = !_isBusy,
                    Parent = actionsRow
                };
                discardBtn.Clicked += () =>
                {
                    drafts.Discard(path);
                    Refresh();
                };
            }
        }

        private async Task RunActionAsync(Func<Task> action)
        {
            if (_isBusy)
                return;

            _isBusy = true;
            _statusLabel.TextColor = Style.Current.ForegroundGrey;
            _statusLabel.Text = "Syncing...";
            Refresh();

            try
            {
                await action();
                _statusLabel.Text = string.Empty;
            }
            catch (Exception ex)
            {
                _statusLabel.TextColor = new Color(1.0f, 0.45f, 0.45f, 1.0f);
                _statusLabel.Text = ex.Message;
            }
            finally
            {
                _isBusy = false;
                Refresh();
            }
        }

        private static Color GetStateColor(ScriptDraftState state)
        {
            switch (state)
            {
                case ScriptDraftState.Modified:
                    return new Color(0.45f, 0.78f, 1.0f, 1.0f);
                case ScriptDraftState.Added:
                    return new Color(0.45f, 0.9f, 0.5f, 1.0f);
                case ScriptDraftState.Deleted:
                    return new Color(1.0f, 0.45f, 0.45f, 1.0f);
                case ScriptDraftState.Outdated:
                    return new Color(1.0f, 0.8f, 0.35f, 1.0f);
                case ScriptDraftState.Conflict:
                    return new Color(1.0f, 0.35f, 0.35f, 1.0f);
                default:
                    return Style.Current.ForegroundGrey;
            }
        }
    }
}
