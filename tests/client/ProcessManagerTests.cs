using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class ProcessManagerTests
    {
        [Fact]
        public void ResolveExecutable_PathWinsOverCurrentDirectory()
        {
            using TempTree tree = new TempTree();
            string cwd = tree.Directory("cwd");
            string pathDirectory = tree.Directory("path");
            tree.File("cwd", "sd-shadow.exe");
            string expected = tree.File("path", "sd-shadow.exe");

            FakeEnvironment env = new FakeEnvironment();
            env.Set("PATH", pathDirectory);
            env.Set("PATHEXT", ".EXE");
            ProcessManager manager = Create(env);

            Assert.Equal(expected, manager.ResolveExecutable("sd-shadow.exe", cwd, "C:\\"));
        }

        [Fact]
        public void ResolveExecutable_BareNameFallsBackToCurrentDirectoryWithPathExt()
        {
            using TempTree tree = new TempTree();
            string cwd = tree.Directory("cwd");
            string expected = tree.File("cwd", "sd-tool.exe");
            FakeEnvironment env = new FakeEnvironment();
            env.Set("PATH", tree.Directory("empty-path"));
            env.Set("PATHEXT", ".EXE");

            ProcessManager manager = Create(env);

            Assert.Equal(expected, manager.ResolveExecutable("sd-tool", cwd, "C:\\"));
        }

        [Fact]
        public void ResolveExecutable_TrimsQuotedPathEntries()
        {
            using TempTree tree = new TempTree();
            string pathDirectory = tree.Directory("path with spaces");
            string expected = tree.File("path with spaces", "sd.exe");
            FakeEnvironment env = new FakeEnvironment();
            env.Set("PATH", "\"" + pathDirectory + "\";" + tree.Directory("other"));
            env.Set("PATHEXT", ".EXE");

            ProcessManager manager = Create(env);

            Assert.Equal(expected, manager.ResolveExecutable("sd", tree.Directory("cwd"), "C:\\"));
        }

        [Fact]
        public void ResolveExecutable_UsesCallerLocationForRelativePaths()
        {
            using TempTree tree = new TempTree();
            string cwd = tree.Directory("cwd");
            string expected = Path.Combine(cwd, "tools", "sd.exe");
            string cwdExecutable = tree.File("cwd", "x.exe");
            string rootRelative = Path.GetPathRoot(cwd) + "tools\\root-sd.exe";
            ProcessManager manager = Create(new FakeEnvironment());

            Assert.Equal(expected, manager.ResolveExecutable("tools\\sd.exe", cwd, Path.GetPathRoot(cwd)));
            Assert.Equal(Path.GetFullPath(rootRelative), manager.ResolveExecutable("\\tools\\root-sd.exe", cwd, Path.GetPathRoot(cwd)));
            Assert.Equal(cwdExecutable, manager.ResolveExecutable("x.exe", cwd, Path.GetPathRoot(cwd)));
            Assert.Null(manager.ResolveExecutable("missing-bare.exe", cwd, Path.GetPathRoot(cwd)));
            Assert.Null(manager.ResolveExecutable("tools\\sd.exe", null, null));
        }

        [Fact]
        public void ResolveExecutable_FullyQualifiedPathIsPreservedEvenWhenMissing()
        {
            using TempTree tree = new TempTree();
            string path = Path.Combine(tree.Root, "not-there", "sd.exe");
            ProcessManager manager = Create(new FakeEnvironment());

            Assert.Equal(Path.GetFullPath(path), manager.ResolveExecutable(path, null, null));
            Assert.True(ProcessManager.IsFullyQualifiedPath(path));
            Assert.True(ProcessManager.IsFullyQualifiedPath("\\\\server\\share\\sd.exe"));
            Assert.False(ProcessManager.IsFullyQualifiedPath("\\root-relative.exe"));
            Assert.False(ProcessManager.IsFullyQualifiedPath("C:relative.exe"));
            Assert.False(ProcessManager.IsFullyQualifiedPath("sd.exe"));
        }

        [Fact]
        public void ResolveExecutable_DoesNotExpandWildcardNames()
        {
            using TempTree tree = new TempTree();
            string pathDirectory = tree.Directory("path");
            string cwd = tree.Directory("cwd");
            tree.File("path", "sd-wildcard-a.exe");
            FakeEnvironment env = new FakeEnvironment();
            env.Set("PATH", pathDirectory);
            env.Set("PATHEXT", ".EXE");
            ProcessManager manager = Create(env);

            Assert.Null(manager.ResolveExecutable("sd-wildcard-*", cwd, "C:\\"));
        }

        [Fact]
        public void FindParkingDirectory_SkipsMissingFilesAndRepositories()
        {
            using TempTree tree = new TempTree();
            string file = tree.File(".", "not-a-directory.txt");
            string repo = tree.Directory("repo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            string repoSibling = tree.Directory("repo-sibling");
            Directory.CreateDirectory(Path.Combine(repoSibling, ".git"));
            Directory.CreateDirectory(Path.Combine(repo, "child"));
            string valid = tree.Directory("valid");
            FakeEnvironment env = new FakeEnvironment();
            env.Set("SystemRoot", file);
            env.Set("TEMP", Path.Combine(repo, "child"));
            env.Set("TMP", valid);

            ProcessManager manager = Create(env);

            Assert.Equal(Path.GetFullPath(valid), manager.FindParkingDirectory());
            Assert.Null(Create(MissingEnvironment()).FindParkingDirectory());
        }

        [Fact]
        public void FindParkingDirectory_TreatsGitFileAsWorktreeMarker()
        {
            using TempTree tree = new TempTree();
            string worktree = tree.Directory("worktree");
            Directory.CreateDirectory(Path.Combine(worktree, ".git"));
            File.WriteAllText(Path.Combine(worktree, ".git", "HEAD"), "ref: refs/heads/main");
            File.Delete(Path.Combine(worktree, ".git", "HEAD"));
            Directory.Delete(Path.Combine(worktree, ".git"));
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: C:/real/.git/worktrees/wt");
            FakeEnvironment env = new FakeEnvironment();
            env.Set("SystemRoot", Path.Combine(worktree, "nested"));
            Directory.CreateDirectory(Path.Combine(worktree, "nested"));
            env.Set("TEMP", Path.Combine(worktree, ".git"));
            env.Set("TMP", tree.Directory("safe"));

            ProcessManager manager = Create(env);

            Assert.Equal(Path.GetFullPath(Path.Combine(tree.Root, "safe")), manager.FindParkingDirectory());
            Assert.True(File.Exists(Path.Combine(worktree, ".git")));
        }

        [Fact]
        public void StartIfNeeded_ResolvesBeforeChangingWorkingDirectoryAndReleasesLock()
        {
            using TempTree tree = new TempTree();
            string pathDirectory = tree.Directory("path");
            string executable = tree.File("path", "sd-start.exe");
            string park = tree.Directory("park");
            FakeEnvironment env = new FakeEnvironment();
            env.Set("PATH", pathDirectory + ";" + tree.Directory("other"));
            env.Set("PATHEXT", ".EXE");
            env.Set("SystemRoot", park);
            env.Set("TEMP", tree.Directory("empty-temp"));
            env.Set("TMP", tree.Directory("empty-tmp"));
            FakeProcessSystem processes = new FakeProcessSystem();
            FakeLaunchLock launchLock = new FakeLaunchLock();
            ProcessManager manager = new ProcessManager(processes, launchLock, env.Get);

            bool launched = manager.StartIfNeeded("sd-start.exe", tree.Directory("cwd"), "C:\\");

            Assert.True(launched);
            Assert.Equal(executable, processes.Starts[0].FileName);
            Assert.Equal(park, processes.Starts[0].WorkingDirectory);
            Assert.Equal(1, launchLock.AcquireCount);
            Assert.False(launchLock.Held);
        }

        [Fact]
        public void StartIfNeeded_DoesNotLaunchWhenImageNameIsAlreadyRunning()
        {
            FakeProcessSystem processes = new FakeProcessSystem
            {
                GetIds = name => new[] { 42 },
            };
            FakeLaunchLock launchLock = new FakeLaunchLock();
            ProcessManager manager = new ProcessManager(processes, launchLock, MissingEnvironment().Get);

            bool launched = manager.StartIfNeeded("C:\\missing\\sd-running.exe", null, null);

            Assert.False(launched);
            Assert.Empty(processes.Starts);
            Assert.Equal(new[] { "sd-running" }, processes.RequestedNames);
            Assert.Equal(1, launchLock.AcquireCount);
            Assert.False(launchLock.Held);
        }

        [Fact]
        public void StartIfNeeded_UsesLiteralImageNameForWildcardCharacters()
        {
            using TempTree tree = new TempTree();
            string park = tree.Directory("park");
            FakeProcessSystem processes = new FakeProcessSystem();
            FakeEnvironment env = new FakeEnvironment();
            env.Set("SystemRoot", park);
            ProcessManager manager = new ProcessManager(processes, new FakeLaunchLock(), env.Get);
            string executable = tree.File("root", "sd[1].exe");

            manager.StartIfNeeded(executable, tree.Directory("root"), "C:\\");

            Assert.Equal(new[] { "sd[1]" }, processes.RequestedNames);
            Assert.Equal(executable, processes.Starts[0].FileName);
        }

        [Fact]
        public void StartIfNeeded_MissingBareExecutable_ThrowsAndReleasesLock()
        {
            FakeProcessSystem processes = new FakeProcessSystem();
            FakeLaunchLock launchLock = new FakeLaunchLock();
            ProcessManager manager = new ProcessManager(processes, launchLock, MissingEnvironment().Get);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => manager.StartIfNeeded("no-such-daemon", null, null));

            Assert.Equal("starship-daemon executable not found: 'no-such-daemon'", error.Message);
            Assert.Empty(processes.Starts);
            Assert.False(launchLock.Held);
        }

        [Fact]
        public void StartIfNeeded_LaunchErrorIsWrappedAndLockIsReleased()
        {
            using TempTree tree = new TempTree();
            string executable = tree.File("root", "sd-fail.exe");
            FakeProcessSystem processes = new FakeProcessSystem
            {
                StartError = new System.ComponentModel.Win32Exception(5, "access denied"),
            };
            FakeLaunchLock launchLock = new FakeLaunchLock();
            ProcessManager manager = new ProcessManager(processes, launchLock, MissingEnvironment().Get);

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => manager.StartIfNeeded(executable, tree.Root, "C:\\"));

            Assert.Contains("failed to start starship-daemon", error.Message);
            Assert.Contains("access denied", error.Message);
            Assert.False(launchLock.Held);
        }

        [Fact]
        public void Stop_KillsAllMatchingProcessesAndWaitsForExit()
        {
            FakeProcessSystem processes = new FakeProcessSystem();
            processes.Alive.Add(10);
            processes.Alive.Add(11);
            int postKillLookups = 0;
            processes.GetIds = name =>
            {
                if (processes.Killed.Count == 2)
                {
                    postKillLookups++;
                    if (postKillLookups >= 2)
                    {
                        processes.Alive.Clear();
                    }
                }

                return processes.Alive.ToArray();
            };
            ProcessManager manager = new ProcessManager(processes, new FakeLaunchLock(), MissingEnvironment().Get, 1000, _ => { });

            bool stopped = manager.Stop("C:\\tools\\starship-daemon-fork.exe");

            Assert.True(stopped);
            Assert.Equal(new[] { 10, 11 }, processes.Killed);
            Assert.Empty(processes.Alive);
            Assert.Equal(new[] { "starship-daemon-fork" }, processes.RequestedNames.Distinct());
        }

        [Fact]
        public void Stop_ReturnsFalseWhenProcessRemainsAfterTimeout()
        {
            FakeProcessSystem processes = new FakeProcessSystem();
            processes.Alive.Add(10);
            processes.GetIds = name => processes.Alive.ToArray();
            ProcessManager manager = new ProcessManager(processes, new FakeLaunchLock(), MissingEnvironment().Get, 0, _ => { });

            bool stopped = manager.Stop("C:\\tools\\sd.exe");

            Assert.False(stopped);
            Assert.Equal(new[] { 10 }, processes.Killed);
            Assert.Single(processes.Alive);
        }

        [Fact]
        public void Stop_AttemptsEveryProcessAndSurfacesKillFailure()
        {
            FakeProcessSystem processes = new FakeProcessSystem();
            processes.Alive.Add(10);
            processes.Alive.Add(11);
            processes.GetIds = name => processes.Alive.ToArray();
            processes.KillError = id => id == 10 ? new InvalidOperationException("access denied") : null;
            processes.OnKill = id => processes.Alive.Remove(id);
            ProcessManager manager = new ProcessManager(processes, new FakeLaunchLock(), MissingEnvironment().Get, 1000, _ => { });

            StarshipDaemonException error = Assert.Throws<StarshipDaemonException>(
                () => manager.Stop("C:\\tools\\sd.exe"));

            Assert.Contains("failed to stop starship-daemon process 'sd'", error.Message);
            Assert.Contains("access denied", error.Message);
            Assert.Equal(new[] { 10, 11 }, processes.Killed);
            Assert.DoesNotContain(11, processes.Alive);
        }

        [Fact]
        public void Stop_NoProcessesOrEmptyPath_IsSuccessful()
        {
            FakeProcessSystem processes = new FakeProcessSystem();
            ProcessManager manager = new ProcessManager(processes, new FakeLaunchLock(), MissingEnvironment().Get);

            Assert.True(manager.Stop(string.Empty));
            Assert.True(manager.Stop("C:\\tools\\sd-absent.exe"));
            Assert.Empty(processes.Killed);
        }

        [Fact]
        public async Task MutexLaunchLock_SerializesAcquireAndHandlesAbandonedOwner()
        {
            string name = @"Local\starship-daemon-test-" + Guid.NewGuid().ToString("N");
            MutexLaunchLock launchLock = new MutexLaunchLock();
            IDisposable first = launchLock.Acquire(name);
            ManualResetEventSlim acquired = new ManualResetEventSlim(false);
            Task second = Task.Run(() =>
            {
                using (launchLock.Acquire(name))
                {
                    acquired.Set();
                }
            });

            try
            {
                Assert.False(acquired.Wait(100));
                first.Dispose();
                Assert.True(acquired.Wait(2000));
                await second.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                first.Dispose();
            }

            string abandonedName = @"Local\starship-daemon-test-" + Guid.NewGuid().ToString("N");
            using (Mutex keeper = new Mutex(false, abandonedName))
            {
                Exception? ownerError = null;
                Thread owner = new Thread(() =>
                {
                    try
                    {
                        using (Mutex abandoned = new Mutex(false, abandonedName))
                        {
                            if (!abandoned.WaitOne(1000))
                            {
                                throw new TimeoutException("owner thread could not acquire test mutex");
                            }
                        }

                        // Exit while still owning the mutex. The keeper handle preserves
                        // the kernel object so the next waiter observes an abandoned mutex.
                    }
                    catch (Exception exception)
                    {
                        ownerError = exception;
                    }
                });
                owner.Start();
                owner.Join();
                Assert.Null(ownerError);

                using (launchLock.Acquire(abandonedName))
                {
                }
            }
        }

        private static ProcessManager Create(FakeEnvironment env)
        {
            return new ProcessManager(new FakeProcessSystem(), new FakeLaunchLock(), env.Get);
        }

        private static FakeEnvironment MissingEnvironment()
        {
            return new FakeEnvironment();
        }
    }

    internal sealed class FakeEnvironment
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public void Set(string name, string value)
        {
            _values[name] = value;
        }

        public string? Get(string name)
        {
            return _values.TryGetValue(name, out string? value) ? value : null;
        }
    }

    internal sealed class FakeProcessSystem : IProcessSystem
    {
        public Func<string, int[]> GetIds { get; set; } = _ => Array.Empty<int>();

        public List<string> RequestedNames { get; } = new List<string>();

        public List<int> Alive { get; } = new List<int>();

        public List<int> Killed { get; } = new List<int>();

        public List<StartCall> Starts { get; } = new List<StartCall>();

        public Exception? StartError { get; set; }

        public Func<int, Exception?>? KillError { get; set; }

        public Action<int>? OnKill { get; set; }

        public int[] GetProcessIds(string imageName)
        {
            RequestedNames.Add(imageName);
            return GetIds(imageName);
        }

        public void Start(string fileName, string? workingDirectory)
        {
            if (StartError != null)
            {
                throw StartError;
            }

            Starts.Add(new StartCall(fileName, workingDirectory));
        }

        public void Kill(int processId)
        {
            Killed.Add(processId);
            Exception? error = KillError?.Invoke(processId);
            if (error != null)
            {
                throw error;
            }

            OnKill?.Invoke(processId);
        }
    }

    internal sealed class StartCall
    {
        public StartCall(string fileName, string? workingDirectory)
        {
            FileName = fileName;
            WorkingDirectory = workingDirectory;
        }

        public string FileName { get; }

        public string? WorkingDirectory { get; }
    }

    internal sealed class FakeLaunchLock : ILaunchLock
    {
        public int AcquireCount { get; private set; }

        public bool Held { get; private set; }

        public IDisposable Acquire(string name)
        {
            AcquireCount++;
            Held = true;
            return new Lease(this);
        }

        private sealed class Lease : IDisposable
        {
            private FakeLaunchLock? _owner;

            public Lease(FakeLaunchLock owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                if (_owner != null)
                {
                    _owner.Held = false;
                    _owner = null;
                }
            }
        }
    }

    internal sealed class TempTree : IDisposable
    {
        public TempTree()
        {
            Root = Path.Combine(Path.GetTempPath(), "starship-daemon-tests-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Directory(string relative)
        {
            string path = Path.Combine(Root, relative);
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        public string File(string directory, string name)
        {
            string directoryPath = Directory(directory);
            string path = Path.Combine(directoryPath, name);
            using (System.IO.File.Create(path))
            {
            }

            return path;
        }

        public void Dispose()
        {
            try
            {
                if (System.IO.Directory.Exists(Root))
                {
                    System.IO.Directory.Delete(Root, true);
                }
            }
            catch
            {
                // Best-effort cleanup of test files.
            }
        }
    }
}
