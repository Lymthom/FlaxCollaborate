using System;
using System.Collections.Generic;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Sync;
using FlaxEditor.GUI.Tabs;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Tab displaying a filterable, auto-scrolling feed of collaborator chat messages and scene/script activity.
    /// </summary>
    public sealed class ChatActivityTab : Tab
    {
        private enum FeedFilter
        {
            All,
            Chat,
            Activity
        }

        private sealed class ChatInputTextBox : TextBox
        {
            public event Action SubmitRequested;

            public override bool OnKeyDown(KeyboardKeys key)
            {
                if (key == KeyboardKeys.Return)
                {
                    SubmitRequested?.Invoke();
                    return true;
                }
                return base.OnKeyDown(key);
            }
        }

        private readonly ICollaborateUIHost _host;
        private readonly Button _allButton;
        private readonly Button _chatButton;
        private readonly Button _activityButton;
        private readonly Panel _scrollPanel;
        private readonly VerticalPanel _feedList;
        private readonly ChatInputTextBox _chatInput;
        private readonly Button _sendButton;

        private FeedFilter _filter = FeedFilter.All;

        /// <summary>
        /// Initializes a new <see cref="ChatActivityTab"/>.
        /// </summary>
        public ChatActivityTab(ICollaborateUIHost host)
            : base("Chat & Activity")
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            // Filter bar
            var filterBar = new HorizontalPanel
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

            _allButton = CreateFilterButton(filterBar, "All", FeedFilter.All);
            _chatButton = CreateFilterButton(filterBar, "Chat", FeedFilter.Chat);
            _activityButton = CreateFilterButton(filterBar, "Activity", FeedFilter.Activity);

            // Scrollable feed
            _scrollPanel = new Panel(ScrollBars.Vertical)
            {
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = new Margin(0, 0, 36, 38),
                Parent = this
            };

            _feedList = new VerticalPanel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchTop,
                Pivot = Float2.Zero,
                Offsets = new Margin(6, 6, 4, 4),
                AutoSize = true,
                Spacing = 4,
                Parent = _scrollPanel
            };

            // Bottom chat input bar
            var inputBar = new Panel
            {
                AnchorPreset = AnchorPresets.HorizontalStretchBottom,
                Offsets = new Margin(6, 6, -32, 26),
                Parent = this
            };

            _chatInput = new ChatInputTextBox
            {
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = new Margin(0, 72, 0, 0),
                WatermarkText = "Type a message and press Enter...",
                Parent = inputBar
            };
            _chatInput.SubmitRequested += SendChat;

            _sendButton = new Button
            {
                AnchorPreset = AnchorPresets.TopRight,
                Offsets = new Margin(-66, 66, 0, 26),
                Text = "Send",
                Parent = inputBar
            };
            _sendButton.Clicked += SendChat;

            UpdateFilterButtons();
            Refresh();
        }

        /// <summary>
        /// Rebuilds the feed entries and scrolls to the newest entry.
        /// </summary>
        public void Refresh()
        {
            _feedList.DisposeChildren();

            var session = _host.Session;
            var connected = _host.IsConnected && session != null;

            _chatInput.Enabled = connected;
            _sendButton.Enabled = connected;

            if (!connected)
            {
                AddFeedLine("Connect to a session to view chat and activity.", Style.Current.ForegroundGrey);
                return;
            }

            var entries = BuildSortedFeed(session);
            if (entries.Count == 0)
            {
                AddFeedLine("No messages or activity yet.", Style.Current.ForegroundGrey);
                return;
            }

            Control lastControl = null;
            foreach (var entry in entries)
                lastControl = AddFeedLine(entry.Text, entry.Color);

            if (lastControl != null)
                _scrollPanel.ScrollViewTo(lastControl, true);
        }

        private Button CreateFilterButton(HorizontalPanel parent, string text, FeedFilter filter)
        {
            var btn = new Button
            {
                Text = text,
                Width = 70,
                Height = 24,
                Parent = parent
            };
            btn.Clicked += () =>
            {
                _filter = filter;
                UpdateFilterButtons();
                Refresh();
            };
            return btn;
        }

        private void UpdateFilterButtons()
        {
            SetFilterButtonState(_allButton, _filter == FeedFilter.All);
            SetFilterButtonState(_chatButton, _filter == FeedFilter.Chat);
            SetFilterButtonState(_activityButton, _filter == FeedFilter.Activity);
        }

        private static void SetFilterButtonState(Button button, bool active)
        {
            button.BackgroundColor = active ? Style.Current.BackgroundSelected : Style.Current.BackgroundNormal;
        }

        private List<(DateTime Timestamp, string Text, Color Color)> BuildSortedFeed(ICollaborateSession session)
        {
            var items = new List<(DateTime Timestamp, string Text, Color Color)>();

            if (_filter == FeedFilter.All || _filter == FeedFilter.Chat)
            {
                var chats = session.Feed?.GetChatSnapshot();
                if (chats != null)
                {
                    foreach (var msg in chats)
                    {
                        var time = msg.TimestampUtc.ToLocalTime().ToString("HH:mm");
                        items.Add((msg.TimestampUtc, $"[{time}] {msg.Username}: {msg.Text}", FlaxSerializationBridge.ToFlaxColor(msg.Color)));
                    }
                }
            }

            if (_filter == FeedFilter.All || _filter == FeedFilter.Activity)
            {
                var logs = session.Feed?.GetActivitySnapshot();
                if (logs != null)
                {
                    foreach (var log in logs)
                    {
                        var time = log.TimestampUtc.ToLocalTime().ToString("HH:mm");
                        items.Add((log.TimestampUtc, $"[{time}] * {log.Username} {log.Summary}", Style.Current.ForegroundGrey));
                    }
                }
            }

            items.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
            return items;
        }

        private Label AddFeedLine(string text, Color color)
        {
            var label = new Label
            {
                Text = text,
                Pivot = Float2.Zero,
                AutoHeight = true,
                Wrapping = TextWrapping.WrapWords,
                HorizontalAlignment = TextAlignment.Near,
                TextColor = color,
                Parent = _feedList
            };
            return label;
        }

        private void SendChat()
        {
            var session = _host.Session;
            if (!_host.IsConnected || session == null)
                return;

            var text = _chatInput.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                return;

            _chatInput.Text = string.Empty;
            session.SendChat(text);
        }
    }
}
