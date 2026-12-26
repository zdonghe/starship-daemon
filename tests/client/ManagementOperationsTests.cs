using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class ManagementOperationsTests
    {
        [Fact]
        public void GetTimings_SendsTimingsFrameAndReturnsPayload()
        {
            ScriptedPipe pipe = new ScriptedPipe(ReadReply.Frame("timing report"));
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(pipe);
            ManagementOperations operations = Create(factory, "C:\\cfg.toml");

            string result = operations.GetTimings("/repo", 7, "vi", 140);

            Assert.Equal("timing report", result);
            Assert.Equal(1, factory.ConnectCount);
            Assert.Equal("test-pipe", factory.PipeNames[0]);
            Assert.Equal(2000, factory.Timeouts[0]);
            Assert.Equal(FrameCodec.RequestTimings, FrameTestHelper.Kind(pipe.Writes[0]));
            Assert.Equal("C:\\cfg.toml", FrameTestHelper.ReadConfig(pipe.Writes[0]));
            Assert.Equal(140, FrameTestHelper.ReadWidth(pipe.Writes[0]));
            Assert.True(pipe.Disposed);
        }

        [Fact]
        public void GetTimings_ConnectFailure_IsDescriptive()
        {
            ScriptedTransportFactory factory = ScriptedTransportFactory.Failure(new TimeoutException("pipe busy"));
            ManagementOperations operations = Create(factory, null);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));

            Assert.Equal("starship-daemon is not reachable on pipe 'test-pipe': pipe busy", error.Message);
        }

        [Fact]
        public void GetTimings_WriteFailure_DisposesAndIsDescriptive()
        {
            ScriptedPipe pipe = new ScriptedPipe();
            pipe.WriteException = new System.IO.IOException("disk full");
            ManagementOperations operations = Create(ScriptedTransportFactory.Pipe(pipe), null);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));

            Assert.Contains("timings write failed: disk full", error.Message);
            Assert.True(pipe.Disposed);
        }

        [Fact]
        public void GetTimings_ReadTimeout_DisposesAndNamesTimeout()
        {
            TaskCompletionSource<int> pending = new TaskCompletionSource<int>();
            ScriptedPipe pipe = new ScriptedPipe(new ReadReply { PendingRead = pending });
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(pipe);
            ManagementOperations operations = new ManagementOperations(
                factory,
                () => "test-pipe",
                _ => null,
                2000,
                250,
                5000);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));

            Assert.Equal("starship-daemon timings read timed out after 0.25s", error.Message);
            Assert.True(pipe.Disposed);
            Assert.Equal(1, factory.ConnectCount);
            pending.TrySetResult(0);
        }

        [Fact]
        public void GetTimings_ReadFaultAndClosedPipe_AreErrors()
        {
            ScriptedPipe faulted = new ScriptedPipe(new ReadReply { ReadException = new System.IO.IOException("broken") });
            ManagementOperations operations = Create(ScriptedTransportFactory.Pipe(faulted), null);
            StarshipDaemonException faultError = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));
            Assert.Contains("timings read failed: broken", faultError.Message);
            Assert.True(faulted.Disposed);

            ScriptedPipe closed = new ScriptedPipe(new ReadReply { Bytes = Array.Empty<byte>() });
            operations = Create(ScriptedTransportFactory.Pipe(closed), null);
            StarshipDaemonException closedError = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));
            Assert.Contains("daemon closed the pipe", closedError.Message);
            Assert.True(closed.Disposed);
        }

        [Fact]
        public void GetTimings_RejectsMalformedOrIncompleteResponse()
        {
            ScriptedPipe malformed = new ScriptedPipe(new ReadReply { Bytes = new byte[] { 0, 0, 0, 0 }, MessageComplete = true });
            ManagementOperations operations = Create(ScriptedTransportFactory.Pipe(malformed), null);
            StarshipDaemonException malformedError = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));
            Assert.Equal("invalid timings response from daemon", malformedError.Message);
            Assert.True(malformed.Disposed);

            ScriptedPipe incomplete = new ScriptedPipe(ReadReply.Frame("partial", complete: false));
            operations = Create(ScriptedTransportFactory.Pipe(incomplete), null);
            StarshipDaemonException incompleteError = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));
            Assert.Contains("incomplete message", incompleteError.Message);
            Assert.True(incomplete.Disposed);
        }

        [Fact]
        public void GetTimings_RequestThatCannotBeEncodedIsRejectedBeforeConnecting()
        {
            ScriptedTransportFactory factory = ScriptedTransportFactory.Failure(new InvalidOperationException("unused"));
            ManagementOperations operations = Create(factory, new string('c', 4097));

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => operations.GetTimings("/repo", 0, "emacs", 120));

            Assert.Equal("failed to encode timings request", error.Message);
            Assert.Equal(0, factory.ConnectCount);
        }

        [Fact]
        public void ClearCache_SendsFixedClearFrameAndUsesDedicatedConnectionEachCall()
        {
            ScriptedPipe first = new ScriptedPipe(ReadReply.Frame("OK"));
            ScriptedPipe second = new ScriptedPipe(ReadReply.Frame("OK"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(() => first, () => second);
            ManagementOperations operations = Create(factory, "ignored-config");

            operations.ClearCache();
            operations.ClearCache();

            byte[] expected = FrameCodec.BuildRequest(FrameCodec.RequestClear, ".", 0, string.Empty, 120, null, false)!;
            Assert.Equal(2, factory.ConnectCount);
            Assert.Equal(expected, first.Writes[0]);
            Assert.Equal(expected, second.Writes[0]);
            Assert.True(first.Disposed);
            Assert.True(second.Disposed);
        }

        [Fact]
        public void ClearCache_RequiresExactOkResponse()
        {
            ScriptedPipe pipe = new ScriptedPipe(ReadReply.Frame("ok"));
            ManagementOperations operations = Create(ScriptedTransportFactory.Pipe(pipe), null);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(() => operations.ClearCache());

            Assert.Equal("unexpected cache-clear response from daemon: 'ok'", error.Message);
            Assert.True(pipe.Disposed);
        }

        [Fact]
        public void ClearCache_ConnectFailure_IsDescriptive()
        {
            ScriptedTransportFactory factory = ScriptedTransportFactory.Failure(new System.IO.IOException("no server"));
            ManagementOperations operations = Create(factory, null);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(() => operations.ClearCache());

            Assert.Equal("starship-daemon is not reachable on pipe 'test-pipe': no server", error.Message);
        }

        private static ManagementOperations Create(ScriptedTransportFactory factory, string? config)
        {
            return new ManagementOperations(
                factory,
                () => "test-pipe",
                name => name == "STARSHIP_CONFIG" ? config : null,
                2000,
                15000,
                5000);
        }
    }
}
