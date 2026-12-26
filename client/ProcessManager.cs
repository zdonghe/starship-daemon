using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace StarshipDaemon.Client
{
    internal sealed class ProcessManager
    {
        internal const string LaunchMutexName = @"Local\starship-daemon-launch";

        private readonly IProcessSystem _processSystem;
        private readonly ILaunchLock _launchLock;
        private readonly Func<string, string?> _getEnvironmentVariable;
        private readonly int _stopTimeoutMilliseconds;
        private readonly Action<int> _sleep;

        public ProcessManager(
            IProcessSystem processSystem,
            ILaunchLock launchLock,
            Func<string, string?>? getEnvironmentVariable = null,
            int stopTimeoutMilliseconds = 5000,
            Action<int>? sleep = null)
        {
            _processSystem = processSystem ?? throw new ArgumentNullException(nameof(processSystem));
            _launchLock = launchLock ?? throw new ArgumentNullException(nameof(launchLock));
            _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
            _stopTimeoutMilliseconds = stopTimeoutMilliseconds;
            _sleep = sleep ?? Thread.Sleep;
        }

        public bool StartIfNeeded(string daemonPath, string? currentDirectory, string? currentDriveRoot)
        {
            if (string.IsNullOrEmpty(daemonPath))
            {
                return false;
            }

            string processName = GetProcessName(daemonPath);

            using (_launchLock.Acquire(LaunchMutexName))
            {
                if (_processSystem.GetProcessIds(processName).Length != 0)
                {
                    return false;
                }

                string? executable = ResolveExecutable(daemonPath, currentDirectory, currentDriveRoot);
                if (executable == null)
                {
                    throw new StarshipDaemonException("starship-daemon executable not found: '" + daemonPath + "'");
                }

                string? parkingDirectory = FindParkingDirectory();
                try
                {
                    _processSystem.Start(executable, parkingDirectory);
                }
                catch (Exception ex)
                {
                    throw new StarshipDaemonException(
                        "failed to start starship-daemon '" + daemonPath + "': " + GetReason(ex),
                        ex);
                }

                return true;
            }
        }

        public bool Stop(string daemonPath)
        {
            if (string.IsNullOrEmpty(daemonPath))
            {
                return true;
            }

            string processName = GetProcessName(daemonPath);
            int[] processIds = _processSystem.GetProcessIds(processName);
            if (processIds.Length == 0)
            {
                return true;
            }

            Exception? firstFailure = null;
            foreach (int processId in processIds)
            {
                try
                {
                    _processSystem.Kill(processId);
                }
                catch (Exception ex)
                {
                    if (firstFailure == null)
                    {
                        firstFailure = ex;
                    }
                }
            }

            if (firstFailure != null)
            {
                throw new StarshipDaemonException(
                    "failed to stop starship-daemon process '" + processName + "': " + GetReason(firstFailure),
                    firstFailure);
            }

            Stopwatch elapsed = Stopwatch.StartNew();
            while (true)
            {
                if (_processSystem.GetProcessIds(processName).Length == 0)
                {
                    return true;
                }

                long remaining = _stopTimeoutMilliseconds - elapsed.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    return false;
                }

                _sleep((int)Math.Min(100, remaining));
            }
        }

        internal string? ResolveExecutable(string daemonPath, string? currentDirectory, string? currentDriveRoot)
        {
            if (string.IsNullOrEmpty(daemonPath))
            {
                return null;
            }

            string? cwd = NormalizeDirectory(currentDirectory);
            string? driveRoot = NormalizeDriveRoot(currentDriveRoot, cwd);

            if (IsFullyQualifiedPath(daemonPath))
            {
                return TryGetFullPath(daemonPath);
            }

            if (IsBareName(daemonPath))
            {
                string[] candidateNames = GetCandidateNames(daemonPath, _getEnvironmentVariable("PATHEXT"));
                string? pathValue = _getEnvironmentVariable("PATH");
                if (!string.IsNullOrEmpty(pathValue))
                {
                    foreach (string entry in pathValue!.Split(new[] { ';' }, StringSplitOptions.None))
                    {
                        string? directory = ResolvePathEntry(entry, cwd);
                        if (directory == null)
                        {
                            continue;
                        }

                        string? match = FindInDirectory(directory, candidateNames);
                        if (match != null)
                        {
                            return match;
                        }
                    }
                }

                if (cwd != null)
                {
                    string? match = FindInDirectory(cwd, candidateNames);
                    if (match != null)
                    {
                        return match;
                    }
                }

                return null;
            }

            if (IsRootRelativePath(daemonPath))
            {
                if (driveRoot == null)
                {
                    return null;
                }

                return TryGetFullPath(Path.Combine(driveRoot, daemonPath.TrimStart('\\', '/')));
            }

            if (daemonPath.Length >= 2 && daemonPath[1] == ':')
            {
                char drive = char.ToUpperInvariant(daemonPath[0]);
                string relative = daemonPath.Substring(2);
                string targetDriveRoot = drive + ":\\";

                if (cwd != null)
                {
                    string? cwdRoot = Path.GetPathRoot(cwd);
                    if (cwdRoot != null && cwdRoot.StartsWith(drive + ":", StringComparison.OrdinalIgnoreCase))
                    {
                        return TryGetFullPath(Path.Combine(cwd, relative));
                    }
                }

                return TryGetFullPath(Path.Combine(targetDriveRoot, relative.TrimStart('\\', '/')));
            }

            if (cwd == null)
            {
                return null;
            }

            return TryGetFullPath(Path.Combine(cwd, daemonPath));
        }

        internal string? FindParkingDirectory()
        {
            string[] names = { "SystemRoot", "TEMP", "TMP" };
            foreach (string name in names)
            {
                string? rawCandidate = _getEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(rawCandidate))
                {
                    continue;
                }

                string candidate;
                try
                {
                    candidate = Path.GetFullPath(rawCandidate!.Trim());
                }
                catch
                {
                    continue;
                }

                if (!Directory.Exists(candidate))
                {
                    continue;
                }

                if (!IsInsideGitRepository(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        internal static bool IsFullyQualifiedPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            bool driveQualified = path.Length >= 3
                && IsAsciiLetter(path[0])
                && path[1] == ':'
                && (path[2] == '\\' || path[2] == '/');

            return driveQualified
                || path.StartsWith("\\\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal);
        }

        private static bool IsBareName(string path)
        {
            return path.IndexOf('\\') < 0
                && path.IndexOf('/') < 0
                && path.IndexOf(':') < 0;
        }

        private static bool IsRootRelativePath(string path)
        {
            if (path.Length == 0 || (path[0] != '\\' && path[0] != '/'))
            {
                return false;
            }

            return path.Length == 1 || (path[1] != '\\' && path[1] != '/');
        }

        private static bool IsAsciiLetter(char value)
        {
            return (value >= 'A' && value <= 'Z') || (value >= 'a' && value <= 'z');
        }

        private static string? NormalizeDirectory(string? directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            return TryGetFullPath(directory!);
        }

        private static string? NormalizeDriveRoot(string? driveRoot, string? cwd)
        {
            if (!string.IsNullOrEmpty(driveRoot))
            {
                string root = driveRoot!.Trim();
                if (root.Length == 2 && root[1] == ':' && IsAsciiLetter(root[0]))
                {
                    root += "\\";
                }

                string? fullRoot = TryGetFullPath(root);
                if (fullRoot != null)
                {
                    string? parsed = Path.GetPathRoot(fullRoot);
                    if (!string.IsNullOrEmpty(parsed))
                    {
                        return parsed;
                    }
                }
            }

            if (cwd != null)
            {
                return Path.GetPathRoot(cwd);
            }

            return null;
        }

        private static string? TryGetFullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return null;
            }
        }

        private static string[] GetCandidateNames(string name, string? pathExtensions)
        {
            if (!string.IsNullOrEmpty(Path.GetExtension(name)))
            {
                return new[] { name };
            }

            List<string> extensions = new List<string>();
            if (!string.IsNullOrEmpty(pathExtensions))
            {
                foreach (string extension in pathExtensions!.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = extension.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    extensions.Add(trimmed.StartsWith(".", StringComparison.Ordinal) ? trimmed : "." + trimmed);
                }
            }

            if (extensions.Count == 0)
            {
                extensions.AddRange(new[] { ".COM", ".EXE", ".BAT", ".CMD" });
            }

            string[] names = new string[extensions.Count];
            for (int index = 0; index < extensions.Count; index++)
            {
                names[index] = name + extensions[index];
            }

            return names;
        }

        private static string? ResolvePathEntry(string rawEntry, string? cwd)
        {
            string entry = rawEntry.Trim();
            if (entry.Length >= 2 && entry[0] == '"' && entry[entry.Length - 1] == '"')
            {
                entry = entry.Substring(1, entry.Length - 2);
            }

            if (entry.Length == 0)
            {
                return cwd;
            }

            if (IsFullyQualifiedPath(entry))
            {
                return TryGetFullPath(entry);
            }

            if (cwd == null)
            {
                return null;
            }

            return TryGetFullPath(Path.Combine(cwd, entry));
        }

        private static string? FindInDirectory(string directory, string[] candidateNames)
        {
            foreach (string candidateName in candidateNames)
            {
                string? candidate;
                try
                {
                    candidate = Path.Combine(directory, candidateName);
                }
                catch
                {
                    continue;
                }

                if (File.Exists(candidate))
                {
                    try
                    {
                        foreach (string existing in Directory.GetFiles(directory, candidateName))
                        {
                            if (string.Equals(Path.GetFileName(existing), candidateName, StringComparison.OrdinalIgnoreCase))
                            {
                                return TryGetFullPath(existing);
                            }
                        }
                    }
                    catch
                    {
                        return TryGetFullPath(candidate);
                    }

                    return TryGetFullPath(candidate);
                }
            }

            return null;
        }

        private static bool IsInsideGitRepository(string directory)
        {
            string? current = directory;
            while (!string.IsNullOrEmpty(current))
            {
                string marker = Path.Combine(current!, ".git");
                if (Directory.Exists(marker) || File.Exists(marker))
                {
                    return true;
                }

                string? parent = Path.GetDirectoryName(current!);
                if (parent == null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent;
            }

            return false;
        }

        internal static string GetProcessName(string daemonPath)
        {
            string name;
            try
            {
                name = Path.GetFileNameWithoutExtension(daemonPath);
            }
            catch (Exception ex)
            {
                throw new StarshipDaemonException("invalid starship-daemon path '" + daemonPath + "': " + ex.Message, ex);
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                throw new StarshipDaemonException("invalid starship-daemon path '" + daemonPath + "': missing executable name");
            }

            return name;
        }

        private static string GetReason(Exception exception)
        {
            Exception current = exception;
            while ((current is AggregateException || current is System.Reflection.TargetInvocationException)
                && current.InnerException != null)
            {
                current = current.InnerException;
            }

            return current.Message;
        }
    }
}
