using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Server
{
    public sealed class RoomStateStore
    {
        private sealed class RoomMetaData
        {
            public int ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
            public DateTime? LastUpdatedUtc { get; set; }
            public string SeededBy { get; set; } = string.Empty;
            public int SnapshotCount { get; set; }
            public int JournalCount { get; set; }
        }

        private sealed class SnapshotSceneManifestEntry
        {
            public Guid SceneId { get; set; }
            public string Name { get; set; }
            public string Path { get; set; }
        }

        private sealed class ScriptManifestEntry
        {
            public string RelativePath { get; set; }
            public string Sha256 { get; set; }
            public int Revision { get; set; }
            public int ByteLength { get; set; }
            public string LastAuthor { get; set; }
        }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly object _lock = new object();
        private readonly string _dataDir;
        private readonly string _metaPath;
        private readonly string _snapshotDir;
        private readonly string _snapshotManifestPath;
        private readonly string _journalPath;
        private readonly string _scriptsDir;
        private readonly string _scriptsManifestPath;
        private readonly string _scriptsFilesDir;
        private readonly string _scriptsFilesDirWithSep;

        private readonly List<SceneEntryDto> _scenes = new List<SceneEntryDto>();
        private readonly List<byte[]> _journalFrames = new List<byte[]>();
        private readonly Dictionary<string, ScriptManifestEntry> _scripts = new Dictionary<string, ScriptManifestEntry>(StringComparer.OrdinalIgnoreCase);
        private RoomMetaData _meta = new RoomMetaData();

        public RoomStateStore(string dataDir)
        {
            if (string.IsNullOrWhiteSpace(dataDir))
                dataDir = "./data";

            _dataDir = Path.GetFullPath(dataDir);
            _metaPath = Path.Combine(_dataDir, "meta.json");
            _snapshotDir = Path.Combine(_dataDir, "snapshot");
            _snapshotManifestPath = Path.Combine(_snapshotDir, "manifest.json");
            _journalPath = Path.Combine(_dataDir, "journal.bin");
            _scriptsDir = Path.Combine(_dataDir, "scripts");
            _scriptsManifestPath = Path.Combine(_scriptsDir, "manifest.json");
            _scriptsFilesDir = Path.GetFullPath(Path.Combine(_scriptsDir, "files"));
            _scriptsFilesDirWithSep = _scriptsFilesDir.EndsWith(Path.DirectorySeparatorChar)
                ? _scriptsFilesDir
                : _scriptsFilesDir + Path.DirectorySeparatorChar;
        }

        public bool HasSceneSnapshot
        {
            get
            {
                lock (_lock)
                    return _scenes.Count > 0;
            }
        }

        public int JournalCount
        {
            get
            {
                lock (_lock)
                    return _journalFrames.Count;
            }
        }

        public void LoadFromDisk()
        {
            lock (_lock)
            {
                EnsureDirectories();

                _scenes.Clear();
                _journalFrames.Clear();
                _scripts.Clear();
                _meta = new RoomMetaData();

                if (File.Exists(_metaPath))
                {
                    try
                    {
                        string metaJson = File.ReadAllText(_metaPath, Encoding.UTF8);
                        RoomMetaData loadedMeta = JsonSerializer.Deserialize<RoomMetaData>(metaJson, JsonOptions);
                        if (loadedMeta != null)
                            _meta = loadedMeta;
                    }
                    catch
                    {
                        _meta = new RoomMetaData();
                    }
                }

                if (File.Exists(_snapshotManifestPath))
                {
                    string snapJson = File.ReadAllText(_snapshotManifestPath, Encoding.UTF8);
                    List<SnapshotSceneManifestEntry> entries = JsonSerializer.Deserialize<List<SnapshotSceneManifestEntry>>(snapJson, JsonOptions);
                    if (entries != null)
                    {
                        for (int i = 0; i < entries.Count; i++)
                        {
                            SnapshotSceneManifestEntry entry = entries[i];
                            if (entry == null || entry.SceneId == Guid.Empty)
                                continue;

                            string binPath = GetSceneBinPath(entry.SceneId);
                            if (!File.Exists(binPath))
                                continue;

                            byte[] sceneBytes = File.ReadAllBytes(binPath);
                            _scenes.Add(new SceneEntryDto
                            {
                                SceneId = entry.SceneId,
                                Name = entry.Name ?? string.Empty,
                                Path = entry.Path ?? string.Empty,
                                SceneBytes = sceneBytes
                            });
                        }
                    }
                }

                if (File.Exists(_journalPath))
                {
                    using (var fs = new FileStream(_journalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        byte[] lenBuf = new byte[4];
                        while (true)
                        {
                            int headerRead = ReadExactOrZero(fs, lenBuf, 0, 4);
                            if (headerRead == 0)
                                break;
                            if (headerRead < 4)
                                break;

                            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                            if (payloadLength < 6 || payloadLength > ProtocolConstants.MaxPacketBytes)
                                break;

                            byte[] frame = new byte[4 + payloadLength];
                            Buffer.BlockCopy(lenBuf, 0, frame, 0, 4);
                            int bodyRead = ReadExactOrZero(fs, frame, 4, payloadLength);
                            if (bodyRead < payloadLength)
                                break;

                            _journalFrames.Add(frame);
                        }
                    }
                }

                if (File.Exists(_scriptsManifestPath))
                {
                    string scriptsJson = File.ReadAllText(_scriptsManifestPath, Encoding.UTF8);
                    List<ScriptManifestEntry> scriptEntries = JsonSerializer.Deserialize<List<ScriptManifestEntry>>(scriptsJson, JsonOptions);
                    if (scriptEntries != null)
                    {
                        for (int i = 0; i < scriptEntries.Count; i++)
                        {
                            ScriptManifestEntry entry = scriptEntries[i];
                            if (entry == null || !TryResolveScriptPath(entry.RelativePath, out string normalizedRel, out string fullPath))
                                continue;

                            if (!File.Exists(fullPath))
                                continue;

                            entry.RelativePath = normalizedRel;
                            _scripts[normalizedRel] = entry;
                        }
                    }
                }

                _meta.ProtocolVersion = ProtocolConstants.ProtocolVersion;
                _meta.SnapshotCount = _scenes.Count;
                _meta.JournalCount = _journalFrames.Count;
            }
        }

        public void GetSnapshotAndJournal(out List<SceneEntryDto> scenes, out List<byte[]> journalFrames)
        {
            lock (_lock)
            {
                scenes = new List<SceneEntryDto>(_scenes.Count);
                for (int i = 0; i < _scenes.Count; i++)
                {
                    SceneEntryDto s = _scenes[i];
                    byte[] copyBytes = s.SceneBytes != null ? (byte[])s.SceneBytes.Clone() : Array.Empty<byte>();
                    scenes.Add(new SceneEntryDto
                    {
                        SceneId = s.SceneId,
                        Name = s.Name,
                        Path = s.Path,
                        SceneBytes = copyBytes
                    });
                }

                journalFrames = new List<byte[]>(_journalFrames.Count);
                for (int i = 0; i < _journalFrames.Count; i++)
                {
                    journalFrames.Add((byte[])_journalFrames[i].Clone());
                }
            }
        }

        public void SaveSnapshotAndClearJournal(List<SceneEntryDto> scenes, string seededBy)
        {
            lock (_lock)
            {
                EnsureDirectories();

                _scenes.Clear();
                var manifestEntries = new List<SnapshotSceneManifestEntry>();
                var keepFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (scenes != null)
                {
                    for (int i = 0; i < scenes.Count; i++)
                    {
                        SceneEntryDto s = scenes[i];
                        if (s == null || s.SceneId == Guid.Empty)
                            continue;

                        byte[] bytes = s.SceneBytes != null ? (byte[])s.SceneBytes.Clone() : Array.Empty<byte>();
                        string binPath = GetSceneBinPath(s.SceneId);
                        WriteBytesAtomic(binPath, bytes);
                        keepFiles.Add(Path.GetFullPath(binPath));

                        _scenes.Add(new SceneEntryDto
                        {
                            SceneId = s.SceneId,
                            Name = s.Name ?? string.Empty,
                            Path = s.Path ?? string.Empty,
                            SceneBytes = bytes
                        });

                        manifestEntries.Add(new SnapshotSceneManifestEntry
                        {
                            SceneId = s.SceneId,
                            Name = s.Name ?? string.Empty,
                            Path = s.Path ?? string.Empty
                        });
                    }
                }

                if (Directory.Exists(_snapshotDir))
                {
                    foreach (string existingBin in Directory.GetFiles(_snapshotDir, "*.scene.bin"))
                    {
                        if (!keepFiles.Contains(Path.GetFullPath(existingBin)))
                        {
                            try { File.Delete(existingBin); } catch { }
                        }
                    }
                }

                WriteTextAtomic(_snapshotManifestPath, JsonSerializer.Serialize(manifestEntries, JsonOptions));

                _journalFrames.Clear();
                using (var fs = new FileStream(_journalPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    fs.Flush();
                }

                _meta.ProtocolVersion = ProtocolConstants.ProtocolVersion;
                _meta.LastUpdatedUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(seededBy))
                    _meta.SeededBy = seededBy;
                _meta.SnapshotCount = _scenes.Count;
                _meta.JournalCount = 0;
                SaveMetaInternal();
            }
        }

        public void AppendJournalFrame(byte[] rawFrame)
        {
            if (rawFrame == null || rawFrame.Length < 10)
                return;

            lock (_lock)
            {
                EnsureDirectories();

                _journalFrames.Add((byte[])rawFrame.Clone());
                using (var fs = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(rawFrame, 0, rawFrame.Length);
                    fs.Flush();
                }

                _meta.ProtocolVersion = ProtocolConstants.ProtocolVersion;
                _meta.LastUpdatedUtc = DateTime.UtcNow;
                _meta.JournalCount = _journalFrames.Count;
                SaveMetaInternal();
            }
        }

        public void ReplaceAllScripts(List<ScriptFileContentDto> files, string seededBy)
        {
            lock (_lock)
            {
                EnsureDirectories();

                _scripts.Clear();
                if (Directory.Exists(_scriptsFilesDir))
                {
                    try { Directory.Delete(_scriptsFilesDir, recursive: true); } catch { }
                }
                Directory.CreateDirectory(_scriptsFilesDir);

                if (files != null)
                {
                    for (int i = 0; i < files.Count; i++)
                    {
                        ScriptFileContentDto file = files[i];
                        if (file == null || file.IsDeleted)
                            continue;

                        if (!TryResolveScriptPath(file.RelativePath, out string normalizedRel, out string fullPath))
                            continue;

                        string content = file.ContentUtf8 ?? string.Empty;
                        string sha = ComputeSha256(content);
                        int byteLen = Encoding.UTF8.GetByteCount(content);
                        int rev = file.Revision > 0 ? file.Revision : 1;
                        string author = !string.IsNullOrWhiteSpace(file.LastAuthor)
                            ? file.LastAuthor
                            : (seededBy ?? string.Empty);

                        WriteTextAtomic(fullPath, content);

                        _scripts[normalizedRel] = new ScriptManifestEntry
                        {
                            RelativePath = normalizedRel,
                            Sha256 = sha,
                            Revision = rev,
                            ByteLength = byteLen,
                            LastAuthor = author
                        };
                    }
                }

                SaveScriptsManifestInternal();
                _meta.ProtocolVersion = ProtocolConstants.ProtocolVersion;
                _meta.LastUpdatedUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(seededBy))
                    _meta.SeededBy = seededBy;
                SaveMetaInternal();
            }
        }

        public ScriptManifestPacket BuildScriptManifest(Func<string, string[]> activeEditorsResolver)
        {
            lock (_lock)
            {
                var packet = new ScriptManifestPacket();
                foreach (ScriptManifestEntry entry in _scripts.Values.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
                {
                    string[] editors = activeEditorsResolver != null
                        ? (activeEditorsResolver(entry.RelativePath) ?? Array.Empty<string>())
                        : Array.Empty<string>();

                    packet.Files.Add(new ScriptFileEntryDto
                    {
                        RelativePath = entry.RelativePath,
                        Sha256 = entry.Sha256,
                        Revision = entry.Revision,
                        ByteLength = entry.ByteLength,
                        LastAuthor = entry.LastAuthor,
                        ActiveEditors = editors
                    });
                }
                return packet;
            }
        }

        public bool TryCommitScript(
            ScriptCommitRequestPacket req,
            string authorName,
            out ScriptCommittedPacket committed,
            out ScriptCommitConflictPacket conflict)
        {
            committed = null;
            conflict = null;

            if (req == null || !TryResolveScriptPath(req.RelativePath, out string normalizedRel, out string fullPath))
                return false;

            lock (_lock)
            {
                EnsureDirectories();

                string hostSha = string.Empty;
                int hostRev = 0;
                string lastAuthor = string.Empty;
                string hostContent = string.Empty;

                if (_scripts.TryGetValue(normalizedRel, out ScriptManifestEntry existing))
                {
                    hostSha = existing.Sha256 ?? string.Empty;
                    hostRev = existing.Revision;
                    lastAuthor = existing.LastAuthor ?? string.Empty;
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
                    conflict = new ScriptCommitConflictPacket
                    {
                        RelativePath = normalizedRel,
                        HostSha256 = hostSha,
                        HostRevision = hostRev,
                        HostContentUtf8 = hostContent,
                        LastAuthor = lastAuthor
                    };
                    return false;
                }

                int newRev = hostRev + 1;
                string newSha;
                string author = authorName ?? string.Empty;

                if (req.IsDeleted)
                {
                    newSha = string.Empty;
                    if (File.Exists(fullPath))
                        File.Delete(fullPath);
                    _scripts.Remove(normalizedRel);
                }
                else
                {
                    string content = req.ContentUtf8 ?? string.Empty;
                    newSha = ComputeSha256(content);
                    WriteTextAtomic(fullPath, content);

                    _scripts[normalizedRel] = new ScriptManifestEntry
                    {
                        RelativePath = normalizedRel,
                        Sha256 = newSha,
                        Revision = newRev,
                        ByteLength = Encoding.UTF8.GetByteCount(content),
                        LastAuthor = author
                    };
                }

                SaveScriptsManifestInternal();
                _meta.ProtocolVersion = ProtocolConstants.ProtocolVersion;
                _meta.LastUpdatedUtc = DateTime.UtcNow;
                SaveMetaInternal();

                committed = new ScriptCommittedPacket
                {
                    RelativePath = normalizedRel,
                    NewSha256 = newSha,
                    NewRevision = newRev,
                    ContentUtf8 = req.IsDeleted ? null : (req.ContentUtf8 ?? string.Empty),
                    IsDeleted = req.IsDeleted,
                    AuthorName = author
                };
                return true;
            }
        }

        public List<ScriptFileContentDto> ReadScriptsForPull(string[] relativePaths)
        {
            lock (_lock)
            {
                string[] paths = relativePaths;
                if (paths == null || paths.Length == 0)
                    paths = _scripts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();

                var result = new List<ScriptFileContentDto>(paths.Length);
                for (int i = 0; i < paths.Length; i++)
                {
                    if (!TryResolveScriptPath(paths[i], out string normalizedRel, out string fullPath))
                        continue;

                    bool exists = _scripts.TryGetValue(normalizedRel, out ScriptManifestEntry entry) && File.Exists(fullPath);
                    string content = exists ? File.ReadAllText(fullPath, Encoding.UTF8) : null;
                    string sha = exists ? (string.IsNullOrEmpty(entry.Sha256) ? ComputeSha256(content) : entry.Sha256) : string.Empty;

                    result.Add(new ScriptFileContentDto
                    {
                        RelativePath = normalizedRel,
                        Sha256 = sha,
                        Revision = exists ? Math.Max(1, entry.Revision) : 1,
                        ContentUtf8 = content,
                        IsDeleted = !exists,
                        LastAuthor = exists ? (entry.LastAuthor ?? string.Empty) : string.Empty
                    });
                }
                return result;
            }
        }

        public void ResetAll()
        {
            lock (_lock)
            {
                _scenes.Clear();
                _journalFrames.Clear();
                _scripts.Clear();
                _meta = new RoomMetaData
                {
                    ProtocolVersion = ProtocolConstants.ProtocolVersion,
                    LastUpdatedUtc = DateTime.UtcNow,
                    SeededBy = string.Empty,
                    SnapshotCount = 0,
                    JournalCount = 0
                };

                if (Directory.Exists(_snapshotDir))
                {
                    try { Directory.Delete(_snapshotDir, recursive: true); } catch { }
                }

                if (Directory.Exists(_scriptsDir))
                {
                    try { Directory.Delete(_scriptsDir, recursive: true); } catch { }
                }

                if (File.Exists(_journalPath))
                {
                    try { File.Delete(_journalPath); } catch { }
                }

                EnsureDirectories();
                SaveMetaInternal();
            }
        }

        public (int SceneCount, int JournalCount, int ScriptCount, string SeededBy, DateTime? LastUpdatedUtc) GetSummary()
        {
            lock (_lock)
            {
                return (_scenes.Count, _journalFrames.Count, _scripts.Count, _meta.SeededBy ?? string.Empty, _meta.LastUpdatedUtc);
            }
        }

        private void EnsureDirectories()
        {
            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(_snapshotDir);
            Directory.CreateDirectory(_scriptsDir);
            Directory.CreateDirectory(_scriptsFilesDir);
        }

        private string GetSceneBinPath(Guid sceneId)
        {
            return Path.Combine(_snapshotDir, $"{sceneId:D}.scene.bin");
        }

        private void SaveScriptsManifestInternal()
        {
            List<ScriptManifestEntry> list = _scripts.Values
                .OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            WriteTextAtomic(_scriptsManifestPath, JsonSerializer.Serialize(list, JsonOptions));
        }

        private void SaveMetaInternal()
        {
            WriteTextAtomic(_metaPath, JsonSerializer.Serialize(_meta, JsonOptions));
        }

        private bool TryResolveScriptPath(string relativePath, out string normalizedRel, out string fullPath)
        {
            normalizedRel = null;
            fullPath = null;

            if (string.IsNullOrWhiteSpace(relativePath))
                return false;

            string cleaned = relativePath.Replace('\\', '/').Trim();
            while (cleaned.StartsWith("/", StringComparison.Ordinal))
                cleaned = cleaned.Substring(1);

            if (string.IsNullOrEmpty(cleaned) || Path.IsPathRooted(cleaned))
                return false;

            string[] segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return false;

            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i] == "." || segments[i] == "..")
                    return false;
            }

            string candidate = Path.GetFullPath(Path.Combine(_scriptsFilesDir, string.Join(Path.DirectorySeparatorChar, segments)));
            if (!candidate.StartsWith(_scriptsFilesDirWithSep, StringComparison.OrdinalIgnoreCase))
                return false;

            normalizedRel = string.Join("/", segments);
            fullPath = candidate;
            return true;
        }

        private static string ComputeSha256(string text)
        {
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
            byte[] bytes = Encoding.UTF8.GetBytes(normalized);
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static void WriteBytesAtomic(string targetPath, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = targetPath + ".tmp";
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, targetPath, overwrite: true);
        }

        private static void WriteTextAtomic(string targetPath, string content)
        {
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = targetPath + ".tmp";
            File.WriteAllText(tmpPath, content ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, targetPath, overwrite: true);
        }

        private static int ReadExactOrZero(Stream stream, byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(buffer, offset + total, count - total);
                if (read == 0)
                    return total;
                total += read;
            }
            return total;
        }
    }
}
