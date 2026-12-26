using System;
using System.IO.Pipes;
using System.Threading.Tasks;

namespace StarshipDaemon.Client
{
    internal interface IPipeTransport : IDisposable
    {
        void Write(byte[] buffer, int offset, int count);

        Task<int> ReadAsync(byte[] buffer, int offset, int count);

        bool IsMessageComplete { get; }
    }

    internal interface IPipeTransportFactory
    {
        IPipeTransport Connect(string pipeName, int timeoutMilliseconds);
    }

    internal sealed class NamedPipeTransportFactory : IPipeTransportFactory
    {
        public IPipeTransport Connect(string pipeName, int timeoutMilliseconds)
        {
            NamedPipeClientStream pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            try
            {
                pipe.Connect(timeoutMilliseconds);
                pipe.ReadMode = PipeTransmissionMode.Message;
                return new NamedPipeTransport(pipe);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        private sealed class NamedPipeTransport : IPipeTransport
        {
            private readonly NamedPipeClientStream _pipe;

            public NamedPipeTransport(NamedPipeClientStream pipe)
            {
                _pipe = pipe;
            }

            public bool IsMessageComplete => _pipe.IsMessageComplete;

            public void Write(byte[] buffer, int offset, int count)
            {
                _pipe.Write(buffer, offset, count);
                _pipe.Flush();
            }

            public Task<int> ReadAsync(byte[] buffer, int offset, int count)
            {
                return _pipe.ReadAsync(buffer, offset, count);
            }

            public void Dispose()
            {
                _pipe.Dispose();
            }
        }
    }

    internal static class PipeNaming
    {
        public const string DefaultPipeName = "starship-daemon";

        public static string Resolve()
        {
            string? configured = Environment.GetEnvironmentVariable("STARSHIP_DAEMON_PIPE");
            return string.IsNullOrEmpty(configured) ? DefaultPipeName : configured!;
        }
    }
}
