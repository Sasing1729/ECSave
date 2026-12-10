using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ECSave.Editor
{
    internal sealed class SchemaBaselineUnavailableException : ArgumentException
    {
        internal SchemaBaselineUnavailableException(string message, Exception inner = null) : base(message, inner) { }
    }

    internal static class SchemaGit
    {
        internal static string ReadCommittedLock(string project, string lockPath, string reference, bool allowMissingHeadLock)
        {
            var (root, path) = Locate(project, lockPath);
            var commit = Run(root, "rev-parse", "--verify", "--end-of-options", reference + "^{commit}");
            if (commit.Exit != 0)
            {
                if (reference == "HEAD" && IsUnborn(root))
                {
                    if (allowMissingHeadLock) return null;
                    throw new SchemaBaselineUnavailableException("No commit containing a baseline lock is available.");
                }
                throw new ArgumentException($"Cannot resolve comparison reference '{reference}'. Specify a Git commit or lock file with --baseline.");
            }
            string hash = commit.Output.Trim();
            var files = Run(root, "--literal-pathspecs", "ls-tree", "--name-only", hash, "--", path);
            if (files.Exit != 0)
                throw new ArgumentException($"Cannot inspect the lock at Git reference '{reference}'. {files.Error.Trim()}");
            if (files.Output.Length == 0 && allowMissingHeadLock) return null;
            if (files.Output.Length == 0)
                throw new SchemaBaselineUnavailableException($"No lock exists at Git reference '{reference}'.");
            var content = Run(root, "show", hash + ":" + path);
            if (content.Exit != 0)
                throw new ArgumentException($"Cannot read '{path}' at Git reference '{reference}'. Specify an existing comparison with --baseline.");
            return content.Output;
        }

        internal static bool HasUncommittedLock(string project, string lockPath)
        {
            var (root, path) = Locate(project, lockPath);
            var status = Run(root, "--literal-pathspecs", "status", "--porcelain", "-z", "--untracked-files=all", "--", path);
            if (status.Exit != 0)
                throw new ArgumentException($"Cannot inspect the commit status of '{path}'. {status.Error.Trim()}");
            var committed = Run(root, "--literal-pathspecs", "ls-tree", "--name-only", "HEAD", "--", path);
            return status.Output.Length != 0 || committed.Exit != 0 || committed.Output.Length == 0;
        }

        internal static (string Ancestor, string First, string Second) ReadMergeLocks(string project, string lockPath)
        {
            var (root, path) = Locate(project, lockPath);
            var ancestor = Run(root, "show", ":1:" + path);
            var first = Run(root, "show", ":2:" + path);
            var second = Run(root, "show", ":3:" + path);
            if (first.Exit != 0 || second.Exit != 0)
                throw new SchemaUpdateException("ECSS004", "The Git merge stages are unavailable. Restore the unresolved merge stages to verify the conflicting values.", 2);
            return (ancestor.Exit == 0 ? ancestor.Output : null, first.Output, second.Output);
        }

        private static bool IsUnborn(string root)
        {
            var branch = Run(root, "symbolic-ref", "--quiet", "HEAD");
            return branch.Exit == 0 && Run(root, "show-ref", "--verify", "--quiet", branch.Output.Trim()).Exit == 1;
        }

        private static (string Root, string Path) Locate(string project, string lockPath)
        {
            var result = Run(project, "rev-parse", "--show-toplevel");
            if (result.Exit != 0)
                throw new SchemaBaselineUnavailableException("No Git working tree could be found. Specify a lock file as the comparison baseline.");
            string root = result.Output.TrimEnd('\r', '\n');
            string relative = Path.GetRelativePath(root, lockPath).Replace(Path.DirectorySeparatorChar, '/');
            if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new ArgumentException($"'{lockPath}' is outside the Git working tree.");
            return (root, relative);
        }

        private static (int Exit, string Output, string Error) Run(string directory, params string[] arguments)
        {
            var start = new ProcessStartInfo("git", string.Join(" ", arguments.Select(QuoteArgument)))
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            Process process;
            try { process = Process.Start(start); }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new SchemaBaselineUnavailableException("Git is unavailable. Install Git or specify a lock file as the comparison baseline.", error);
            }
            using (process)
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
            }
        }

        private static string QuoteArgument(string argument)
        {
            string quotesEscaped = Regex.Replace(argument, "(\\\\*)\"", "$1$1\\\"");
            return "\"" + Regex.Replace(quotesEscaped, "(\\\\+)$", "$1$1") + "\"";
        }
    }
}
