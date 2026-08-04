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
            => Candidates(HostName + (IsWindows ? ".exe" : string.Empty), attempted);

        private static IEnumerable<string> HostDllCandidates(List<string> attempted)
            => Candidates(HostName + ".dll", attempted);

        private static IEnumerable<string> Candidates(string fileName, List<string> attempted)
        {
            foreach (var root in SearchRoots())
            {
                var bare = Path.Combine(root, fileName);
                attempted.Add(bare);
                yield return bare;

                foreach (var moniker in ToolsMonikers(root))
                {
                    var full = Path.Combine(root, "tools", moniker, fileName);
                    attempted.Add(full);
                    yield return full;
                }
            }
        }

        /// <summary>
        /// The <c>tools/&lt;tfm&gt;</c> subdirectories under <paramref name="root"/>, best match first.
        /// </summary>
        /// <remarks>
        /// The host is shipped once per target framework, and a child running an older runtime than the
        /// parent cannot load the parent's assemblies at all — the types simply fail to resolve, which
        /// surfaces as "type not found in assembly" rather than anything that names the real cause. So
        /// the runtime the parent is on decides the order: an exact match, then the closest older host,
        /// and only then a newer one.
        ///
        /// Enumerated rather than computed because the parent is netstandard2.0 and cannot know which
        /// monikers the host was actually built for.
        /// </remarks>
        private static IEnumerable<string> ToolsMonikers(string root)
        {
            var tools = Path.Combine(root, "tools");
            if (!Directory.Exists(tools))
            {
                // Nothing to enumerate, but the caller still records what it looked for.
                yield return "net" + RunningVersion.Major + ".0";
                yield break;
            }

            var running = RunningVersion;
            var older = new List<KeyValuePair<Version, string>>();
            var newer = new List<KeyValuePair<Version, string>>();

            foreach (var directory in Directory.GetDirectories(tools))
            {
                var name = Path.GetFileName(directory);
                var version = ParseMoniker(name);
                if (version == null) continue;

                (version <= running ? older : newer).Add(
                    new KeyValuePair<Version, string>(version, name));
            }

            older.Sort((a, b) => b.Key.CompareTo(a.Key));   // newest usable first
            newer.Sort((a, b) => a.Key.CompareTo(b.Key));   // least excessive first

            foreach (var entry in older) yield return entry.Value;
            foreach (var entry in newer) yield return entry.Value;
        }

        /// <summary>Parses <c>net8.0</c> / <c>netcoreapp3.1</c>; null for anything else.</summary>
        private static Version? ParseMoniker(string name)
        {
            var digits = name.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase)
                ? name.Substring("netcoreapp".Length)
                : name.StartsWith("net", StringComparison.OrdinalIgnoreCase)
                    ? name.Substring("net".Length)
                    : null;

            if (digits == null || digits.Length == 0) return null;

            // net472 and friends are .NET Framework monikers; the host is never built for one.
            if (digits.IndexOf('.') < 0) return null;

            return Version.TryParse(digits, out var version) ? version : null;
        }

        /// <summary>
        /// The runtime the parent process is on. On .NET Core 3.0 and later this is the real runtime
        /// version; on .NET Framework it is 4.x, which correctly ranks every host build as "newer".
        /// </summary>
        private static Version RunningVersion => Environment.Version;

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
