using System;
using System.Linq;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class KeymapDetectorTests
    {
        [Fact]
        public void GetKeymap_DoesNotLoadPsReadLine()
        {
            bool loadedBefore = AppDomain.CurrentDomain.GetAssemblies()
                .Any(assembly => (assembly.GetName().Name ?? string.Empty).IndexOf("PSReadLine", StringComparison.OrdinalIgnoreCase) >= 0);

            string keymap = KeymapDetector.GetKeymap();

            Assert.Contains(keymap, new[] { "vi", "emacs" });
            if (!loadedBefore)
            {
                Assert.DoesNotContain(
                    AppDomain.CurrentDomain.GetAssemblies(),
                    assembly => (assembly.GetName().Name ?? string.Empty).IndexOf("PSReadLine", StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }
    }
}
