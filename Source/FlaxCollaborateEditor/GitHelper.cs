using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace FlaxCollaborate
{
    /// <summary>
    /// Relationship between the local Git HEAD commit and the server's scene base commit.
    /// </summary>
    public enum GitCommitRelation
    {
        Unknown,
        Same,
        LocalAhead,
        LocalBehind,
        Diverged,
        RemoteCommitMissing
    }

    /// <summary>
    /// Snapshot of a local Git working tree state.
    /// </summary>
    public sealed class GitRepoState
    {
        public bool IsGitRepo { get; set; }
        public string RepoRoot { get; set; } = string.Empty;
        public string Branch { get; set; } = string.Empty;
        public string CommitSha { get; set; } = string.Empty;
        public string ShortSha => GitHelper.ShortenSha(CommitSha);
        public List<string> DirtyPaths { get; set; } = new List<string>();
    }

    /// <summary>
    /// Result of a scene publish or fast-forward pull Git operation.
    /// </summary>
    public sealed class GitOperationResult
    {
        public bool Success { get; set; }
        public bool Pushed { get; set; }
        public bool NothingToCommit { get; set; }
        public string CommitSha { get; set; } = string.Empty;
        public string Branch { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// Non-interactive Git helper for scene-only commits, commit ancestry checks, and safe fast-forward pulls.
    /// </summary>
    public static class GitHelper
    {
        private const int QuickTimeoutMs = 4000;
        private const int NetworkTimeoutMs = 25000;

        public static string ShortenSha(string sha)
        {
            if (string.IsNullOrWhiteSpace(sha))
                return string.Empty;
            string trimmed = sha.Trim();
            return trimmed.Length <= 7 ? trimmed : trimmed.Substring(0, 7);
        }

        public static GitRepoState InspectRepo(string workingDirectory)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
                return new GitRepoState();

            var top = RunGit(workingDirectory, QuickTimeoutMs, new[] { "rev-parse", "--show-toplevel" });
            if (top.ExitCode != 0 || string.IsNullOrWhiteSpace(top.Stdout))
                return new GitRepoState();

            string root = Path.GetFullPath(top.Stdout.Trim());
            var branchRes = RunGit(root, QuickTimeoutMs, new[] { "rev-parse", "--abbrev-ref", "HEAD" });
            var headRes = RunGit(root, QuickTimeoutMs, new[] { "rev-parse", "HEAD" });
            var statusRes = RunGit(root, QuickTimeoutMs, new[] { "-c", "core.quotepath=false", "status", "--porcelain" });

            return new GitRepoState
            {
                IsGitRepo = true,
                RepoRoot = root,
                Branch = branchRes.ExitCode == 0 ? branchRes.Stdout.Trim() : string.Empty,
                CommitSha = headRes.ExitCode == 0 ? headRes.Stdout.Trim() : string.Empty,
                DirtyPaths = statusRes.ExitCode == 0 ? ParsePorcelainPaths(statusRes.Stdout, includeUntracked: true) : new List<string>()
            };
        }

        public static GitCommitRelation CompareCommits(string repoRoot, string localSha, string remoteSha)
        {
            if (string.IsNullOrWhiteSpace(repoRoot) ||
                string.IsNullOrWhiteSpace(localSha) ||
                string.IsNullOrWhiteSpace(remoteSha))
            {
                return GitCommitRelation.Unknown;
            }

            string localTrim = localSha.Trim();
            string remoteTrim = remoteSha.Trim();
            if (string.Equals(localTrim, remoteTrim, StringComparison.OrdinalIgnoreCase))
                return GitCommitRelation.Same;

            var existsRes = RunGit(repoRoot, QuickTimeoutMs, new[] { "cat-file", "-e", $"{remoteTrim}^{{commit}}" });
            if (existsRes.ExitCode != 0)
                return GitCommitRelation.RemoteCommitMissing;

            bool localIsAncestor = RunGit(repoRoot, QuickTimeoutMs, new[] { "merge-base", "--is-ancestor", localTrim, remoteTrim }).ExitCode == 0;
            bool remoteIsAncestor = RunGit(repoRoot, QuickTimeoutMs, new[] { "merge-base", "--is-ancestor", remoteTrim, localTrim }).ExitCode == 0;

            if (localIsAncestor && remoteIsAncestor)
                return GitCommitRelation.Same;
            if (localIsAncestor)
                return GitCommitRelation.LocalBehind;
            if (remoteIsAncestor)
                return GitCommitRelation.LocalAhead;
            return GitCommitRelation.Diverged;
        }

        public static List<string> ToRepoRelativePaths(string repoRoot, IEnumerable<string> fullPaths)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(repoRoot) || fullPaths == null)
                return result;

            string root = Path.GetFullPath(repoRoot);
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (string raw in fullPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string full;
                try
                {
                    full = Path.GetFullPath(raw.Trim());
                }
                catch
                {
                    continue;
                }

                if (!File.Exists(full) && !Directory.Exists(full))
                    continue;

                string rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." || rel.StartsWith("../", StringComparison.Ordinal))
                    continue;

                if (seen.Add(rel))
                    result.Add(rel);
            }

            return result;
        }

        public static List<string> FindDirtyPaths(string repoRoot, IEnumerable<string> relativePaths, bool includeUntracked = true)
        {
            if (string.IsNullOrWhiteSpace(repoRoot) || relativePaths == null)
                return new List<string>();

            var args = new List<string> { "-c", "core.quotepath=false", "status", "--porcelain", "--" };
            int count = 0;
            foreach (string p in relativePaths)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    args.Add(p);
                    count++;
                }
            }

            if (count == 0)
                return new List<string>();

            var res = RunGit(repoRoot, QuickTimeoutMs, args);
            return res.ExitCode == 0 ? ParsePorcelainPaths(res.Stdout, includeUntracked) : new List<string>();
        }

        public static GitOperationResult PublishScenePaths(
            string repoRoot,
            IReadOnlyList<string> relativePaths,
            string commitMessage,
            IReadOnlyList<string> otherCollaborators,
            bool push)
        {
            if (string.IsNullOrWhiteSpace(repoRoot) || relativePaths == null || relativePaths.Count == 0)
            {
                return new GitOperationResult
                {
                    Success = false,
                    Message = "No scene paths available to publish."
                };
            }

            var currentState = InspectRepo(repoRoot);
            if (!currentState.IsGitRepo)
            {
                return new GitOperationResult
                {
                    Success = false,
                    Message = "Project folder is not a Git repository."
                };
            }

            var dirty = FindDirtyPaths(repoRoot, relativePaths, includeUntracked: true);
            if (dirty.Count == 0)
            {
                return new GitOperationResult
                {
                    Success = true,
                    NothingToCommit = true,
                    Branch = currentState.Branch,
                    CommitSha = currentState.CommitSha,
                    Message = "No scene changes to commit."
                };
            }

            var addArgs = new List<string> { "add", "-A", "--" };
            addArgs.AddRange(relativePaths);
            var addRes = RunGit(repoRoot, QuickTimeoutMs, addArgs);
            if (addRes.ExitCode != 0)
            {
                return new GitOperationResult
                {
                    Success = false,
                    Branch = currentState.Branch,
                    CommitSha = currentState.CommitSha,
                    Message = $"git add failed: {FirstLine(addRes.Stderr, addRes.Stdout)}"
                };
            }

            string subject = string.IsNullOrWhiteSpace(commitMessage)
                ? "Update scene via Team Create"
                : commitMessage.Trim();

            var msgBuilder = new StringBuilder(subject);
            if (otherCollaborators != null && otherCollaborators.Count > 0)
            {
                var names = otherCollaborators
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (names.Count > 0)
                {
                    msgBuilder.Append("\n\nCollaborators: ");
                    msgBuilder.Append(string.Join(", ", names));
                }
            }

            var commitArgs = new List<string> { "commit", "--only", "-m", msgBuilder.ToString(), "--" };
            commitArgs.AddRange(relativePaths);
            var commitRes = RunGit(repoRoot, QuickTimeoutMs, commitArgs);
            if (commitRes.ExitCode != 0)
            {
                return new GitOperationResult
                {
                    Success = false,
                    Branch = currentState.Branch,
                    CommitSha = currentState.CommitSha,
                    Message = $"git commit failed: {FirstLine(commitRes.Stderr, commitRes.Stdout)}"
                };
            }

            var updated = InspectRepo(repoRoot);
            if (push)
            {
                var pushRes = RunGit(repoRoot, NetworkTimeoutMs, new[] { "push" });
                if (pushRes.ExitCode != 0)
                {
                    return new GitOperationResult
                    {
                        Success = true,
                        Pushed = false,
                        Branch = updated.Branch,
                        CommitSha = updated.CommitSha,
                        Message = $"Committed {ShortenSha(updated.CommitSha)} locally, but git push failed: {FirstLine(pushRes.Stderr, pushRes.Stdout)}"
                    };
                }
            }

            return new GitOperationResult
            {
                Success = true,
                Pushed = push,
                Branch = updated.Branch,
                CommitSha = updated.CommitSha,
                Message = push
                    ? $"Committed and pushed {updated.Branch} @ {ShortenSha(updated.CommitSha)}."
                    : $"Committed {updated.Branch} @ {ShortenSha(updated.CommitSha)} locally."
            };
        }

        public static GitOperationResult DiscardPathsAndPullFastForward(
            string repoRoot,
            IReadOnlyList<string> trackedPathsToDiscard,
            bool allowDiscard)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                return new GitOperationResult { Success = false, Message = "Invalid repository path." };

            if (allowDiscard && trackedPathsToDiscard != null && trackedPathsToDiscard.Count > 0)
            {
                var checkoutArgs = new List<string> { "checkout", "--" };
                checkoutArgs.AddRange(trackedPathsToDiscard);
                var checkoutRes = RunGit(repoRoot, QuickTimeoutMs, checkoutArgs);
                if (checkoutRes.ExitCode != 0)
                {
                    return new GitOperationResult
                    {
                        Success = false,
                        Message = $"Failed to discard local scene edits: {FirstLine(checkoutRes.Stderr, checkoutRes.Stdout)}"
                    };
                }
            }

            var pullRes = RunGit(repoRoot, NetworkTimeoutMs, new[] { "pull", "--ff-only" });
            if (pullRes.ExitCode != 0)
            {
                return new GitOperationResult
                {
                    Success = false,
                    Message = $"git pull failed: {FirstLine(pullRes.Stderr, pullRes.Stdout)}"
                };
            }

            var updated = InspectRepo(repoRoot);
            return new GitOperationResult
            {
                Success = true,
                Branch = updated.Branch,
                CommitSha = updated.CommitSha,
                Message = $"Updated to {updated.Branch} @ {ShortenSha(updated.CommitSha)}."
            };
        }

        private static List<string> ParsePorcelainPaths(string stdout, bool includeUntracked)
        {
            var paths = new List<string>();
            if (string.IsNullOrEmpty(stdout))
                return paths;

            string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length < 4)
                    continue;

                if (!includeUntracked && line.StartsWith("??", StringComparison.Ordinal))
                    continue;

                string pathPart = line.Substring(3).Trim();
                int renameIdx = pathPart.IndexOf(" -> ", StringComparison.Ordinal);
                if (renameIdx >= 0)
                    pathPart = pathPart.Substring(renameIdx + 4).Trim();

                if (pathPart.Length >= 2 && pathPart[0] == '"' && pathPart[pathPart.Length - 1] == '"')
                    pathPart = pathPart.Substring(1, pathPart.Length - 2);

                pathPart = pathPart.Replace('\\', '/');
                if (!string.IsNullOrEmpty(pathPart))
                    paths.Add(pathPart);
            }

            return paths;
        }

        private static string FirstLine(string primary, string fallback = null)
        {
            string text = !string.IsNullOrWhiteSpace(primary) ? primary : fallback;
            if (string.IsNullOrWhiteSpace(text))
                return "Unknown error";

            int idx = text.IndexOfAny(new[] { '\r', '\n' });
            return (idx >= 0 ? text.Substring(0, idx) : text).Trim();
        }

        private static (int ExitCode, string Stdout, string Stderr) RunGit(string workingDirectory, int timeoutMs, IEnumerable<string> args)
        {
            try
            {
                var psi = new ProcessStartInfo("git")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = workingDirectory,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

                foreach (string arg in args)
                    psi.ArgumentList.Add(arg);

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (-1, string.Empty, "Failed to start git process.");

                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return (-1, string.Empty, "git command timed out.");
                }

                string stdout = outTask.GetAwaiter().GetResult();
                string stderr = errTask.GetAwaiter().GetResult();
                return (proc.ExitCode, stdout, stderr);
            }
            catch (Exception ex)
            {
                return (-1, string.Empty, ex.Message);
            }
        }
    }
}
