using System;
using FlaxEditor;
using FlaxEditor.GUI.Tabs;
using FlaxEditor.Windows;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.UI
{
    /// <summary>
    /// Dockable Team Create editor window hosting Session, Collaborators, Drafts, and Chat &amp; Activity tabs.
    /// </summary>
    public sealed class CollaborateWindow : EditorWindow
    {
        private readonly ICollaborateUIHost _host;
        private readonly SessionTab _sessionTab;
        private readonly CollaboratorsTab _collaboratorsTab;
        private readonly DraftsTab _draftsTab;
        private readonly ChatActivityTab _chatActivityTab;

        private volatile bool _dirtySession;
        private volatile bool _dirtyUsers;
        private volatile bool _dirtyDrafts;
        private volatile bool _dirtyFeed;

        /// <summary>
        /// Initializes a new <see cref="CollaborateWindow"/>.
        /// </summary>
        public CollaborateWindow(Editor editor, ICollaborateUIHost host)
            : base(editor, hideOnClose: true, scrollBars: ScrollBars.None)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            Title = "Team Create";
            Icon = editor.Icons.Globe32;

            var tabs = new Tabs
            {
                AnchorPreset = AnchorPresets.StretchAll,
                Offsets = Margin.Zero,
                TabsSize = new Float2(115, 28),
                AutoTabsSize = true,
                TabsTextHorizontalAlignment = TextAlignment.Center,
                TabsTextVerticalAlignment = TextAlignment.Center,
                Parent = this
            };

            _sessionTab = new SessionTab(host);
            _collaboratorsTab = new CollaboratorsTab(host);
            _draftsTab = new DraftsTab(host);
            _chatActivityTab = new ChatActivityTab(host);

            tabs.AddTab(_sessionTab);
            tabs.AddTab(_collaboratorsTab);
            tabs.AddTab(_draftsTab);
            tabs.AddTab(_chatActivityTab);

            Hide();
        }

        /// <inheritdoc />
        public override Float2 DefaultSize => new Float2(500, 620);

        /// <inheritdoc />
        protected override void OnShow()
        {
            base.OnShow();
            if (_host.IsConnected)
                _ = _host.RefreshGitStatusAsync();
            RefreshAll();
        }

        /// <summary>Marks all tabs as dirty so they refresh on the next editor update.</summary>
        public void RefreshAll()
        {
            _dirtySession = true;
            _dirtyUsers = true;
            _dirtyDrafts = true;
            _dirtyFeed = true;
        }

        /// <summary>Marks the Session tab as dirty so it refreshes on the next editor update.</summary>
        public void RefreshSessionState()
        {
            _dirtySession = true;
        }

        /// <summary>Marks the Collaborators tab as dirty so it refreshes on the next editor update.</summary>
        public void RefreshUsers()
        {
            _dirtyUsers = true;
        }

        /// <summary>Marks the Drafts tab as dirty so it refreshes on the next editor update.</summary>
        public void RefreshDrafts()
        {
            _dirtyDrafts = true;
        }

        /// <summary>Marks the Chat &amp; Activity tab as dirty so it refreshes on the next editor update.</summary>
        public void RefreshFeed()
        {
            _dirtyFeed = true;
        }

        /// <summary>Flushes any uncommitted connection settings edits in the Session tab.</summary>
        public void FlushSettings()
        {
            _sessionTab?.FlushSettings();
        }

        /// <inheritdoc />
        public override void OnUpdate()
        {
            base.OnUpdate();

            if (_dirtySession)
            {
                _dirtySession = false;
                _sessionTab.Refresh();
            }

            if (_dirtyUsers)
            {
                _dirtyUsers = false;
                _collaboratorsTab.Refresh();
            }

            if (_dirtyDrafts)
            {
                _dirtyDrafts = false;
                _draftsTab.Refresh();
            }

            if (_dirtyFeed)
            {
                _dirtyFeed = false;
                _chatActivityTab.Refresh();
            }
        }
    }
}
