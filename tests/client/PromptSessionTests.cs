using System;
using System.Threading.Tasks;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class PromptSessionTests
    {
        [Fact]
        public void ConnectFailure_LatchesUntilReset()
        {
            ScriptedPipe pipe = new ScriptedPipe(ReadReply.Frame("after-reset"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(
                () => throw new TimeoutException("pipe busy"),
                () => pipe);
            PromptSession session = new PromptSession(factory, () => "test-pipe", 250, 5000);

            Assert.False(session.IsLatchedDown);
            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.True(session.IsLatchedDown);
            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(1, factory.ConnectCount);

            session.ResetDownLatch();

            Assert.False(session.IsLatchedDown);
            Assert.Equal("after-reset", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(2, factory.ConnectCount);
            Assert.Equal(new[] { "test-pipe", "test-pipe" }, factory.PipeNames);
            Assert.Equal(new[] { 250, 250 }, factory.Timeouts);
        }

        [Fact]
        public void SuccessfulPrompt_ReusesOneConnectionAndFrame()
        {
            ScriptedPipe pipe = new ScriptedPipe(ReadReply.Frame("one"), ReadReply.Frame("two"));
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(pipe);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Equal("one", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal("two", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));

            Assert.Equal(1, factory.ConnectCount);
            Assert.Equal(2, pipe.Writes.Count);
            Assert.Equal(pipe.Writes[0], pipe.Writes[1]);
        }

        [Fact]
        public void Config_IsIncludedOnlyWhenItDiffersFromLastSuccessfulRequest()
        {
            ScriptedPipe pipe = new ScriptedPipe(
                ReadReply.Frame("1"),
                ReadReply.Frame("2"),
                ReadReply.Frame("3"),
                ReadReply.Frame("4"),
                ReadReply.Frame("5"),
                ReadReply.Frame("6"));
            PromptSession session = new PromptSession(ScriptedTransportFactory.Pipe(pipe), () => "p", 250, 5000);

            session.RenderPrompt("/repo", 0, "emacs", 120, "C:\\a.toml", false);
            session.RenderPrompt("/repo", 0, "emacs", 120, "C:\\a.toml", false);
            session.RenderPrompt("/repo", 0, "emacs", 120, "C:\\b.toml", false);
            session.RenderPrompt("/repo", 0, "emacs", 120, "C:\\b.toml", false);
            session.RenderPrompt("/repo", 0, "emacs", 120, null, false);
            session.RenderPrompt("/repo", 0, "emacs", 120, "C:\\a.toml", false);

            Assert.Equal("C:\\a.toml", FrameTestHelper.ReadConfig(pipe.Writes[0]));
            Assert.Equal(string.Empty, FrameTestHelper.ReadConfig(pipe.Writes[1]));
            Assert.Equal("C:\\b.toml", FrameTestHelper.ReadConfig(pipe.Writes[2]));
            Assert.Equal(string.Empty, FrameTestHelper.ReadConfig(pipe.Writes[3]));
            Assert.Equal(string.Empty, FrameTestHelper.ReadConfig(pipe.Writes[4]));
            Assert.Equal("C:\\a.toml", FrameTestHelper.ReadConfig(pipe.Writes[5]));
        }

        [Fact]
        public void FailedWrite_DoesNotUpdateLastSentConfig_AndLatches()
        {
            ScriptedPipe first = new ScriptedPipe(ReadReply.Frame("one"));
            ScriptedPipe third = new ScriptedPipe(ReadReply.Frame("three"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(() => first, () => third);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Equal("one", session.RenderPrompt("/a", 0, "emacs", 120, "A", false));
            first.WriteException = new System.IO.IOException("broken pipe");
            first.DisposeException = new InvalidOperationException("dispose failed");
            Assert.Null(session.RenderPrompt("/b", 0, "emacs", 120, "B", false));
            Assert.True(first.Disposed);
            Assert.Null(session.RenderPrompt("/b", 0, "emacs", 120, "B", false));
            Assert.Equal(1, factory.ConnectCount);

            session.ResetDownLatch();

            Assert.Equal("three", session.RenderPrompt("/b", 0, "emacs", 120, "B", false));
            Assert.Equal("B", FrameTestHelper.ReadConfig(third.Writes[0]));
            Assert.Equal(2, factory.ConnectCount);
        }

        [Fact]
        public void InvalidFrameBuild_DoesNotLatchOrAdvanceConfig()
        {
            ScriptedPipe pipe = new ScriptedPipe(ReadReply.Frame("one"), ReadReply.Frame("two"));
            PromptSession session = new PromptSession(ScriptedTransportFactory.Pipe(pipe), () => "p", 250, 5000);

            Assert.Equal("one", session.RenderPrompt("/a", 0, "emacs", 120, "A", false));
            Assert.Null(session.RenderPrompt(new string('x', 32769), 0, "emacs", 120, "B", false));
            Assert.False(pipe.Disposed);
            Assert.Equal("two", session.RenderPrompt("/c", 0, "emacs", 120, "B", false));

            Assert.Equal(2, pipe.Writes.Count);
            Assert.Equal("A", FrameTestHelper.ReadConfig(pipe.Writes[0]));
            Assert.Equal("B", FrameTestHelper.ReadConfig(pipe.Writes[1]));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DisableCache_ChangesFrameFlagAndCacheKey(bool disableCache)
        {
            ScriptedPipe pipe = new ScriptedPipe(
                ReadReply.Frame("one"),
                ReadReply.Frame("two"),
                ReadReply.Frame("three"));
            PromptSession session = new PromptSession(ScriptedTransportFactory.Pipe(pipe), () => "p", 250, 5000);

            session.RenderPrompt("/repo", 0, "emacs", 120, null, false);
            session.RenderPrompt("/repo", 0, "emacs", 120, null, disableCache);
            session.RenderPrompt("/repo", 0, "emacs", 120, null, disableCache);

            Assert.False(FrameTestHelper.ReadDisableCache(pipe.Writes[0]));
            Assert.Equal(disableCache, FrameTestHelper.ReadDisableCache(pipe.Writes[1]));
            Assert.Equal(pipe.Writes[1], pipe.Writes[2]);
        }

        [Fact]
        public void ChangesToAnyOtherRequestField_RebuildTheFrame()
        {
            ScriptedPipe pipe = new ScriptedPipe(
                ReadReply.Frame("1"),
                ReadReply.Frame("2"),
                ReadReply.Frame("3"),
                ReadReply.Frame("4"),
                ReadReply.Frame("5"));
            PromptSession session = new PromptSession(ScriptedTransportFactory.Pipe(pipe), () => "p", 250, 5000);

            session.RenderPrompt("/a", 0, "emacs", 120, null, false);
            session.RenderPrompt("/b", 0, "emacs", 120, null, false);
            session.RenderPrompt("/b", 1, "emacs", 120, null, false);
            session.RenderPrompt("/b", 1, "vi", 120, null, false);
            session.RenderPrompt("/b", 1, "vi", 80, null, false);

            for (int index = 1; index < pipe.Writes.Count; index++)
            {
                Assert.NotEqual(Convert.ToBase64String(pipe.Writes[index - 1]), Convert.ToBase64String(pipe.Writes[index]));
            }
        }

        [Fact]
        public void ReadTimeout_DisposesPipeAndLatches()
        {
            TaskCompletionSource<int> pending = new TaskCompletionSource<int>();
            ScriptedPipe pipe = new ScriptedPipe(new ReadReply { PendingRead = pending });
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(pipe);
            PromptSession session = new PromptSession(factory, () => "p", 250, 30);

            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.True(pipe.Disposed);
            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(1, factory.ConnectCount);
            pending.TrySetResult(0);
        }

        [Fact]
        public void ReadFaults_DisposePipeAndLatch()
        {
            ScriptedPipe faulted = new ScriptedPipe(new ReadReply { ReadException = new System.IO.IOException("read failed") });
            AssertLatchedAfterReadFailure(faulted);

            ScriptedPipe synchronous = new ScriptedPipe(ReadReply.Frame("unused"));
            synchronous.ReadCallException = new InvalidOperationException("no read");
            AssertLatchedAfterReadFailure(synchronous);

            ScriptedPipe zero = new ScriptedPipe(new ReadReply { Bytes = Array.Empty<byte>() });
            AssertLatchedAfterReadFailure(zero);

            ScriptedPipe completeProperty = new ScriptedPipe(new ReadReply
            {
                Bytes = FrameTestHelper.Frame("ok"),
                CompleteException = new System.IO.IOException("pipe broken"),
            });
            AssertLatchedAfterReadFailure(completeProperty);
        }

        [Fact]
        public void MalformedCompleteMessage_KeepsPipeAndDoesNotLatch()
        {
            ScriptedPipe pipe = new ScriptedPipe(
                new ReadReply { Bytes = new byte[] { 0, 0, 0, 0 }, MessageComplete = true },
                ReadReply.Frame("recovered"));
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(pipe);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.False(pipe.Disposed);
            Assert.Equal("recovered", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(1, factory.ConnectCount);
        }

        [Fact]
        public void MalformedIncompleteMessage_DisposesWithoutLatching()
        {
            ScriptedPipe incomplete = new ScriptedPipe(
                new ReadReply { Bytes = new byte[] { 0, 0, 0, 0 }, MessageComplete = false });
            ScriptedPipe next = new ScriptedPipe(ReadReply.Frame("reconnected"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(() => incomplete, () => next);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.True(incomplete.Disposed);
            Assert.Equal("reconnected", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(2, factory.ConnectCount);
        }

        [Fact]
        public void ValidPrefixOfIncompleteMessage_DisposesAndReturnsNull()
        {
            ScriptedPipe incomplete = new ScriptedPipe(ReadReply.Frame("partial", complete: false));
            ScriptedPipe next = new ScriptedPipe(ReadReply.Frame("full"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(() => incomplete, () => next);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.True(incomplete.Disposed);
            Assert.Equal("full", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
        }

        [Fact]
        public void Disconnect_ClosesPipeWithoutLatching()
        {
            ScriptedPipe first = new ScriptedPipe(ReadReply.Frame("one"));
            ScriptedPipe second = new ScriptedPipe(ReadReply.Frame("two"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(() => first, () => second);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Equal("one", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            session.Disconnect();
            Assert.True(first.Disposed);
            Assert.Equal("two", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(2, factory.ConnectCount);
        }

        [Fact]
        public void RetireSession_PreventsReuseAfterReset()
        {
            ScriptedPipe first = new ScriptedPipe(ReadReply.Frame("one"));
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(first);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Equal("one", session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            session.RetireSession();

            Assert.True(first.Disposed);
            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(1, factory.ConnectCount);
        }

        [Fact]
        public void ResetSession_DisposesPipeAndClearsLatchRequestAndConfigCache()
        {
            ScriptedPipe first = new ScriptedPipe(ReadReply.Frame("one"));
            ScriptedPipe second = new ScriptedPipe(ReadReply.Frame("two"));
            ScriptedTransportFactory factory = new ScriptedTransportFactory(() => first, () => second);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Equal("one", session.RenderPrompt("/repo", 0, "emacs", 120, "A", false));
            first.WriteException = new System.IO.IOException("broken");
            Assert.Null(session.RenderPrompt("/other", 0, "emacs", 120, "B", false));
            Assert.True(session.IsLatchedDown);

            session.ResetSession();

            Assert.False(session.IsLatchedDown);
            Assert.True(first.Disposed);
            Assert.Equal("two", session.RenderPrompt("/repo", 0, "emacs", 120, "A", false));
            Assert.Equal("A", FrameTestHelper.ReadConfig(second.Writes[0]));
            Assert.Equal(2, factory.ConnectCount);
        }

        private static void AssertLatchedAfterReadFailure(ScriptedPipe pipe)
        {
            ScriptedTransportFactory factory = ScriptedTransportFactory.Pipe(pipe);
            PromptSession session = new PromptSession(factory, () => "p", 250, 5000);

            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.True(pipe.Disposed);
            Assert.Null(session.RenderPrompt("/repo", 0, "emacs", 120, null, false));
            Assert.Equal(1, factory.ConnectCount);
        }
    }
}
