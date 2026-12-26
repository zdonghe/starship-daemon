using System;
using System.Reflection;
using System.Threading;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// Returns the current PSReadLine keymap without loading PSReadLine.
    /// </summary>
    public static class KeymapDetector
    {
        private static readonly object Gate = new object();
        private static Func<bool>? _inViCommandMode;

        static KeymapDetector()
        {
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            RefreshFromLoadedAssemblies();
        }

        public static string GetKeymap()
        {
            Func<bool>? probe = Volatile.Read(ref _inViCommandMode);
            if (probe == null)
            {
                return "emacs";
            }

            try
            {
                return probe() ? "vi" : "emacs";
            }
            catch
            {
                lock (Gate)
                {
                    _inViCommandMode = null;
                }

                return "emacs";
            }
        }

        private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
        {
            if (!IsPsReadLineAssembly(args.LoadedAssembly))
            {
                return;
            }

            lock (Gate)
            {
                if (_inViCommandMode == null)
                {
                    _inViCommandMode = TryCreateProbe(args.LoadedAssembly);
                }
            }
        }

        private static void RefreshFromLoadedAssemblies()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!IsPsReadLineAssembly(assembly))
                {
                    continue;
                }

                Func<bool>? probe = TryCreateProbe(assembly);
                if (probe != null)
                {
                    Volatile.Write(ref _inViCommandMode, probe);
                    return;
                }
            }
        }

        private static bool IsPsReadLineAssembly(Assembly assembly)
        {
            string? name = assembly.GetName().Name;
            return name != null && name.IndexOf("PSReadLine", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Func<bool>? TryCreateProbe(Assembly assembly)
        {
            try
            {
                Type? type = assembly.GetType("Microsoft.PowerShell.PSConsoleReadLine", false);
                if (type == null)
                {
                    return null;
                }

                MethodInfo? method = type.GetMethod(
                    "InViCommandMode",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    Type.EmptyTypes,
                    null);

                if (method == null || method.ReturnType != typeof(bool))
                {
                    return null;
                }

                return (Func<bool>?)Delegate.CreateDelegate(typeof(Func<bool>), method, false);
            }
            catch
            {
                return null;
            }
        }
    }
}
