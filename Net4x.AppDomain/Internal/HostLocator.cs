using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace Net4x.AppDomains.Internal
{
    /// <summary>How to start the domain host: a program plus the arguments that precede ours.</summary>
    internal sealed class HostCommand
    {
        public HostCommand(string fileName, string prefixArguments)
        {
            FileName = fileName;
            PrefixArguments = prefixArguments;
        }

        public string FileName { get; }

        /// <summary>Empty for a native apphost; <c>exec "…Host.dll"</c> when going through the muxer.</summary>
        public string PrefixArguments { get; }

        public override string ToString() =>
            PrefixArguments.Length == 0 ? FileName : FileName + " " + PrefixArguments;
    }

    /// <summary>
    /// Finds the host program that a child domain runs.
    /// </summary>
    /// <remarks>
    /// Every failure here surfaces as "the domain would not start", which is miserable to diagnose, so
    /// the search records what it tried and reports the whole list.
    /// </remarks>
    internal static class HostLocator
    {
        private const string HostName = "Net4x.AppDomain.Host";

        public static HostCommand Locate(string? explicitHost)
        {
            var attempted = new List<string>();

            if (!string.IsNullOrEmpty(explicitHost))
            {
                if (File.Exists(explicitHost!))
                    return explicitHost!.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        ? new HostCommand(FindMuxer(attempted), $"exec {DomainProcess.Quote(explicitHost!)}")
                        : new HostCommand(explicitHost!, string.Empty);

                throw new FileNotFoundException(
                    $"AppDomainSetup2.HostExecutable points at '{explicitHost}', which does not exist.");
            }

            // A native apphost next to the library needs no muxer at all.
            foreach (var candidate in AppHostCandidates(attempted))
                if (File.Exists(candidate))
                    return new HostCommand(candidate, string.Empty);

            foreach (var candidate in HostDllCandidates(attempted))
                if (File.Exists(candidate))
                    return new HostCommand(FindMuxer(attempted), $"exec {DomainProcess.Quote(candidate)}");

            throw new FileNotFoundException(
                $"Cannot find the child domain host ({HostName}). Searched:{Environment.NewLine}  " +
                string.Join(Environment.NewLine + "  ", attempted) + Environment.NewLine +
                "Set AppDomainSetup2.HostExecutable to point at it explicitly, or make sure the " +
                $"{HostName} output is deployed alongside Net4x.AppDomain.dll.");
        }

        private static IEnumerable<string> SearchRoots()
        {
            var libraryDirectory = Path.GetDirectoryName(typeof(HostLocator).Assembly.Location);
            if (!string.IsNullOrEmpty(libraryDirectory)) yield return libraryDirectory!;

            var baseDirectory = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDirectory) &&
                !string.Equals(baseDirectory, libraryDirectory, StringComparison.OrdinalIgnoreCase))
                yield return baseDirectory;
        }

        private static IEnumerable<string> AppHostCandidates(List<string> attempted)
        {
            var exeName = HostName + (IsWindows ? ".exe" : string.Empty);
            foreach (var root in SearchRoots())
            {
                foreach (var relative in new[] { exeName, Path.Combine("tools", "net8.0", exeName) })
                {
                    var full = Path.Combine(root, relative);
                    attempted.Add(full);
                    yield return full;
                }
            }
        }

        private static IEnumerable<string> HostDllCandidates(List<string> attempted)
        {
            var dllName = HostName + ".dll";
            foreach (var root in SearchRoots())
            {
                foreach (var relative in new[] { dllName, Path.Combine("tools", "net8.0", dllName) })
                {
                    var full = Path.Combine(root, relative);
                    attempted.Add(full);
                    yield return full;
                }
            }
        }

        /// <summary>
        /// Locates the dotnet muxer. Ordered most to least reliable; a self-contained or single-file
        /// parent may have none of these, which is what HostExecutable is for.
        /// </summary>
        private static string FindMuxer(List<string> attempted)
        {
            // Set by the SDK and by the muxer itself, and points at the exact dotnet in use.
            var fromEnvironment = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (!string.IsNullOrEmpty(fromEnvironment) && File.Exists(fromEnvironment!))
                return fromEnvironment!;
            attempted.Add("DOTNET_HOST_PATH=" + (fromEnvironment ?? "<unset>"));

            // The parent itself may have been launched through the muxer.
            var current = CurrentProcessPath();
            if (!string.IsNullOrEmpty(current))
            {
                var fileName = Path.GetFileNameWithoutExtension(current);
                if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
                    return current!;
                attempted.Add("current process = " + current);
            }

            var onPath = SearchPath(IsWindows ? "dotnet.exe" : "dotnet");
            if (onPath != null) return onPath;
            attempted.Add("dotnet on PATH");

            throw new FileNotFoundException(
                "Cannot locate the dotnet host needed to start a child domain. Tried:" + Environment.NewLine + "  " +
                string.Join(Environment.NewLine + "  ", attempted) + Environment.NewLine +
                "Set AppDomainSetup2.HostExecutable to a native host executable to avoid needing it.");
        }

        private static string? CurrentProcessPath()
        {
            try
            {
#if NET6_0_OR_GREATER
                return Environment.ProcessPath;
#else
                using var process = Process.GetCurrentProcess();
                return process.MainModule?.FileName;
#endif
            }
            catch (Exception)
            {
                return null;   // MainModule can be denied; not fatal, just move on
            }
        }

        private static string? SearchPath(string fileName)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path)) return null;

            foreach (var directory in path!.Split(Path.PathSeparator))
            {
                if (directory.Length == 0) continue;
                try
                {
                    var candidate = Path.Combine(directory, fileName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry is not worth failing over.
                }
            }
            return null;
        }

        private static bool IsWindows =>
            Environment.OSVersion.Platform is PlatformID.Win32NT or PlatformID.Win32Windows;
    }
}
