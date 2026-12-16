using System;
using FlaxEditor;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Clickable status bar button displaying Team Create connection status, user count, and ping tooltip.
    /// </summary>
    public sealed class StatusBarIndicator : IDisposable
    {
        private readonly ICollaborateUIHost _host;
        private Button _button;
        private bool _disposed;

        /// <summary>
        /// Initializes a new <see cref="StatusBarIndicator"/> and attaches it to the editor status bar.
        /// </summary>
        public StatusBarIndicator(ICollaborateUIHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            var statusBar = Editor.Instance?.UI?.StatusBar;
            if (statusBar == null)
                return;

            _button = new Button
            {
                AnchorPreset = AnchorPresets.MiddleRight,
                Offsets = new Margin(-176, 160, -10, 20),
                Text = "Team Create: Offline",
                TooltipText = "Click to open Team Create",
                Parent = statusBar
            };
            _button.Clicked += OnButtonClicked;
            Refresh();
        }

        private static readonly Color GreenColor = new Color(0.45f, 0.9f, 0.5f, 1.0f);
        private static readonly Color AmberColor = new Color(1.0f, 0.78f, 0.3f, 1.0f);

        /// <summary>
        /// Updates the status bar label, color, and tooltip from the current session state.
        /// </summary>
        public void Refresh()
        {
            if (_disposed || _button == null)
                return;

            if (_host.IsReconnecting)
            {
                _button.Text = "Team Create: Reconnecting...";
                _button.TooltipText = $"Connection lost. Reconnecting (attempt {_host.ReconnectAttempt}/5)... Click to open Team Create.";
                _button.TextColor = AmberColor;
                return;
            }

            if (!_host.IsConnected || _host.Session == null)
            {
                _button.Text = "Team Create: Offline";
                _button.TooltipText = "Not connected. Click to open Team Create.";
                _button.TextColor = Style.Current.ForegroundGrey;
                return;
            }

            var session = _host.Session;
            var count = session.GetUsersSnapshot().Count;
            var config = _host.LastConfig;
            var hostName = config != null && !string.IsNullOrEmpty(config.Host) ? config.Host : "localhost";
            var port = config?.Port ?? 0;
            var ping = session.LocalPingMs;

            string syncStatus = session.IsInSync == true
                ? "In Sync"
                : session.IsInSync == false
                    ? "Drift detected"
                    : "Checking...";

            if (session.IsInSync == false)
            {
                _button.Text = "Team Create: Drift!";
                _button.TextColor = AmberColor;
            }
            else
            {
                if (_host.IsHosting)
                    _button.Text = $"Team Create: Host ({count})";
                else if (_host.IsConnectedToDedicatedServer)
                    _button.Text = $"Team Create: Server ({count})";
                else
                    _button.Text = $"Team Create: {count} online";

                _button.TextColor = GreenColor;
            }

            string baseTooltip = _host.IsHosting
                ? $"Hosting on port {port} | {count} user(s) connected"
                : _host.IsConnectedToDedicatedServer
                    ? $"Dedicated Server {hostName}:{port} | {count} user(s) | Ping: {ping} ms"
                    : $"Connected to {hostName}:{port} | {count} user(s) | Ping: {ping} ms";

            _button.TooltipText = $"{baseTooltip} | Sync: {syncStatus}";
        }

        private void OnButtonClicked()
        {
            _host.OpenCollaborateWindow();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_button != null)
            {
                _button.Clicked -= OnButtonClicked;
                _button.Dispose();
                _button = null;
            }
        }
    }
}
