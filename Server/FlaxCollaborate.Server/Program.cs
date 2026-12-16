using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlaxCollaborate.Networking;

namespace FlaxCollaborate.Server
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            ServerConfig config;
            bool showHelp;
            try
            {
                config = ServerConfig.Load(args, out showHelp);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to load server configuration: {ex.Message}");
                return 1;
            }

            if (showHelp)
            {
                PrintUsage();
                return 0;
            }

            using var shutdownEvent = new ManualResetEventSlim(false);
            using var server = new DedicatedRoomServer();

            (bool success, string error) = await server.StartAsync(config).ConfigureAwait(false);
            if (!success)
            {
                Console.Error.WriteLine($"Failed to start server: {error}");
                return 1;
            }

            int stopRequested = 0;
            void TriggerShutdown(string reason)
            {
                if (Interlocked.Exchange(ref stopRequested, 1) != 0)
                    return;
                server.Stop(reason);
                shutdownEvent.Set();
            }

            Console.CancelKeyPress += (sender, e) =>
            {
                e.Cancel = true;
                TriggerShutdown("SIGINT/Ctrl+C");
            };

            AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
            {
                TriggerShutdown("ProcessExit");
            };

            if (Console.IsInputRedirected)
            {
                shutdownEvent.Wait();
            }
            else
            {
                Console.WriteLine("Type 'help' for admin commands.");
                RunInteractiveLoop(server, shutdownEvent, TriggerShutdown);
            }

            TriggerShutdown("Server shutting down");
            return 0;
        }

        private static void RunInteractiveLoop(
            DedicatedRoomServer server,
            ManualResetEventSlim shutdownEvent,
            Action<string> triggerShutdown)
        {
            while (!shutdownEvent.IsSet && server.IsRunning)
            {
                string line;
                try
                {
                    line = Console.ReadLine();
                }
                catch
                {
                    break;
                }

                if (line == null)
                {
                    shutdownEvent.Wait();
                    break;
                }

                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                string[] parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                string cmd = parts[0].ToLowerInvariant();
                string arg = parts.Length > 1 ? parts[1].Trim() : string.Empty;

                switch (cmd)
                {
                    case "help":
                    case "?":
                        PrintAdminHelp();
                        break;

                    case "status":
                        Console.WriteLine(server.GetStatusSummary());
                        break;

                    case "users":
                        IReadOnlyList<CollaboratorInfo> users = server.GetUsersSnapshot();
                        if (users.Count == 0)
                        {
                            Console.WriteLine("No connected users.");
                        }
                        else
                        {
                            foreach (CollaboratorInfo u in users)
                                Console.WriteLine($"  #{u.Id}: {u.Name} [{u.Status}] (ping {u.LastPingMs} ms)");
                        }
                        break;

                    case "kick":
                        if (string.IsNullOrWhiteSpace(arg))
                        {
                            Console.WriteLine("Usage: kick <id|name>");
                        }
                        else if (int.TryParse(arg, out int userId))
                        {
                            if (!server.KickUser(userId))
                                Console.WriteLine($"No user with ID {userId}.");
                        }
                        else
                        {
                            if (!server.KickUserByName(arg))
                                Console.WriteLine($"No user named '{arg}'.");
                        }
                        break;

                    case "checkpoint":
                        if (!server.RequestCheckpoint("Admin checkpoint"))
                            Console.WriteLine("No connected users available for checkpoint.");
                        break;

                    case "reset":
                        server.ResetState();
                        break;

                    case "quit":
                    case "exit":
                    case "stop":
                        triggerShutdown("Admin quit");
                        return;

                    default:
                        Console.WriteLine($"Unknown command '{cmd}'. Type 'help' for available commands.");
                        break;
                }
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("FlaxCollaborate Dedicated Server");
            Console.WriteLine("Usage: FlaxCollaborate.Server [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --config <path>              Path to JSON config file (default: server.config.json in CWD or app dir)");
            Console.WriteLine("  --bind <ip>                  Bind IP address (default: 0.0.0.0)");
            Console.WriteLine("  --port <port>                TCP port (default: 25874)");
            Console.WriteLine("  --password <password>        Optional room password (default: empty)");
            Console.WriteLine("  --data-dir <dir>             Room persistence directory (default: ./data)");
            Console.WriteLine("  --checkpoint-interval <sec>  Periodic checkpoint interval in seconds (default: 60)");
            Console.WriteLine("  --checkpoint-deltas <count>  Journal delta threshold for checkpoint (default: 50)");
            Console.WriteLine("  --heartbeat-interval <ms>    Heartbeat ping interval in ms (default: 5000)");
            Console.WriteLine("  --heartbeat-timeout <ms>     Heartbeat timeout in ms (default: 15000)");
            Console.WriteLine("  -h, --help                   Show this help message");
        }

        private static void PrintAdminHelp()
        {
            Console.WriteLine("Admin commands:");
            Console.WriteLine("  help              Show this list");
            Console.WriteLine("  status            Show server and room persistence summary");
            Console.WriteLine("  users             List connected users");
            Console.WriteLine("  kick <id|name>    Kick a user by ID or username");
            Console.WriteLine("  checkpoint        Request a scene snapshot checkpoint from a connected client");
            Console.WriteLine("  reset             Clear persisted snapshot, journal, and scripts on disk");
            Console.WriteLine("  quit              Stop the server and exit");
        }
    }
}
