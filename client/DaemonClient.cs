using System;
using System.IO;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// Daemon process and cache management operations.
    /// </summary>
    public static class DaemonClient
    {
        private const int ManagementConnectTimeoutMilliseconds = 2000;
        private const int TimingsReadTimeoutMilliseconds = 15000;
        private const int ClearReadTimeoutMilliseconds = 5000;

        private static class State
        {
            internal static readonly ProcessManager Processes = new ProcessManager(
                new WindowsProcessSystem(),
                new MutexLaunchLock());

            internal static readonly ManagementOperations Management = new ManagementOperations(
                new NamedPipeTransportFactory(),
                PipeNaming.Resolve,
                Environment.GetEnvironmentVariable,
                ManagementConnectTimeoutMilliseconds,
                TimingsReadTimeoutMilliseconds,
                ClearReadTimeoutMilliseconds);
        }

        public static void StartIfNeeded(string daemonPath)
        {
            string currentDirectory = Environment.CurrentDirectory;
            StartIfNeeded(daemonPath, currentDirectory, Path.GetPathRoot(currentDirectory));
        }

        public static void StartIfNeeded(string daemonPath, string? currentDirectory, string? currentDriveRoot)
        {
            PromptClient.Reset();
            if (string.IsNullOrEmpty(daemonPath))
            {
                return;
            }

            string processName = ProcessManager.GetProcessName(daemonPath);
            if (RunningDaemonMarker.IsPresent(processName))
            {
                return;
            }

            State.Processes.StartIfNeeded(daemonPath, currentDirectory, currentDriveRoot);
        }

        internal static void PrewarmStartCheck()
        {
            _ = ProcessManager.GetProcessName("starship-daemon-prewarm.exe");
            _ = RunningDaemonMarker.IsPresent("starship-daemon-prewarm");
        }

        public static void Start(string daemonPath)
        {
            string currentDirectory = Environment.CurrentDirectory;
            Start(daemonPath, currentDirectory, Path.GetPathRoot(currentDirectory));
        }

        public static void Start(string daemonPath, string? currentDirectory, string? currentDriveRoot)
        {
            StartIfNeeded(daemonPath, currentDirectory, currentDriveRoot);
        }

        /// <summary>
        /// Stops daemon processes matching the daemon path's image name.
        /// Returns false when a process is still running after the 5 second wait.
        /// </summary>
        public static bool Stop(string daemonPath)
        {
            PromptClient.Disconnect();
            try
            {
                return State.Processes.Stop(daemonPath ?? string.Empty);
            }
            finally
            {
                PromptClient.Reset();
            }
        }

        public static void Restart(string daemonPath)
        {
            string currentDirectory = Environment.CurrentDirectory;
            Restart(daemonPath, currentDirectory, Path.GetPathRoot(currentDirectory));
        }

        /// <summary>
        /// Stops then starts the daemon. Returns false when the stop wait timed out.
        /// </summary>
        public static bool Restart(string daemonPath, string? currentDirectory, string? currentDriveRoot)
        {
            bool stopped = Stop(daemonPath);
            Start(daemonPath, currentDirectory, currentDriveRoot);
            return stopped;
        }

        public static void ClearCache()
        {
            State.Management.ClearCache();
            PromptClient.Disconnect();
            PromptClient.Reset();
        }

        public static string GetTimings(string cwd, int exitCode, string keymap, int width)
        {
            return State.Management.GetTimings(cwd, exitCode, keymap, width);
        }
    }
}
