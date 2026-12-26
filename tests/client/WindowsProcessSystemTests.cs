using System;
using System.Diagnostics;
using System.Threading;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class WindowsProcessSystemTests
    {
        [Fact]
        public void GetProcessIds_FindsCurrentProcessByImageName()
        {
            using Process current = Process.GetCurrentProcess();
            WindowsProcessSystem system = new WindowsProcessSystem();

            int[] ids = system.GetProcessIds(current.ProcessName);

            Assert.Contains(current.Id, ids);
            Assert.Empty(system.GetProcessIds("starship-daemon-no-such-process-" + Guid.NewGuid().ToString("N")));
        }

        [Fact]
        public void RunningDaemonMarker_DetectsReleasedMutexByName()
        {
            string image = "sd-marker-" + Guid.NewGuid().ToString("N");
            string mutexName = RunningDaemonMarker.GetMutexName(image);
            Assert.EndsWith(image.ToLowerInvariant(), mutexName);

            using (Mutex mutex = new Mutex(false, mutexName))
            {
                Assert.True(RunningDaemonMarker.IsPresent(image));
            }

            Assert.False(RunningDaemonMarker.IsPresent(image));
        }
    }
}
