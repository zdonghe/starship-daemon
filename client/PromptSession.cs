using System;
using System.Threading.Tasks;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// Owns the reusable prompt connection, its down latch, and the last request frame.
    /// </summary>
    internal sealed class PromptSession
    {
        private const int ResponseBufferLength = 65536;

        private readonly object _gate = new object();
        private readonly IPipeTransportFactory _transportFactory;
        private readonly Func<string> _pipeNameProvider;
        private readonly int _connectTimeoutMilliseconds;
        private readonly int _readTimeoutMilliseconds;
        private readonly byte[] _responseBuffer = new byte[ResponseBufferLength];

        private IPipeTransport? _pipe;
        private bool _down;
        private bool _retired;
        private bool _hasCachedRequest;
        private RequestKey? _cachedKey;
        private byte[]? _cachedFrame;
        private string? _lastSentConfig;

        public PromptSession(
            IPipeTransportFactory transportFactory,
            Func<string> pipeNameProvider,
            int connectTimeoutMilliseconds,
            int readTimeoutMilliseconds)
        {
            _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
            _pipeNameProvider = pipeNameProvider ?? throw new ArgumentNullException(nameof(pipeNameProvider));
            _connectTimeoutMilliseconds = connectTimeoutMilliseconds;
            _readTimeoutMilliseconds = readTimeoutMilliseconds;
        }

        public string? RenderPrompt(
            string cwd,
            int exitCode,
            string keymap,
            int width,
            string? configPath,
            bool disableCache)
        {
            lock (_gate)
            {
                if (_retired || _down)
                {
                    return null;
                }

                IPipeTransport? pipe = EnsurePipeLocked();
                if (pipe == null)
                {
                    return null;
                }

                bool configChanged = !string.Equals(configPath, _lastSentConfig, StringComparison.Ordinal);
                string? includedConfig = configChanged ? configPath : null;
                RequestKey key = new RequestKey(cwd ?? string.Empty, exitCode, keymap ?? string.Empty, width, includedConfig, disableCache);

                if (!_hasCachedRequest || !key.Equals(_cachedKey))
                {
                    _cachedKey = key;
                    _hasCachedRequest = true;
                    _cachedFrame = FrameCodec.BuildRequest(
                        FrameCodec.RequestPrompt,
                        key.Cwd,
                        key.ExitCode,
                        key.Keymap,
                        key.Width,
                        key.Config,
                        key.DisableCache);
                }

                byte[]? request = _cachedFrame;
                if (request == null)
                {
                    return null;
                }

                int bytesRead;
                bool messageComplete;
                if (!TryExchangeLocked(pipe, request, _readTimeoutMilliseconds, out bytesRead, out messageComplete))
                {
                    return null;
                }

                string? result = FrameCodec.ParseResponse(_responseBuffer, bytesRead);
                if (configChanged)
                {
                    _lastSentConfig = configPath;
                }

                if (!messageComplete)
                {
                    DisposePipeWithoutLatchLocked();
                    return null;
                }

                return result;
            }
        }

        public void ResetDownLatch()
        {
            lock (_gate)
            {
                _down = false;
            }
        }

        /// <summary>
        /// Drops the pipe, latch, cached request frame, and last-sent config.
        /// Used when the PowerShell module is removed or tests need an isolated session.
        /// </summary>
        public void ResetSession()
        {
            lock (_gate)
            {
                ResetSessionStateLocked();
            }
        }

        /// <summary>
        /// Permanently retires this session before dropping it from the singleton slot.
        /// A caller that captured this instance before reset cannot reopen it afterward.
        /// </summary>
        public void RetireSession()
        {
            lock (_gate)
            {
                _retired = true;
                ResetSessionStateLocked();
            }
        }

        private void ResetSessionStateLocked()
        {
            _down = false;
            DisposePipeWithoutLatchLocked();
            _hasCachedRequest = false;
            _cachedKey = null;
            _cachedFrame = null;
            _lastSentConfig = null;
        }

        public void Disconnect()
        {
            lock (_gate)
            {
                DisposePipeWithoutLatchLocked();
            }
        }

        public bool IsLatchedDown
        {
            get
            {
                lock (_gate)
                {
                    return _down;
                }
            }
        }

        private IPipeTransport? EnsurePipeLocked()
        {
            if (_pipe != null)
            {
                return _pipe;
            }

            try
            {
                _pipe = _transportFactory.Connect(_pipeNameProvider(), _connectTimeoutMilliseconds);
                return _pipe;
            }
            catch
            {
                _pipe = null;
                _down = true;
                return null;
            }
        }

        private bool TryExchangeLocked(
            IPipeTransport pipe,
            byte[] request,
            int timeoutMilliseconds,
            out int bytesRead,
            out bool messageComplete)
        {
            bytesRead = 0;
            messageComplete = false;

            Task<int>? readTask = null;
            try
            {
                pipe.Write(request, 0, request.Length);
                readTask = pipe.ReadAsync(_responseBuffer, 0, _responseBuffer.Length);

                if (!readTask.Wait(timeoutMilliseconds))
                {
                    ObserveFault(readTask);
                    FailIoLocked();
                    return false;
                }

                bytesRead = readTask.GetAwaiter().GetResult();
                if (bytesRead <= 0)
                {
                    FailIoLocked();
                    return false;
                }

                messageComplete = pipe.IsMessageComplete;
                return true;
            }
            catch
            {
                if (readTask != null && !readTask.IsCompleted)
                {
                    ObserveFault(readTask);
                }

                FailIoLocked();
                return false;
            }
        }

        private static void ObserveFault(Task task)
        {
            task.ContinueWith(
                completed => { _ = completed.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        private void FailIoLocked()
        {
            _down = true;
            DisposePipeWithoutLatchLocked();
        }

        private void DisposePipeWithoutLatchLocked()
        {
            IPipeTransport? pipe = _pipe;
            _pipe = null;
            if (pipe == null)
            {
                return;
            }

            try
            {
                pipe.Dispose();
            }
            catch
            {
                // The connection is already unusable. Disposal must not mask the failure.
            }
        }

        private sealed class RequestKey : IEquatable<RequestKey>
        {
            public RequestKey(string cwd, int exitCode, string keymap, int width, string? config, bool disableCache)
            {
                Cwd = cwd;
                ExitCode = exitCode;
                Keymap = keymap;
                Width = width;
                Config = config;
                DisableCache = disableCache;
            }

            public string Cwd { get; }

            public int ExitCode { get; }

            public string Keymap { get; }

            public int Width { get; }

            public string? Config { get; }

            public bool DisableCache { get; }

            public bool Equals(RequestKey? other)
            {
                return other != null
                    && ExitCode == other.ExitCode
                    && Width == other.Width
                    && DisableCache == other.DisableCache
                    && string.Equals(Cwd, other.Cwd, StringComparison.Ordinal)
                    && string.Equals(Keymap, other.Keymap, StringComparison.Ordinal)
                    && string.Equals(Config, other.Config, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj)
            {
                return Equals(obj as RequestKey);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = 17;
                    hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(Cwd);
                    hash = (hash * 31) + ExitCode;
                    hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(Keymap);
                    hash = (hash * 31) + Width;
                    hash = (hash * 31) + (Config == null ? 0 : StringComparer.Ordinal.GetHashCode(Config));
                    hash = (hash * 31) + (DisableCache ? 1 : 0);
                    return hash;
                }
            }
        }
    }
}
