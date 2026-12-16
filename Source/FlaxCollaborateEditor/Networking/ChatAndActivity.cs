using System;
using System.Collections.Generic;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Networking
{
    /// <summary>
    /// Immutable-style record of a chat message in the session feed.
    /// </summary>
    public sealed class ChatMessageEntry
    {
        public int UserId { get; }
        public string Username { get; }
        public NetColor Color { get; }
        public string Text { get; }
        public DateTime TimestampUtc { get; }
        public bool IsSystem { get; }

        public ChatMessageEntry(int userId, string username, NetColor color, string text, DateTime timestampUtc, bool isSystem = false)
        {
            UserId = userId;
            Username = username ?? string.Empty;
            Color = color;
            Text = text ?? string.Empty;
            TimestampUtc = timestampUtc;
            IsSystem = isSystem;
        }
    }

    /// <summary>
    /// Record of an editing activity event in the session feed.
    /// </summary>
    public sealed class ActivityLogEntry
    {
        public int UserId { get; }
        public string Username { get; }
        public string Summary { get; }
        public DateTime TimestampUtc { get; }

        public ActivityLogEntry(int userId, string username, string summary, DateTime timestampUtc)
        {
            UserId = userId;
            Username = username ?? string.Empty;
            Summary = summary ?? string.Empty;
            TimestampUtc = timestampUtc;
        }
    }

    /// <summary>
    /// Thread-safe, bounded store for session chat messages and activity log entries.
    /// </summary>
    public sealed class SessionFeedStore
    {
        public const int MaxChatEntries = 250;
        public const int MaxActivityEntries = 500;

        private readonly object _lock = new object();
        private readonly List<ChatMessageEntry> _chat = new List<ChatMessageEntry>();
        private readonly List<ActivityLogEntry> _activity = new List<ActivityLogEntry>();

        public event Action FeedUpdated;

        public void AddChat(ChatMessageEntry entry)
        {
            if (entry == null)
                return;

            lock (_lock)
            {
                _chat.Add(entry);
                if (_chat.Count > MaxChatEntries)
                    _chat.RemoveRange(0, _chat.Count - MaxChatEntries);
            }

            FeedUpdated?.Invoke();
        }

        public void AddChat(int userId, string username, NetColor color, string text, DateTime? timestampUtc = null, bool isSystem = false)
        {
            AddChat(new ChatMessageEntry(userId, username, color, text, timestampUtc ?? DateTime.UtcNow, isSystem));
        }

        public void AddActivity(ActivityLogEntry entry)
        {
            if (entry == null)
                return;

            lock (_lock)
            {
                _activity.Add(entry);
                if (_activity.Count > MaxActivityEntries)
                    _activity.RemoveRange(0, _activity.Count - MaxActivityEntries);
            }

            FeedUpdated?.Invoke();
        }

        public void AddActivity(int userId, string username, string summary, DateTime? timestampUtc = null)
        {
            AddActivity(new ActivityLogEntry(userId, username, summary, timestampUtc ?? DateTime.UtcNow));
        }

        public IReadOnlyList<ChatMessageEntry> GetChatSnapshot()
        {
            lock (_lock)
            {
                return _chat.ToArray();
            }
        }

        public IReadOnlyList<ActivityLogEntry> GetActivitySnapshot()
        {
            lock (_lock)
            {
                return _activity.ToArray();
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _chat.Clear();
                _activity.Clear();
            }

            FeedUpdated?.Invoke();
        }
    }
}
