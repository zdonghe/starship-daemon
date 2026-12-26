using System;
using System.Threading;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class StaticClientStateTests
    {
        [Fact]
        public void PrewarmDoesNotClearTheDownLatch()
        {
            string? originalPipe = Environment.GetEnvironmentVariable("STARSHIP_DAEMON_PIPE");
            try
            {
                Environment.SetEnvironmentVariable(
                    "STARSHIP_DAEMON_PIPE",
                    "starship-daemon-test-missing-" + Guid.NewGuid().ToString("N"));
                PromptClient.ResetSession();

                Assert.Null(PromptClient.RenderPrompt("/repo", 0, "emacs", 120, null, false));
                Assert.True(PromptClient.IsLatchedDown);

                PromptClient.PrewarmInBackground();

                Assert.True(SpinWait.SpinUntil(() => PromptClient.IsPrewarmCompleted, 2000));
                Assert.True(PromptClient.IsLatchedDown);
            }
            finally
            {
                PromptClient.ResetSession();
                Environment.SetEnvironmentVariable("STARSHIP_DAEMON_PIPE", originalPipe);
            }
        }
    }
}
