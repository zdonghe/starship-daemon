using System;
using System.Threading;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// Process-wide prompt client used by the PowerShell loader and direct profile fast paths.
    /// </summary>
    public static class PromptClient
    {
        private const int PromptConnectTimeoutMilliseconds = 250;
        private const int PromptReadTimeoutMilliseconds = 5000;

        private static readonly object SessionGate = new object();
        private static PromptSession? _session;
        private static int _prewarmCompleted;

        /// <summary>
        /// Returns the rendered prompt, or null when the daemon is unavailable or the response is unusable.
        /// </summary>
        public static string? RenderPrompt(
            string cwd,
            int exitCode,
            string keymap,
            int width,
            string? configPath,
            bool disableCache)
        {
            return GetSession().RenderPrompt(cwd, exitCode, keymap, width, configPath, disableCache);
        }

        /// <summary>
        /// Clears the prompt connection down latch after a successful start or cache clear.
        /// </summary>
        public static void Reset()
        {
            PromptSession? session = Volatile.Read(ref _session);
            session?.ResetDownLatch();
        }

        /// <summary>
        /// Closes the reusable prompt connection without latching the client down.
        /// </summary>
        public static void Disconnect()
        {
            PromptSession? session = Volatile.Read(ref _session);
            session?.Disconnect();
        }

        /// <summary>
        /// Drops the singleton session and all cached state. A later prompt starts fresh.
        /// </summary>
        public static void ResetSession()
        {
            lock (SessionGate)
            {
                PromptSession? session = _session;
                _session = null;
                session?.RetireSession();
            }
        }

        /// <summary>
        /// Starts a fire-and-forget warmup of frame helpers and the daemon running probe.
        /// It performs no pipe or daemon I/O, does not touch PSReadLine, and the loader
        /// does not wait for it during import.
        /// </summary>
        public static void PrewarmInBackground()
        {
            Volatile.Write(ref _prewarmCompleted, 0);
            ThreadPool.UnsafeQueueUserWorkItem(static _ =>
            {
                try
                {
                    PrewarmWorker();
                }
                finally
                {
                    Volatile.Write(ref _prewarmCompleted, 1);
                }
            }, null);
        }

        internal static bool IsPrewarmCompleted => Volatile.Read(ref _prewarmCompleted) != 0;

        private static void PrewarmWorker()
        {
            try
            {
                DaemonClient.PrewarmStartCheck();
                // Never invoke PSReadLine from a worker thread. Its type initializer
                // requires the current PowerShell runspace and would poison the type.
                byte[]? frame = FrameCodec.BuildRequest(
                    FrameCodec.RequestPrompt,
                    "/",
                    0,
                    "emacs",
                    80,
                    null,
                    false);
                _ = frame;
                _ = FrameCodec.ParseResponse(new byte[] { 1, 0, 0, 0, (byte)'x' }, 5);
            }
            catch
            {
                // Warmup is optional and must never affect module import or prompts.
            }
        }

        /// <summary>
        /// True after a connect or I/O failure until Start, ClearCache, or Reset clears the latch.
        /// </summary>
        public static bool IsLatchedDown
        {
            get
            {
                PromptSession? session = Volatile.Read(ref _session);
                return session != null && session.IsLatchedDown;
            }
        }

        private static PromptSession GetSession()
        {
            lock (SessionGate)
            {
                PromptSession? existing = _session;
                if (existing != null)
                {
                    return existing;
                }

                PromptSession created = new PromptSession(
                    new NamedPipeTransportFactory(),
                    PipeNaming.Resolve,
                    PromptConnectTimeoutMilliseconds,
                    PromptReadTimeoutMilliseconds);
                _session = created;
                return created;
            }
        }
    }
}
