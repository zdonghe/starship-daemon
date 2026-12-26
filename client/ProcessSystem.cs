using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace StarshipDaemon.Client
{
    internal interface IProcessSystem
    {
        int[] GetProcessIds(string imageName);

        void Start(string fileName, string? workingDirectory);

        void Kill(int processId);
    }

    internal static class RunningDaemonMarker
    {
        private const string Prefix = @"Local\starship-daemon-running-";
        private const uint Synchronize = 0x00100000;

        internal static string GetMutexName(string processName)
        {
            char[] lower = processName.ToCharArray();
            for (int index = 0; index < lower.Length; index++)
            {
                char value = lower[index];
                if (value >= 'A' && value <= 'Z')
                {
                    lower[index] = (char)(value + ('a' - 'A'));
                }
            }

            return Prefix + new string(lower);
        }

        public static bool IsPresent(string processName)
        {
            IntPtr handle = NativeMethods.OpenMutexW(Synchronize, false, GetMutexName(processName));
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            NativeMethods.CloseHandle(handle);
            return true;
        }

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "OpenMutexW", SetLastError = true)]
            public static extern IntPtr OpenMutexW(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseHandle(IntPtr handle);
        }
    }

    internal interface ILaunchLock
    {
        IDisposable Acquire(string name);
    }

    internal sealed class WindowsProcessSystem : IProcessSystem
    {
        public int[] GetProcessIds(string imageName)
        {
            IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(
                NativeMethods.Th32csSnapProcess,
                0);
            if (snapshot == NativeMethods.InvalidHandleValue || snapshot == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                throw new StarshipDaemonException(
                    "failed to inspect processes named '" + imageName + "': "
                    + new Win32Exception(error).Message,
                    new Win32Exception(error));
            }

            try
            {
                NativeMethods.ProcessEntry32 entry = new NativeMethods.ProcessEntry32
                {
                    Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry32>(),
                };

                if (!NativeMethods.Process32FirstW(snapshot, ref entry))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == NativeMethods.ErrorNoMoreFiles)
                    {
                        return Array.Empty<int>();
                    }

                    throw new StarshipDaemonException(
                        "failed to inspect processes named '" + imageName + "': "
                        + new Win32Exception(error).Message,
                        new Win32Exception(error));
                }

                List<int> ids = new List<int>();
                do
                {
                    if (NativeMethods.ImageStemEquals(ref entry, imageName))
                    {
                        ids.Add(unchecked((int)entry.ProcessId));
                    }
                }
                while (NativeMethods.Process32NextW(snapshot, ref entry));

                return ids.ToArray();
            }
            finally
            {
                NativeMethods.CloseHandle(snapshot);
            }
        }

        public void Start(string fileName, string? workingDirectory)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            if (workingDirectory != null)
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            Process? process = null;
            try
            {
                process = Process.Start(startInfo);
                if (process == null)
                {
                    throw new StarshipDaemonException("the operating system did not create a daemon process");
                }
            }
            finally
            {
                process?.Dispose();
            }
        }

        public void Kill(int processId)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(processId);
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (Exception ex)
            {
                throw new StarshipDaemonException(
                    "failed to open starship-daemon process " + processId + ": " + GetMessage(ex),
                    ex);
            }

            using (process)
            {
                try
                {
                    if (process.HasExited)
                    {
                        return;
                    }

                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The process exited between the lookup and Kill.
                }
                catch (Win32Exception ex)
                {
                    bool exited = false;
                    try
                    {
                        exited = process.HasExited;
                    }
                    catch
                    {
                        // If exit state cannot be read, surface the original kill failure.
                    }

                    if (exited)
                    {
                        return;
                    }

                    throw new StarshipDaemonException(
                        "failed to stop starship-daemon process " + processId + ": " + GetMessage(ex),
                        ex);
                }
            }
        }

        private static string GetMessage(Exception exception)
        {
            Exception current = exception;
            while (current is AggregateException && current.InnerException != null)
            {
                current = current.InnerException;
            }

            return current.Message;
        }

        private static class NativeMethods
        {
            public const uint Th32csSnapProcess = 0x00000002;
            public const int ErrorNoMoreFiles = 18;

            public static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseHandle(IntPtr handle);

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public unsafe struct ProcessEntry32
            {
                public uint Size;
                public uint UsageCount;
                public uint ProcessId;
                public IntPtr DefaultHeapId;
                public uint ModuleId;
                public uint ThreadCount;
                public uint ParentProcessId;
                public int BasePriority;
                public uint Flags;
                public fixed char ExeFile[260];
            }

            public static unsafe bool ImageStemEquals(ref ProcessEntry32 entry, string expectedStem)
            {
                fixed (char* image = entry.ExeFile)
                {
                    int length = 0;
                    while (length < 260 && image[length] != '\0')
                    {
                        length++;
                    }

                    int stemLength = length;
                    for (int index = length - 1; index >= 0; index--)
                    {
                        if (image[index] == '.')
                        {
                            stemLength = index;
                            break;
                        }
                    }

                    return new ReadOnlySpan<char>(image, stemLength).Equals(
                        expectedStem.AsSpan(),
                        StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    internal sealed class MutexLaunchLock : ILaunchLock
    {
        private const int MutexWaitTimeoutMilliseconds = 10000;

        public IDisposable Acquire(string name)
        {
            Mutex? mutex = null;
            try
            {
                mutex = new Mutex(false, name);
                try
                {
                    if (!mutex.WaitOne(MutexWaitTimeoutMilliseconds))
                    {
                        throw new StarshipDaemonException(
                            "timed out waiting for the starship-daemon launch lock after 10s");
                    }
                }
                catch (AbandonedMutexException)
                {
                    // Ownership transfers to this waiter when the previous owner exits.
                }

                MutexLease lease = new MutexLease(mutex);
                mutex = null;
                return lease;
            }
            catch (StarshipDaemonException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new StarshipDaemonException("failed to acquire the starship-daemon launch lock: " + ex.Message, ex);
            }
            finally
            {
                mutex?.Dispose();
            }
        }

        private sealed class MutexLease : IDisposable
        {
            private Mutex? _mutex;

            public MutexLease(Mutex mutex)
            {
                _mutex = mutex;
            }

            public void Dispose()
            {
                Mutex? mutex = _mutex;
                if (mutex == null)
                {
                    return;
                }

                _mutex = null;
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                    // Releasing after an abandoned acquisition is best effort.
                }
                finally
                {
                    mutex.Dispose();
                }
            }
        }
    }
}
