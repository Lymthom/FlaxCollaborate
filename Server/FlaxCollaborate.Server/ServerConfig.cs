using System;
using System.IO;
using System.Text.Json;

namespace FlaxCollaborate.Server
{
    public sealed class ServerConfig
    {
        public string BindAddress { get; set; } = "0.0.0.0";
        public int Port { get; set; } = 25874;
        public string Password { get; set; } = string.Empty;
        public string DataDir { get; set; } = "./data";
        public int CheckpointIntervalSeconds { get; set; } = 60;
        public int CheckpointDeltaThreshold { get; set; } = 50;
        public int HeartbeatIntervalMs { get; set; } = 5000;
        public int HeartbeatTimeoutMs { get; set; } = 15000;

        public static ServerConfig Load(string[] args, out bool showHelp)
        {
            showHelp = false;
            args ??= Array.Empty<string>();

            string explicitConfigPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase))
                {
                    showHelp = true;
                }
                else if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    explicitConfigPath = args[++i];
                }
                else if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
                {
                    explicitConfigPath = arg.Substring("--config=".Length);
                }
            }

            ServerConfig config = new ServerConfig();
            string configPath = ResolveConfigPath(explicitConfigPath);
            if (!string.IsNullOrEmpty(configPath))
            {
                if (!File.Exists(configPath))
                    throw new FileNotFoundException($"Config file not found: {configPath}", configPath);

                string json = File.ReadAllText(configPath);
                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                ServerConfig loaded = JsonSerializer.Deserialize<ServerConfig>(json, options);
                if (loaded != null)
                    config = loaded;
            }

            ApplyEnvironmentVariables(config);

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase))
                {
                    showHelp = true;
                    continue;
                }

                if (TryReadOption(args, ref i, "--config", out _))
                    continue;

                if (TryReadOption(args, ref i, "--bind", out string bind))
                {
                    config.BindAddress = string.IsNullOrWhiteSpace(bind) ? "0.0.0.0" : bind.Trim();
                }
                else if (TryReadOption(args, ref i, "--port", out string portStr) && int.TryParse(portStr, out int port))
                {
                    config.Port = port;
                }
                else if (TryReadOption(args, ref i, "--password", out string password))
                {
                    config.Password = password ?? string.Empty;
                }
                else if (TryReadOption(args, ref i, "--data-dir", out string dataDir))
                {
                    config.DataDir = string.IsNullOrWhiteSpace(dataDir) ? "./data" : dataDir;
                }
                else if (TryReadOption(args, ref i, "--checkpoint-interval", out string cpInterval) && int.TryParse(cpInterval, out int cpSeconds))
                {
                    config.CheckpointIntervalSeconds = Math.Max(0, cpSeconds);
                }
                else if (TryReadOption(args, ref i, "--checkpoint-deltas", out string cpDeltas) && int.TryParse(cpDeltas, out int cpThreshold))
                {
                    config.CheckpointDeltaThreshold = Math.Max(0, cpThreshold);
                }
                else if (TryReadOption(args, ref i, "--heartbeat-interval", out string hbInterval) && int.TryParse(hbInterval, out int hbMs))
                {
                    config.HeartbeatIntervalMs = Math.Max(500, hbMs);
                }
                else if (TryReadOption(args, ref i, "--heartbeat-timeout", out string hbTimeout) && int.TryParse(hbTimeout, out int hbTimeoutMs))
                {
                    config.HeartbeatTimeoutMs = Math.Max(1000, hbTimeoutMs);
                }
            }

            config.BindAddress = string.IsNullOrWhiteSpace(config.BindAddress) ? "0.0.0.0" : config.BindAddress.Trim();
            config.Password ??= string.Empty;
            config.DataDir = string.IsNullOrWhiteSpace(config.DataDir) ? "./data" : config.DataDir;
            return config;
        }

        private static void ApplyEnvironmentVariables(ServerConfig config)
        {
            string bind = Environment.GetEnvironmentVariable("FLAX_COLLAB_BIND");
            if (!string.IsNullOrWhiteSpace(bind))
                config.BindAddress = bind.Trim();

            if (int.TryParse(Environment.GetEnvironmentVariable("FLAX_COLLAB_PORT"), out int port) && port > 0 && port <= 65535)
                config.Port = port;

            string password = Environment.GetEnvironmentVariable("FLAX_COLLAB_PASSWORD");
            if (password != null)
                config.Password = password;

            string dataDir = Environment.GetEnvironmentVariable("FLAX_COLLAB_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(dataDir))
                config.DataDir = dataDir.Trim();

            if (int.TryParse(Environment.GetEnvironmentVariable("FLAX_COLLAB_CHECKPOINT_INTERVAL"), out int cpInterval) && cpInterval >= 0)
                config.CheckpointIntervalSeconds = cpInterval;

            if (int.TryParse(Environment.GetEnvironmentVariable("FLAX_COLLAB_CHECKPOINT_DELTAS"), out int cpDeltas) && cpDeltas >= 0)
                config.CheckpointDeltaThreshold = cpDeltas;

            if (int.TryParse(Environment.GetEnvironmentVariable("FLAX_COLLAB_HEARTBEAT_INTERVAL"), out int hbInterval) && hbInterval > 0)
                config.HeartbeatIntervalMs = hbInterval;

            if (int.TryParse(Environment.GetEnvironmentVariable("FLAX_COLLAB_HEARTBEAT_TIMEOUT"), out int hbTimeout) && hbTimeout > 0)
                config.HeartbeatTimeoutMs = hbTimeout;
        }

        private static string ResolveConfigPath(string explicitConfigPath)
        {
            if (!string.IsNullOrWhiteSpace(explicitConfigPath))
                return Path.GetFullPath(explicitConfigPath);

            string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "server.config.json");
            if (File.Exists(cwdCandidate))
                return cwdCandidate;

            string baseCandidate = Path.Combine(AppContext.BaseDirectory, "server.config.json");
            if (File.Exists(baseCandidate))
                return baseCandidate;

            return null;
        }

        private static bool TryReadOption(string[] args, ref int index, string flag, out string value)
        {
            string arg = args[index];
            if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < args.Length)
                {
                    value = args[++index];
                    return true;
                }
                value = null;
                return false;
            }

            string prefix = flag + "=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg.Substring(prefix.Length);
                return true;
            }

            value = null;
            return false;
        }
    }
}
