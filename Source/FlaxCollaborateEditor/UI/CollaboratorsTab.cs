using System;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;
using FlaxCollaborate.Sync;
using FlaxEditor.GUI.Tabs;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Tab displaying connected collaborators, their activity status, selection count, and camera/host actions.
    /// </summary>
    public sealed class CollaboratorsTab : Tab
    {
        private readonly ICollaborateUIHost _host;
        private readonly VerticalPanel _listPanel;
        private readonly Label _emptyLabel;

        /// <summary>
        /// Initializes a new <see cref="CollaboratorsTab"/>.
        /// </summary>
        public CollaboratorsTab(ICollaborateUIHost host)
            : base("Collaborators")
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            var scrollPanel = new Panel(ScrollBars.Vertical)
            {
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = Margin.Zero,
                Parent = this
            };

            _listPanel = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(6, 6, 6, 6),
                AutoSize = true,
                Spacing = 4,
                Parent = scrollPanel
            };

            _emptyLabel = new Label
            {
                Text = "Not connected to a session.",
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(10, 10, 12, 0),
                Height = 22,
                TextColor = Style.Current.ForegroundGrey,
                Parent = this
            };

            Refresh();
        }

        /// <summary>
        /// Rebuilds the collaborator list from the active session.
        /// </summary>
        public void Refresh()
        {
            _listPanel.DisposeChildren();

            var session = _host.Session;
            var users = session?.GetUsersSnapshot();
            if (!_host.IsConnected || session == null || users == null || users.Count == 0)
            {
                _emptyLabel.Visible = true;
                return;
            }

            _emptyLabel.Visible = false;
            var followingId = _host.CameraFollow?.FollowingUserId;
            var localUserId = session.LocalUser?.Id ?? -1;

            foreach (var user in users)
            {
                var isLocal = user.Id == localUserId;
                var isFollowing = followingId.HasValue && followingId.Value == user.Id;
                BuildUserRow(session, user, isLocal, isFollowing);
            }
        }

        private void BuildUserRow(ICollaborateSession session, CollaboratorInfo user, bool isLocal, bool isFollowing)
        {
            var row = new HorizontalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Height = 30,
                AutoSize = false,
                ControlChildSize = false,
                Spacing = 6,
                Margin = new Margin(4, 4, 3, 3),
                BackgroundColor = Style.Current.BackgroundNormal,
                Parent = _listPanel
            };

            // Color swatch
            var swatch = new Panel
            {
                Width = 14,
                Height = 14,
                LocalY = 4,
                BackgroundColor = FlaxSerializationBridge.ToFlaxColor(user.Color),
                Parent = row
            };

            // Username + (Host)/(You) tags
            var tag = string.Empty;
            if (user.IsHost)
                tag += " (Host)";
            if (isLocal)
                tag += " (You)";

            var nameLabel = new Label
            {
                Text = $"{user.Name}{tag}",
                Width = 145,
                Height = 22,
                VerticalAlignment = TextAlignment.Center,
                Parent = row
            };

            // Status badge
            var statusLabel = new Label
            {
                Text = user.Status.ToString(),
                Width = 58,
                Height = 22,
                HorizontalAlignment = TextAlignment.Center,
                VerticalAlignment = TextAlignment.Center,
                TextColor = GetStatusColor(user.Status),
                Parent = row
            };

            // Selection count
            var selCount = user.Selection?.Count ?? 0;
            var selLabel = new Label
            {
                Text = $"{selCount} sel",
                Width = 48,
                Height = 22,
                HorizontalAlignment = TextAlignment.Center,
                VerticalAlignment = TextAlignment.Center,
                TextColor = Style.Current.ForegroundGrey,
                Parent = row
            };

            if (isLocal)
                return;

            var userId = user.Id;

            var teleportBtn = new Button
            {
                Text = "Teleport",
                Width = 65,
                Height = 22,
                TooltipText = $"Move editor camera to {user.Name}",
                Parent = row
            };
            teleportBtn.Clicked += () => _host.CameraFollow?.TeleportToUser(userId);

            var followBtn = new Button
            {
                Text = isFollowing ? "Unfollow" : "Follow",
                Width = 65,
                Height = 22,
                TooltipText = isFollowing ? "Stop following camera" : $"Follow {user.Name}'s camera",
                Parent = row
            };
            followBtn.Clicked += () =>
            {
                if (_host.CameraFollow == null)
                    return;
                if (isFollowing)
                    _host.CameraFollow.StopFollowing();
                else
                    _host.CameraFollow.StartFollowing(userId);
                Refresh();
            };

            if (_host.IsHosting && !user.IsHost)
            {
                var kickBtn = new Button
                {
                    Text = "Kick",
                    Width = 50,
                    Height = 22,
                    TextColor = new Color(1.0f, 0.45f, 0.45f, 1.0f),
                    TooltipText = $"Disconnect {user.Name}",
                    Parent = row
                };
                kickBtn.Clicked += () => session.KickUser(userId);
            }
        }

        private static Color GetStatusColor(UserActivityStatus status)
        {
            switch (status)
            {
                case UserActivityStatus.Editing:
                    return new Color(0.45f, 0.9f, 0.5f, 1.0f);
                case UserActivityStatus.Playing:
                    return new Color(1.0f, 0.8f, 0.35f, 1.0f);
                default:
                    return Style.Current.ForegroundGrey;
            }
        }
    }
}
