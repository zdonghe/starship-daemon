using System;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    [SupportedOSPlatform("windows")]
    public sealed class RealPipeTests
    {
        [Fact]
        public async Task PromptSession_ReusesRealMessageModePipe()
        {
            string pipeName = UniquePipeName();
            using NamedPipeServerStream server = CreateServer(pipeName, 1);
            Task<byte[][]> serverTask = Task.Run(() =>
            {
                server.WaitForConnection();
                byte[][] requests = new byte[3][];
                string[] responses = { "first", "second \u65E5\u672C\u8A9E", "third" };
                for (int index = 0; index < responses.Length; index++)
                {
                    requests[index] = ReadMessage(server);
                    WriteFrame(server, responses[index]);
                }

                return requests;
            });

            PromptSession session = new PromptSession(
                new NamedPipeTransportFactory(),
                () => pipeName,
                1000,
                5000);

            Assert.Equal("first", session.RenderPrompt("C:\\repo", 0, "emacs", 120, null, false));
            Assert.Equal("second \u65E5\u672C\u8A9E", session.RenderPrompt("C:\\repo", 0, "emacs", 120, null, false));
            Assert.Equal("third", session.RenderPrompt("C:\\repo", 0, "emacs", 120, null, false));

            byte[][] requests = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, requests.Length);
            Assert.Equal(FrameCodec.RequestPrompt, requests[0][0]);
            Assert.Equal(requests[0], requests[2]);
            Assert.Equal(string.Empty, FrameTestHelper.ReadConfig(requests[1]));
        }

        [Fact]
        public async Task ManagementOperations_ClearAndTimingsUseRealPipes()
        {
            string clearPipe = UniquePipeName();
            using NamedPipeServerStream clearServer = CreateServer(clearPipe, 1);
            Task<byte[]> clearRequestTask = Task.Run(() =>
            {
                clearServer.WaitForConnection();
                byte[] request = ReadMessage(clearServer);
                WriteFrame(clearServer, "OK");
                return request;
            });

            ManagementOperations clearOperations = new ManagementOperations(
                new NamedPipeTransportFactory(),
                () => clearPipe,
                _ => null,
                1000,
                5000,
                5000);
            clearOperations.ClearCache();
            byte[] clearRequest = await clearRequestTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(FrameCodec.RequestClear, clearRequest[0]);

            string timingsPipe = UniquePipeName();
            using NamedPipeServerStream timingsServer = CreateServer(timingsPipe, 1);
            Task<byte[]> timingsRequestTask = Task.Run(() =>
            {
                timingsServer.WaitForConnection();
                byte[] request = ReadMessage(timingsServer);
                WriteFrame(timingsServer, "timings report");
                return request;
            });

            ManagementOperations timingsOperations = new ManagementOperations(
                new NamedPipeTransportFactory(),
                () => timingsPipe,
                name => name == "STARSHIP_CONFIG" ? "C:\\config.toml" : null,
                1000,
                5000,
                5000);
            string timings = timingsOperations.GetTimings("C:\\repo", 3, "vi", 100);
            Assert.Equal("timings report", timings);
            byte[] timingsRequest = await timingsRequestTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(FrameCodec.RequestTimings, timingsRequest[0]);
            Assert.Equal("C:\\config.toml", FrameTestHelper.ReadConfig(timingsRequest));
        }

        [Fact]
        public void PromptSession_RealConnectTimeout_Latches()
        {
            string pipeName = UniquePipeName();
            PromptSession session = new PromptSession(
                new NamedPipeTransportFactory(),
                () => pipeName,
                50,
                5000);

            Assert.Null(session.RenderPrompt("C:\\repo", 0, "emacs", 120, null, false));
        }

        private static string UniquePipeName()
        {
            return "starship-daemon-test-" + Guid.NewGuid().ToString("N");
        }

        private static NamedPipeServerStream CreateServer(string pipeName, int maxInstances)
        {
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                maxInstances,
                PipeTransmissionMode.Message,
                PipeOptions.Asynchronous);
        }

        private static byte[] ReadMessage(NamedPipeServerStream server)
        {
            byte[] buffer = new byte[65536];
            int read = server.Read(buffer, 0, buffer.Length);
            byte[] message = new byte[read];
            Buffer.BlockCopy(buffer, 0, message, 0, read);
            return message;
        }

        private static void WriteFrame(NamedPipeServerStream server, string payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            byte[] frame = new byte[4 + bytes.Length];
            frame[0] = (byte)bytes.Length;
            frame[1] = (byte)(bytes.Length >> 8);
            frame[2] = (byte)(bytes.Length >> 16);
            frame[3] = (byte)(bytes.Length >> 24);
            Buffer.BlockCopy(bytes, 0, frame, 4, bytes.Length);
            server.Write(frame, 0, frame.Length);
            server.Flush();
        }
    }
}
