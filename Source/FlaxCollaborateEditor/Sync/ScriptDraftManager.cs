using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;
using FlaxEditor;
using FlaxEngine;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Represents the synchronization state of a single <c>.cs</c> script file in the project.
    /// </summary>
    public sealed class ScriptDraftItem
    {
        public string RelativePath { get; set; } = string.Empty;
        public string BaselineSha256 { get; set; } = string.Empty;
        public string LocalSha256 { get; set; } = string.Empty;
        public string HostSha256 { get; set; } = string.Empty;
        public int HostRevision { get; set; }
        public string LastAuthor { get; set; } = string.Empty;
        public ScriptDraftState State { get; set; }
        public HashSet<string> ActiveEditors { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string ConflictHostContent { get; set; }
        public string ConflictLastAuthor { get; set; }
        internal string BaselineContentUtf8 { get; set; }
    }

    /// <summary>
    /// Tracks local <c>*.cs</c> script changes under <see cref="Globals.ProjectSourceFolder"/>
    /// and synchronizes explicit commits, pulls, and conflict resolution across the session.
    /// </summary>
    public sealed class ScriptDraftManager : IDisposable
    {
        private const long WatcherDebounceMs = 250;
        private const long CompileDebounceMs = 500;
        private const long SuppressionWindowMs = 1500;

        private readonly object _lock = new object();
        private readonly Dictionary<string, ScriptDraftItem> _items = new Dictionary<string, ScriptDraftItem>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _suppressedPaths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        private ICollaborateSession _session;
        private FileSystemWatcher _watcher;
        private bool _attached;
        private bool _pendingWatcherRefresh;
        private long _watcherDirtyAtMs;
        private bool _pendingCompile;
        private long _compileDirtyAtMs;

        /// <summary>
        /// Raised on the main thread whenever the tracked script drafts list or state changes.
        /// </summary>
        public event Action DraftsChanged;

        /// <summary>
        /// Gets a snapshot of all tracked script drafts.
        /// </summary>
        public IReadOnlyList<ScriptDraftItem> Drafts => GetDraftsSnapshot();

        /// <summary>
        /// Attaches this draft manager to an active collaboration session and starts watching <c>Source/</c>.
        /// </summary>
        public void Attach(ICollaborateSession session)
        {
            if (session == null)
                throw new ArgumentNullException(nameof(session));

            if (_attached)
                Detach();

            _session = session;
            _attached = true;

            RefreshLocalFiles();
            StartWatcher();
            Scripting.Update += OnUpdate;
        }

        /// <summary>
        /// Detaches from the current session and stops the file watcher.
        /// </summary>
        public void Detach()
        {
            if (!_attached)
                return;

            _attached = false;
            Scripting.Update -= OnUpdate;
            StopWatcher();

            lock (_lock)
            {
                _items.Clear();
                _suppressedPaths.Clear();
                _pendingWatcherRefresh = false;
                _pendingCompile = false;
            }

            _session = null;
            DraftsChanged?.Invoke();
        }

        public void Dispose()
        {
            Detach();
        }

        private void StartWatcher()
        {
            StopWatcher();

            string root = Globals.ProjectSourceFolder;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return;

            _watcher = new FileSystemWatcher(root, "*.cs")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            _watcher.Changed += OnFileSystemEvent;
            _watcher.Created += OnFileSystemEvent;
            _watcher.Deleted += OnFileSystemEvent;
            _watcher.Renamed += OnFileSystemRenamed;
            _watcher.EnableRaisingEvents = true;
        }

        private void StopWatcher()
        {
            if (_watcher == null)
                return;

            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFileSystemEvent;
            _watcher.Created -= OnFileSystemEvent;
            _watcher.Deleted -= OnFileSystemEvent;
            _watcher.Renamed -= OnFileSystemRenamed;
            _watcher.Dispose();
            _watcher = null;
        }

        private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        {
            HandleWatcherPath(e.FullPath);
        }

        private void OnFileSystemRenamed(object sender, RenamedEventArgs e)
        {
            HandleWatcherPath(e.OldFullPath);
            HandleWatcherPath(e.FullPath);
        }

        private void HandleWatcherPath(string fullPath)
        {
            string rel = ToRelativePath(fullPath);
            if (string.IsNullOrEmpty(rel) || ShouldIgnoreRelativePath(rel))
                return;

            long now = Environment.TickCount64;
            lock (_lock)
            {
                if (_suppressedPaths.TryGetValue(rel, out long untilMs))
                {
                    if (now < untilMs)
                        return;
                    _suppressedPaths.Remove(rel);
                }

                _pendingWatcherRefresh = true;
                _watcherDirtyAtMs = now + WatcherDebounceMs;
            }
        }

        private void OnUpdate()
        {
            long now = Environment.TickCount64;
            bool doRefresh = false;
            bool doCompile = false;

            lock (_lock)
            {
                if (_pendingWatcherRefresh && now >= _watcherDirtyAtMs)
                {
                    _pendingWatcherRefresh = false;
                    doRefresh = true;
                }

                if (_pendingCompile && now >= _compileDirtyAtMs)
                {
                    _pendingCompile = false;
                    doCompile = true;
                }
            }

            if (doRefresh)
                RefreshLocalFiles();

            if (doCompile)
                TriggerEditorScriptRefresh();
        }

        private void ScheduleCompileRefresh()
        {
            lock (_lock)
            {
                _pendingCompile = true;
                _compileDirtyAtMs = Environment.TickCount64 + CompileDebounceMs;
            }
        }

        private static void TriggerEditorScriptRefresh()
        {
            try
            {
                var sourceFolder = Editor.Instance?.ContentDatabase?.Game?.Source?.Folder;
                if (sourceFolder != null)
                    Editor.Instance.ContentDatabase.RefreshFolder(sourceFolder, true);

                ScriptsBuilder.MarkWorkspaceDirty();
                ScriptsBuilder.Compile();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FlaxCollaborate] Script refresh/compile failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Scans <see cref="Globals.ProjectSourceFolder"/> and updates local script draft states.
        /// </summary>
        public void RefreshLocalFiles()
        {
            string root = Globals.ProjectSourceFolder;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return;

            var diskFiles = new Dictionary<string, (string sha, string content)>(StringComparer.OrdinalIgnoreCase);
            string[] files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories);
            for (int i = 0; i < files.Length; i++)
            {
                string rel = ToRelativePath(files[i]);
                if (string.IsNullOrEmpty(rel) || ShouldIgnoreRelativePath(rel))
                    continue;

                try
                {
                    string text = File.ReadAllText(files[i], Encoding.UTF8);
                    string sha = ComputeSha256(text);
                    diskFiles[rel] = (sha, text);
                }
                catch
                {
                    // File may be mid-write by IDE; watcher will re-trigger.
                }
            }

            bool isHost = _session != null && _session.IsHost;
            lock (_lock)
            {
                foreach (var kvp in diskFiles)
                {
                    string rel = kvp.Key;
                    string sha = kvp.Value.sha;
                    string text = kvp.Value.content;

                    if (!_items.TryGetValue(rel, out ScriptDraftItem item))
                    {
                        item = new ScriptDraftItem
                        {
                            RelativePath = rel,
                            BaselineSha256 = isHost ? sha : string.Empty,
                            LocalSha256 = sha,
                            HostSha256 = isHost ? sha : string.Empty,
                            HostRevision = isHost ? 1 : 0,
                            BaselineContentUtf8 = isHost ? text : null,
                            State = isHost ? ScriptDraftState.Synced : ScriptDraftState.Added
                        };
                        _items[rel] = item;
                    }
                    else
                    {
                        item.LocalSha256 = sha;
                        if (isHost && string.IsNullOrEmpty(item.HostSha256))
                        {
                            item.BaselineSha256 = sha;
                            item.HostSha256 = sha;
                            item.HostRevision = Math.Max(1, item.HostRevision);
                            item.BaselineContentUtf8 = text;
                        }
                        RecomputeState(item);
                    }
                }

                var missing = new List<string>();
                foreach (var kvp in _items)
                {
                    if (!diskFiles.ContainsKey(kvp.Key))
                    {
                        kvp.Value.LocalSha256 = string.Empty;
                        if (string.IsNullOrEmpty(kvp.Value.HostSha256) && string.IsNullOrEmpty(kvp.Value.BaselineSha256))
                            missing.Add(kvp.Key);
                        else
                            RecomputeState(kvp.Value);
                    }
                }

                for (int i = 0; i < missing.Count; i++)
                    _items.Remove(missing[i]);
            }

            DraftsChanged?.Invoke();
        }

        public void Refresh() => RefreshLocalFiles();

        /// <summary>
        /// Returns a thread-safe snapshot of all tracked script drafts sorted by relative path.
        /// </summary>
        public IReadOnlyList<ScriptDraftItem> GetDraftsSnapshot()
        {
            lock (_lock)
            {
                return _items.Values
                    .OrderBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        #region Host & Client Packet Handlers

        /// <summary>
        /// Builds the authoritative host script manifest for newly joined clients.
        /// </summary>
        public ScriptManifestPacket BuildHostManifest()
        {
            RefreshLocalFiles();

            var packet = new ScriptManifestPacket();
            lock (_lock)
            {
                foreach (ScriptDraftItem item in _items.Values)
                {
                    if (string.IsNullOrEmpty(item.LocalSha256))
                        continue;

                    string fullPath = ToFullPath(item.RelativePath);
                    int byteLength = File.Exists(fullPath) ? (int)new FileInfo(fullPath).Length : 0;

                    packet.Files.Add(new ScriptFileEntryDto
                    {
                        RelativePath = item.RelativePath,
                        Sha256 = item.HostSha256,
                        Revision = Math.Max(1, item.HostRevision),
                        ByteLength = byteLength,
                        LastAuthor = item.LastAuthor ?? string.Empty,
                        ActiveEditors = item.ActiveEditors.ToArray()
                    });
                }
            }

            return packet;
        }

        /// <summary>
        /// Captures all tracked local <c>.cs</c> files with their full UTF-8 contents for seeding or resetting a dedicated server.
        /// </summary>
        public List<ScriptFileContentDto> BuildFullScriptFilesSnapshot()
        {
            RefreshLocalFiles();

            var list = new List<ScriptFileContentDto>();
            string author = _session?.LocalUser?.Name ?? string.Empty;

            lock (_lock)
            {
                foreach (ScriptDraftItem item in _items.Values)
                {
                    if (string.IsNullOrEmpty(item.LocalSha256))
                        continue;

                    string fullPath = ToFullPath(item.RelativePath);
                    if (!File.Exists(fullPath))
                        continue;

                    string content = File.ReadAllText(fullPath, Encoding.UTF8);
                    list.Add(new ScriptFileContentDto
                    {
                        RelativePath = item.RelativePath,
                        Sha256 = item.LocalSha256,
                        Revision = Math.Max(1, item.HostRevision),
                        ContentUtf8 = content,
                        IsDeleted = false,
                        LastAuthor = author
                    });
                }
            }

            return list;
        }

        /// <summary>
        /// Processes the host's script manifest on a client and updates local draft states.
        /// </summary>
        public void HandleManifest(ScriptManifestPacket pkt)
        {
            if (pkt == null)
                return;

            RefreshLocalFiles();

            var hostPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                if (pkt.Files != null)
                {
                    for (int i = 0; i < pkt.Files.Count; i++)
                    {
                        ScriptFileEntryDto dto = pkt.Files[i];
                        if (dto == null || string.IsNullOrEmpty(dto.RelativePath) || ShouldIgnoreRelativePath(dto.RelativePath))
                            continue;

                        hostPaths.Add(dto.RelativePath);
                        if (!_items.TryGetValue(dto.RelativePath, out ScriptDraftItem item))
                        {
                            item = new ScriptDraftItem
                            {
                                RelativePath = dto.RelativePath,
                                LocalSha256 = string.Empty
                            };
                            _items[dto.RelativePath] = item;
                        }

                        item.HostSha256 = dto.Sha256 ?? string.Empty;
                        item.HostRevision = dto.Revision;
                        item.LastAuthor = dto.LastAuthor ?? string.Empty;
                        item.ActiveEditors.Clear();
                        if (dto.ActiveEditors != null)
                        {
                            for (int j = 0; j < dto.ActiveEditors.Length; j++)
                            {
                                if (!string.IsNullOrEmpty(dto.ActiveEditors[j]))
                                    item.ActiveEditors.Add(dto.ActiveEditors[j]);
                            }
                        }

                        if (string.Equals(item.LocalSha256, item.HostSha256, StringComparison.OrdinalIgnoreCase))
                            item.BaselineSha256 = item.HostSha256;

                        RecomputeState(item);
                    }
                }

                foreach (ScriptDraftItem item in _items.Values)
                {
                    if (!hostPaths.Contains(item.RelativePath))
                    {
                        item.HostSha256 = string.Empty;
                        item.HostRevision = 0;
                        RecomputeState(item);
                    }
                }
            }

            DraftsChanged?.Invoke();
        }

        /// <summary>
        /// Handles a client's commit request on the host, checking for conflicts and broadcasting accepted commits.
        /// </summary>
        public void HandleCommitRequestOnHost(int senderId, ScriptCommitRequestPacket req)
        {
            if (_session is not CollaborateServer server || req == null || string.IsNullOrEmpty(req.RelativePath))
                return;

            if (ShouldIgnoreRelativePath(req.RelativePath))
                return;

            string fullPath = ToFullPath(req.RelativePath);
            if (string.IsNullOrEmpty(fullPath))
                return;

            string hostSha = string.Empty;
            string hostContent = string.Empty;
            int hostRev = 0;
            string lastAuthor = string.Empty;

            lock (_lock)
            {
                if (_items.TryGetValue(req.RelativePath, out ScriptDraftItem existing))
                {
                    hostSha = existing.HostSha256 ?? string.Empty;
                    hostRev = existing.HostRevision;
                    lastAuthor = existing.LastAuthor ?? string.Empty;
                }
            }

            if (File.Exists(fullPath))
            {
                hostContent = File.ReadAllText(fullPath, Encoding.UTF8);
                if (string.IsNullOrEmpty(hostSha))
                    hostSha = ComputeSha256(hostContent);
            }

            bool hasConflict = !req.ForceOverwrite
                && !string.IsNullOrEmpty(hostSha)
                && !string.Equals(req.BaseSha256 ?? string.Empty, hostSha, StringComparison.OrdinalIgnoreCase);

            if (hasConflict)
            {
                server.SendToClient(senderId, new ScriptCommitConflictPacket
                {
                    RelativePath = req.RelativePath,
                    HostSha256 = hostSha,
                    HostRevision = hostRev,
                    HostContentUtf8 = hostContent,
                    LastAuthor = lastAuthor
                });
                return;
            }

            string authorName = server.GetUser(senderId)?.Name ?? "Unknown";
            ApplyAcceptedCommitOnHost(server, req.RelativePath, req.ContentUtf8, req.IsDeleted, authorName);
        }

        private void ApplyAcceptedCommitOnHost(
            CollaborateServer server,
            string relativePath,
            string contentUtf8,
            bool isDeleted,
            string authorName)
        {
            string newSha = isDeleted ? string.Empty : ComputeSha256(contentUtf8 ?? string.Empty);
            int newRevision;

            WriteOrDeleteLocalFile(relativePath, contentUtf8, isDeleted);

            lock (_lock)
            {
                if (!_items.TryGetValue(relativePath, out ScriptDraftItem item))
                {
                    item = new ScriptDraftItem { RelativePath = relativePath };
                    _items[relativePath] = item;
                }

                newRevision = item.HostRevision + 1;
                item.HostRevision = newRevision;
                item.HostSha256 = newSha;
                item.BaselineSha256 = newSha;
                item.LocalSha256 = newSha;
                item.LastAuthor = authorName ?? string.Empty;
                item.BaselineContentUtf8 = isDeleted ? null : contentUtf8;
                item.ConflictHostContent = null;
                item.ConflictLastAuthor = null;
                item.State = ScriptDraftState.Synced;

                if (isDeleted)
                    _items.Remove(relativePath);
            }

            server.Broadcast(new ScriptCommittedPacket
            {
                RelativePath = relativePath,
                NewSha256 = newSha,
                NewRevision = newRevision,
                ContentUtf8 = contentUtf8,
                IsDeleted = isDeleted,
                AuthorName = authorName ?? string.Empty
            });

            server.LogActivity($"{authorName} committed {relativePath} (r{newRevision})", broadcast: true);
            ScheduleCompileRefresh();
            DraftsChanged?.Invoke();
        }

        /// <summary>
        /// Applies a broadcast <see cref="ScriptCommittedPacket"/> on clients.
        /// </summary>
        public void HandleCommitted(ScriptCommittedPacket pkt)
        {
            if (pkt == null || string.IsNullOrEmpty(pkt.RelativePath) || ShouldIgnoreRelativePath(pkt.RelativePath))
                return;

            bool shouldWriteToDisk = false;
            lock (_lock)
            {
                if (!_items.TryGetValue(pkt.RelativePath, out ScriptDraftItem item))
                {
                    item = new ScriptDraftItem { RelativePath = pkt.RelativePath };
                    _items[pkt.RelativePath] = item;
                }

                bool alreadyMatchesLocal = string.Equals(item.LocalSha256, pkt.NewSha256, StringComparison.OrdinalIgnoreCase);
                bool isCleanLocally = string.Equals(item.LocalSha256, item.BaselineSha256, StringComparison.OrdinalIgnoreCase)
                    || alreadyMatchesLocal
                    || (string.IsNullOrEmpty(item.LocalSha256) && string.IsNullOrEmpty(item.BaselineSha256));

                item.HostSha256 = pkt.NewSha256 ?? string.Empty;
                item.HostRevision = pkt.NewRevision;
                item.LastAuthor = pkt.AuthorName ?? string.Empty;

                if (isCleanLocally)
                {
                    shouldWriteToDisk = !alreadyMatchesLocal;
                    item.BaselineSha256 = item.HostSha256;
                    item.LocalSha256 = item.HostSha256;
                    item.BaselineContentUtf8 = pkt.IsDeleted ? null : pkt.ContentUtf8;
                    item.ConflictHostContent = null;
                    item.ConflictLastAuthor = null;
                    item.State = ScriptDraftState.Synced;

                    if (pkt.IsDeleted)
                        _items.Remove(pkt.RelativePath);
                }
                else
                {
                    item.ConflictHostContent = pkt.ContentUtf8;
                    item.ConflictLastAuthor = pkt.AuthorName;
                    item.State = ScriptDraftState.Conflict;
                }
            }

            if (shouldWriteToDisk)
            {
                WriteOrDeleteLocalFile(pkt.RelativePath, pkt.ContentUtf8, pkt.IsDeleted);
                ScheduleCompileRefresh();
            }

            DraftsChanged?.Invoke();
        }

        /// <summary>
        /// Handles a commit rejection due to a conflict on the host.
        /// </summary>
        public void HandleConflict(ScriptCommitConflictPacket pkt)
        {
            if (pkt == null || string.IsNullOrEmpty(pkt.RelativePath))
                return;

            lock (_lock)
            {
                if (!_items.TryGetValue(pkt.RelativePath, out ScriptDraftItem item))
                {
                    item = new ScriptDraftItem { RelativePath = pkt.RelativePath };
                    _items[pkt.RelativePath] = item;
                }

                item.HostSha256 = pkt.HostSha256 ?? string.Empty;
                item.HostRevision = pkt.HostRevision;
                item.ConflictHostContent = pkt.HostContentUtf8;
                item.ConflictLastAuthor = pkt.LastAuthor;
                item.State = ScriptDraftState.Conflict;
            }

            Editor.Instance?.UI?.AddStatusMessage($"Script conflict: {pkt.RelativePath}");
            DraftsChanged?.Invoke();
        }

        /// <summary>
        /// Handles a client's pull request on the host and sends back the requested script contents.
        /// </summary>
        public void HandlePullRequestOnHost(int senderId, ScriptPullRequestPacket req)
        {
            if (_session is not CollaborateServer server || req == null)
                return;

            RefreshLocalFiles();

            string[] paths = req.RelativePaths;
            if (paths == null || paths.Length == 0)
            {
                lock (_lock)
                    paths = _items.Keys.ToArray();
            }

            var response = new ScriptPullResponsePacket();
            for (int i = 0; i < paths.Length; i++)
            {
                string rel = paths[i];
                if (string.IsNullOrEmpty(rel) || ShouldIgnoreRelativePath(rel))
                    continue;

                string fullPath = ToFullPath(rel);
                bool exists = !string.IsNullOrEmpty(fullPath) && File.Exists(fullPath);
                string content = exists ? File.ReadAllText(fullPath, Encoding.UTF8) : null;
                string sha = exists ? ComputeSha256(content) : string.Empty;

                int rev = 1;
                string author = string.Empty;
                lock (_lock)
                {
                    if (_items.TryGetValue(rel, out ScriptDraftItem item))
                    {
                        rev = Math.Max(1, item.HostRevision);
                        author = item.LastAuthor ?? string.Empty;
                    }
                }

                response.Files.Add(new ScriptFileContentDto
                {
                    RelativePath = rel,
                    Sha256 = sha,
                    Revision = rev,
                    ContentUtf8 = content,
                    IsDeleted = !exists,
                    LastAuthor = author
                });
            }

            server.SendToClient(senderId, response);
        }

        /// <summary>
        /// Applies pulled script contents received from the host.
        /// </summary>
        public void HandlePullResponse(ScriptPullResponsePacket pkt)
        {
            if (pkt?.Files == null)
                return;

            bool anyWritten = false;
            for (int i = 0; i < pkt.Files.Count; i++)
            {
                ScriptFileContentDto dto = pkt.Files[i];
                if (dto == null || string.IsNullOrEmpty(dto.RelativePath) || ShouldIgnoreRelativePath(dto.RelativePath))
                    continue;

                WriteOrDeleteLocalFile(dto.RelativePath, dto.ContentUtf8, dto.IsDeleted);
                anyWritten = true;

                lock (_lock)
                {
                    if (dto.IsDeleted)
                    {
                        _items.Remove(dto.RelativePath);
                    }
                    else
                    {
                        if (!_items.TryGetValue(dto.RelativePath, out ScriptDraftItem item))
                        {
                            item = new ScriptDraftItem { RelativePath = dto.RelativePath };
                            _items[dto.RelativePath] = item;
                        }

                        string sha = !string.IsNullOrEmpty(dto.Sha256)
                            ? dto.Sha256
                            : ComputeSha256(dto.ContentUtf8 ?? string.Empty);

                        item.BaselineSha256 = sha;
                        item.LocalSha256 = sha;
                        item.HostSha256 = sha;
                        item.HostRevision = dto.Revision;
                        item.LastAuthor = dto.LastAuthor ?? string.Empty;
                        item.BaselineContentUtf8 = dto.ContentUtf8;
                        item.ConflictHostContent = null;
                        item.ConflictLastAuthor = null;
                        item.State = ScriptDraftState.Synced;
                    }
                }
            }

            if (anyWritten)
                ScheduleCompileRefresh();

            DraftsChanged?.Invoke();
        }

        /// <summary>
        /// Updates active editor indicators for a script file.
        /// </summary>
        public void HandleDraftStatus(ScriptDraftStatusPacket pkt)
        {
            if (pkt == null || string.IsNullOrEmpty(pkt.RelativePath) || string.IsNullOrEmpty(pkt.Username))
                return;

            lock (_lock)
            {
                if (_items.TryGetValue(pkt.RelativePath, out ScriptDraftItem item))
                {
                    if (pkt.IsEditing)
                        item.ActiveEditors.Add(pkt.Username);
                    else
                        item.ActiveEditors.Remove(pkt.Username);
                }
            }

            DraftsChanged?.Invoke();
        }

        #endregion

        #region User Actions

        /// <summary>
        /// Commits local changes for a single script file to the host.
        /// </summary>
        public void CommitDraft(string relativePath, bool forceOverwrite = false)
        {
            if (_session == null || !_session.IsRunning || string.IsNullOrEmpty(relativePath))
                return;

            string fullPath = ToFullPath(relativePath);
            if (string.IsNullOrEmpty(fullPath))
                return;

            bool isDeleted = !File.Exists(fullPath);
            string content = isDeleted ? null : File.ReadAllText(fullPath, Encoding.UTF8);

            if (_session is CollaborateServer server)
            {
                ApplyAcceptedCommitOnHost(server, relativePath, content, isDeleted, server.LocalUser.Name);
                return;
            }

            string baseSha;
            lock (_lock)
            {
                baseSha = _items.TryGetValue(relativePath, out ScriptDraftItem item)
                    ? item.BaselineSha256
                    : string.Empty;
            }

            _session.SendPacket(new ScriptCommitRequestPacket
            {
                RelativePath = relativePath,
                BaseSha256 = baseSha ?? string.Empty,
                ContentUtf8 = content,
                IsDeleted = isDeleted,
                ForceOverwrite = forceOverwrite
            });
        }

        /// <summary>
        /// Commits all locally modified, added, or deleted scripts.
        /// </summary>
        public void CommitAll()
        {
            List<string> paths;
            lock (_lock)
            {
                paths = _items.Values
                    .Where(i => i.State == ScriptDraftState.Modified || i.State == ScriptDraftState.Added || i.State == ScriptDraftState.Deleted)
                    .Select(i => i.RelativePath)
                    .ToList();
            }

            for (int i = 0; i < paths.Count; i++)
                CommitDraft(paths[i], forceOverwrite: false);
        }

        /// <summary>
        /// Pulls the latest version of a single script file from the host.
        /// </summary>
        public void PullFile(string relativePath)
        {
            if (_session == null || !_session.IsRunning || _session.IsHost || string.IsNullOrEmpty(relativePath))
                return;

            _session.SendPacket(new ScriptPullRequestPacket
            {
                RelativePaths = new[] { relativePath }
            });
        }

        /// <summary>
        /// Pulls all outdated or conflicted script files from the host.
        /// </summary>
        public void PullAll()
        {
            if (_session == null || !_session.IsRunning || _session.IsHost)
                return;

            List<string> paths;
            lock (_lock)
            {
                paths = _items.Values
                    .Where(i => i.State == ScriptDraftState.Outdated || i.State == ScriptDraftState.Conflict)
                    .Select(i => i.RelativePath)
                    .ToList();
            }

            if (paths.Count == 0)
                return;

            _session.SendPacket(new ScriptPullRequestPacket
            {
                RelativePaths = paths.ToArray()
            });
        }

        /// <summary>
        /// Discards local uncommitted changes for a script file, restoring the baseline or pulling from the host.
        /// </summary>
        public void DiscardDraft(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
                return;

            string baselineContent = null;
            bool isAddedLocally = false;
            bool hasHostCopy = false;

            lock (_lock)
            {
                if (_items.TryGetValue(relativePath, out ScriptDraftItem item))
                {
                    baselineContent = item.BaselineContentUtf8;
                    isAddedLocally = item.State == ScriptDraftState.Added;
                    hasHostCopy = !string.IsNullOrEmpty(item.HostSha256);
                }
            }

            if (isAddedLocally && !hasHostCopy)
            {
                WriteOrDeleteLocalFile(relativePath, null, isDeleted: true);
                RefreshLocalFiles();
                ScheduleCompileRefresh();
                return;
            }

            if (baselineContent != null)
            {
                WriteOrDeleteLocalFile(relativePath, baselineContent, isDeleted: false);
                RefreshLocalFiles();
                ScheduleCompileRefresh();
                return;
            }

            if (_session != null && _session.IsRunning && !_session.IsHost && hasHostCopy)
                PullFile(relativePath);
        }

        public void Discard(string relativePath) => DiscardDraft(relativePath);

        public Task CommitAsync(string relativePath)
        {
            CommitDraft(relativePath, forceOverwrite: false);
            return Task.CompletedTask;
        }

        public Task ForceCommitAsync(string relativePath)
        {
            CommitDraft(relativePath, forceOverwrite: true);
            return Task.CompletedTask;
        }

        public Task CommitAllAsync()
        {
            CommitAll();
            return Task.CompletedTask;
        }

        public Task PullAsync(string relativePath)
        {
            PullFile(relativePath);
            return Task.CompletedTask;
        }

        public Task PullAllAsync()
        {
            PullAll();
            return Task.CompletedTask;
        }

        #endregion

        #region Helpers

        private void WriteOrDeleteLocalFile(string relativePath, string contentUtf8, bool isDeleted)
        {
            string fullPath = ToFullPath(relativePath);
            if (string.IsNullOrEmpty(fullPath))
                return;

            lock (_lock)
                _suppressedPaths[relativePath] = Environment.TickCount64 + SuppressionWindowMs;

            if (isDeleted)
            {
                if (File.Exists(fullPath))
                    File.Delete(fullPath);
            }
            else
            {
                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(fullPath, contentUtf8 ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }

        private static void RecomputeState(ScriptDraftItem item)
        {
            bool hasLocal = !string.IsNullOrEmpty(item.LocalSha256);
            bool hasHost = !string.IsNullOrEmpty(item.HostSha256);
            bool hasBaseline = !string.IsNullOrEmpty(item.BaselineSha256);

            if (hasLocal && !hasHost)
            {
                item.State = ScriptDraftState.Added;
                return;
            }

            if (!hasLocal && hasHost)
            {
                item.State = hasBaseline ? ScriptDraftState.Deleted : ScriptDraftState.Outdated;
                return;
            }

            if (string.Equals(item.LocalSha256, item.HostSha256, StringComparison.OrdinalIgnoreCase))
            {
                item.State = ScriptDraftState.Synced;
                return;
            }

            bool localDirty = !string.Equals(item.LocalSha256, item.BaselineSha256, StringComparison.OrdinalIgnoreCase);
            bool hostMoved = !string.Equals(item.HostSha256, item.BaselineSha256, StringComparison.OrdinalIgnoreCase);

            if (localDirty && hostMoved)
                item.State = ScriptDraftState.Conflict;
            else if (localDirty)
                item.State = ScriptDraftState.Modified;
            else
                item.State = ScriptDraftState.Outdated;
        }

        private static string ComputeSha256(string text)
        {
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
            byte[] bytes = Encoding.UTF8.GetBytes(normalized);
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string ToRelativePath(string fullPath)
        {
            string root = Globals.ProjectSourceFolder;
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(fullPath))
                return string.Empty;

            string rel = Path.GetRelativePath(root, fullPath);
            if (rel.StartsWith("..", StringComparison.Ordinal))
                return string.Empty;

            return rel.Replace('\\', '/');
        }

        private static string ToFullPath(string relativePath)
        {
            string root = Globals.ProjectSourceFolder;
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(relativePath))
                return string.Empty;

            return Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        private static bool ShouldIgnoreRelativePath(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
                return true;

            if (relativePath.EndsWith(".Gen.cs", StringComparison.OrdinalIgnoreCase))
                return true;

            if (relativePath.Equals("FlaxCollaborateTarget.Build.cs", StringComparison.OrdinalIgnoreCase)
                || relativePath.Equals("FlaxCollaborateEditorTarget.Build.cs", StringComparison.OrdinalIgnoreCase))
                return true;

            if (relativePath.StartsWith("FlaxCollaborateEditor/", StringComparison.OrdinalIgnoreCase)
                || relativePath.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || relativePath.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || relativePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || relativePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        #endregion
    }
}
