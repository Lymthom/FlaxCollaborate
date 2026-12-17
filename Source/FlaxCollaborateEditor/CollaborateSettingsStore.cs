using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate
{
    /// <summary>
    /// Persists local Team Create connection settings per project outside the Git repository.
    /// </summary>
    public static class CollaborateSettingsStore
    {
        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        /// <summary>
        /// Gets the default per-user local settings file path.
        /// </summary>
        public static string GetDefaultFilePath()
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(baseDir))
                return null;

            return Path.Combine(baseDir, "FlaxCollaborate", "settings.json");
        }

        /// <summary>
        /// Loads saved connection settings for <paramref name="projectPath"/>, falling back to the last saved settings or defaults.
        /// </summary>
        public static SessionConfig Load(string filePath, string projectPath, string fallbackUsername, out bool rememberPassword)
        {
            return Load(filePath, projectPath, fallbackUsername, out rememberPassword, out _, out _);
        }

        /// <summary>
        /// Loads saved connection and workflow settings for <paramref name="projectPath"/>, falling back to the last saved settings or defaults.
        /// </summary>
        public static SessionConfig Load(
            string filePath,
            string projectPath,
            string fallbackUsername,
            out bool rememberPassword,
            out bool syncScriptDrafts,
            out bool pushAfterPublish)
        {
            string defaultUser = !string.IsNullOrWhiteSpace(fallbackUsername) ? fallbackUsername.Trim() : "User";
            rememberPassword = true;
            syncScriptDrafts = false;
            pushAfterPublish = true;

            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return new SessionConfig { Username = defaultUser };

            try
            {
                string json = File.ReadAllText(filePath);
                SettingsDocument doc = JsonSerializer.Deserialize<SettingsDocument>(json, ReadOptions);
                if (doc == null)
                    return new SessionConfig { Username = defaultUser };

                SavedSessionEntry entry = null;
                string projectKey = NormalizeProjectKey(projectPath);
                if (!string.IsNullOrEmpty(projectKey) && doc.Projects != null)
                {
                    StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    foreach (var kvp in doc.Projects)
                    {
                        string normalizedKey = NormalizeProjectKey(kvp.Key);
                        if (!string.IsNullOrEmpty(normalizedKey) && comparer.Equals(normalizedKey, projectKey))
                        {
                            entry = kvp.Value;
                            break;
                        }
                    }
                }

                entry ??= doc.Last;
                if (entry == null)
                    return new SessionConfig { Username = defaultUser };

                NetColor fallbackColor = SessionConfig.GenerateDistinctColor(0);
                float r = SanitizeChannel(entry.ColorR, fallbackColor.R);
                float g = SanitizeChannel(entry.ColorG, fallbackColor.G);
                float b = SanitizeChannel(entry.ColorB, fallbackColor.B);
                float a = SanitizeAlpha(entry.ColorA, 1.0f);

                rememberPassword = entry.RememberPassword;
                syncScriptDrafts = entry.SyncScriptDrafts;
                pushAfterPublish = entry.PushAfterPublish;
                return new SessionConfig
                {
                    Username = string.IsNullOrWhiteSpace(entry.Username) ? defaultUser : entry.Username.Trim(),
                    Host = string.IsNullOrWhiteSpace(entry.Host) ? "127.0.0.1" : entry.Host.Trim(),
                    Port = entry.Port >= 1 && entry.Port <= 65535 ? entry.Port : 25874,
                    Color = new NetColor(r, g, b, a),
                    Password = rememberPassword ? (entry.Password ?? string.Empty) : string.Empty
                };
            }
            catch
            {
                rememberPassword = true;
                syncScriptDrafts = false;
                pushAfterPublish = true;
                return new SessionConfig { Username = defaultUser };
            }
        }

        /// <summary>
        /// Saves connection settings atomically for <paramref name="projectPath"/> and updates the global fallback entry.
        /// </summary>
        public static void Save(
            string filePath,
            string projectPath,
            SessionConfig config,
            bool rememberPassword,
            bool syncScriptDrafts = false,
            bool pushAfterPublish = true)
        {
            if (string.IsNullOrEmpty(filePath) || config == null)
                return;

            StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var projects = new Dictionary<string, SavedSessionEntry>(comparer);

            SettingsDocument doc = null;
            if (File.Exists(filePath))
            {
                try
                {
                    string existingJson = File.ReadAllText(filePath);
                    doc = JsonSerializer.Deserialize<SettingsDocument>(existingJson, ReadOptions);
                }
                catch
                {
                    doc = null;
                }
            }

            if (doc?.Projects != null)
            {
                foreach (var kvp in doc.Projects)
                {
                    string key = NormalizeProjectKey(kvp.Key);
                    if (!string.IsNullOrEmpty(key) && kvp.Value != null)
                        projects[key] = kvp.Value;
                }
            }

            NetColor fallbackColor = SessionConfig.GenerateDistinctColor(0);
            var entry = new SavedSessionEntry
            {
                Username = string.IsNullOrWhiteSpace(config.Username) ? "User" : config.Username.Trim(),
                ColorR = SanitizeChannel(config.Color.R, fallbackColor.R),
                ColorG = SanitizeChannel(config.Color.G, fallbackColor.G),
                ColorB = SanitizeChannel(config.Color.B, fallbackColor.B),
                ColorA = SanitizeAlpha(config.Color.A, 1.0f),
                Host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim(),
                Port = config.Port >= 1 && config.Port <= 65535 ? config.Port : 25874,
                RememberPassword = rememberPassword,
                Password = rememberPassword ? (config.Password ?? string.Empty) : string.Empty,
                SyncScriptDrafts = syncScriptDrafts,
                PushAfterPublish = pushAfterPublish
            };

            doc = new SettingsDocument
            {
                Version = 1,
                Last = entry,
                Projects = projects
            };

            string projectKey = NormalizeProjectKey(projectPath);
            if (!string.IsNullOrEmpty(projectKey))
                doc.Projects[projectKey] = entry;

            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                string outputJson = JsonSerializer.Serialize(doc, WriteOptions);
                File.WriteAllText(tmpPath, outputJson);
                File.Move(tmpPath, filePath, overwrite: true);

                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    catch
                    {
                        // Best-effort permission restriction on POSIX.
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                    // Ignore temp cleanup failures.
                }
            }
        }

        private static string NormalizeProjectKey(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return null;

            string trimmed = projectPath.Trim();
            string full;
            try
            {
                full = Path.GetFullPath(trimmed);
            }
            catch
            {
                full = trimmed;
            }

            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
        }

        private static float SanitizeChannel(float value, float fallback)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return fallback;
            return Math.Clamp(value, 0.0f, 1.0f);
        }

        private static float SanitizeAlpha(float value, float fallback)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return fallback;
            float clamped = Math.Clamp(value, 0.0f, 1.0f);
            return clamped <= 0.0f ? fallback : clamped;
        }

        private sealed class SettingsDocument
        {
            public int Version { get; set; } = 1;
            public SavedSessionEntry Last { get; set; }
            public Dictionary<string, SavedSessionEntry> Projects { get; set; } = new Dictionary<string, SavedSessionEntry>();
        }

        private sealed class SavedSessionEntry
        {
            public string Username { get; set; } = "User";
            public float ColorR { get; set; }
            public float ColorG { get; set; }
            public float ColorB { get; set; }
            public float ColorA { get; set; } = 1.0f;
            public string Host { get; set; } = "127.0.0.1";
            public int Port { get; set; } = 25874;
            public bool RememberPassword { get; set; } = true;
            public string Password { get; set; } = string.Empty;
            public bool SyncScriptDrafts { get; set; } = false;
            public bool PushAfterPublish { get; set; } = true;
        }
    }
}
