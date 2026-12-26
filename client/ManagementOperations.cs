using System;
using System.Globalization;
using System.Threading.Tasks;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// One-shot timings and cache-clear requests. Each request gets a dedicated pipe.
    /// </summary>
    internal sealed class ManagementOperations
    {
        private const int ResponseBufferLength = 65536;

        private readonly IPipeTransportFactory _transportFactory;
        private readonly Func<string> _pipeNameProvider;
        private readonly Func<string, string?> _getEnvironmentVariable;
        private readonly int _connectTimeoutMilliseconds;
        private readonly int _timingsReadTimeoutMilliseconds;
        private readonly int _clearReadTimeoutMilliseconds;

        public ManagementOperations(
            IPipeTransportFactory transportFactory,
            Func<string> pipeNameProvider,
            Func<string, string?> getEnvironmentVariable,
            int connectTimeoutMilliseconds,
            int timingsReadTimeoutMilliseconds,
            int clearReadTimeoutMilliseconds)
        {
            _transportFactory = transportFactory;
            _pipeNameProvider = pipeNameProvider;
            _getEnvironmentVariable = getEnvironmentVariable;
            _connectTimeoutMilliseconds = connectTimeoutMilliseconds;
            _timingsReadTimeoutMilliseconds = timingsReadTimeoutMilliseconds;
            _clearReadTimeoutMilliseconds = clearReadTimeoutMilliseconds;
        }

        public string GetTimings(string cwd, int exitCode, string keymap, int width)
        {
            string? config = _getEnvironmentVariable("STARSHIP_CONFIG");
            byte[]? request = FrameCodec.BuildRequest(
                FrameCodec.RequestTimings,
                cwd ?? string.Empty,
                exitCode,
                keymap ?? string.Empty,
                width,
                config,
                false);

            if (request == null)
            {
                throw new StarshipDaemonException("failed to encode timings request");
            }

            return Exchange(request, _timingsReadTimeoutMilliseconds, "timings");
        }

        public void ClearCache()
        {
            byte[]? request = FrameCodec.BuildRequest(
                FrameCodec.RequestClear,
                ".",
                0,
                string.Empty,
                120,
                null,
                false);

            if (request == null)
            {
                throw new StarshipDaemonException("failed to encode cache-clear request");
            }

            string response = Exchange(request, _clearReadTimeoutMilliseconds, "cache-clear");
            if (!string.Equals(response, "OK", StringComparison.Ordinal))
            {
                throw new StarshipDaemonException("unexpected cache-clear response from daemon: '" + response + "'");
            }
        }

        private string Exchange(byte[] request, int readTimeoutMilliseconds, string operation)
        {
            string pipeName = _pipeNameProvider();
            IPipeTransport? pipe = null;
            try
            {
                try
                {
                    pipe = _transportFactory.Connect(pipeName, _connectTimeoutMilliseconds);
                }
                catch (Exception ex)
                {
                    throw new StarshipDaemonException(
                        "starship-daemon is not reachable on pipe '" + pipeName + "': " + GetReason(ex),
                        ex);
                }

                try
                {
                    pipe.Write(request, 0, request.Length);
                }
                catch (Exception ex)
                {
                    throw new StarshipDaemonException(
                        "starship-daemon " + operation + " write failed: " + GetReason(ex),
                        ex);
                }

                byte[] responseBuffer = new byte[ResponseBufferLength];
                Task<int> readTask;
                try
                {
                    readTask = pipe.ReadAsync(responseBuffer, 0, responseBuffer.Length);
                }
                catch (Exception ex)
                {
                    throw new StarshipDaemonException(
                        "starship-daemon " + operation + " read failed: " + GetReason(ex),
                        ex);
                }

                int bytesRead;
                try
                {
                    if (!readTask.Wait(readTimeoutMilliseconds))
                    {
                        ObserveFault(readTask);
                        throw new StarshipDaemonException(
                            "starship-daemon " + operation + " read timed out after "
                            + Seconds(readTimeoutMilliseconds) + "s");
                    }

                    bytesRead = readTask.GetAwaiter().GetResult();
                }
                catch (StarshipDaemonException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new StarshipDaemonException(
                        "starship-daemon " + operation + " read failed: " + GetReason(ex),
                        ex);
                }

                if (bytesRead <= 0)
                {
                    throw new StarshipDaemonException(
                        "starship-daemon " + operation + " read failed: daemon closed the pipe");
                }

                bool complete;
                try
                {
                    complete = pipe.IsMessageComplete;
                }
                catch (Exception ex)
                {
                    throw new StarshipDaemonException(
                        "starship-daemon " + operation + " read failed: " + GetReason(ex),
                        ex);
                }

                if (!complete)
                {
                    throw new StarshipDaemonException(
                        "invalid " + operation + " response from daemon: incomplete message");
                }

                string? result = FrameCodec.ParseResponse(responseBuffer, bytesRead);
                if (result == null)
                {
                    throw new StarshipDaemonException("invalid " + operation + " response from daemon");
                }

                return result;
            }
            finally
            {
                if (pipe != null)
                {
                    try
                    {
                        pipe.Dispose();
                    }
                    catch
                    {
                        // The request result or earlier error is more useful than a disposal error.
                    }
                }
            }
        }

        private static void ObserveFault(Task task)
        {
            task.ContinueWith(
                completed => { _ = completed.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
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

        private static string Seconds(int milliseconds)
        {
            return (milliseconds / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
