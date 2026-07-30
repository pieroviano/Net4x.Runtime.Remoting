using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Net4x.AppDomains.Internal;

namespace Net4x.AppDomains.Host
{
    /// <summary>
    /// Resolves assemblies for the domain: ApplicationBase first, then PrivateBinPath, then the parent.
    /// </summary>
    /// <remarks>
    /// This is what makes a domain's probing path meaningful. Without it the child would only see the
    /// host's own directory, and a worker assembly deployed anywhere else would fail to load with a
    /// message pointing at the host rather than at the domain's configuration.
    /// </remarks>
    internal sealed class HostAssemblyResolver
    {
        private readonly List<string> _probePaths = new();
        private readonly ConcurrentDictionary<string, Assembly> _cache = new(StringComparer.Ordinal);

        /// <summary>Set once the parent hands us its resolver; null until then.</summary>
        public IParentAssemblyResolver? ParentResolver { get; set; }

        public HostAssemblyResolver(string applicationBase, string? privateBinPath)
        {
            if (!string.IsNullOrEmpty(applicationBase)) _probePaths.Add(applicationBase);

            if (!string.IsNullOrEmpty(privateBinPath))
            {
                foreach (var part in privateBinPath!.Split(Path.PathSeparator, ';'))
                {
                    if (part.Length == 0) continue;
                    _probePaths.Add(Path.IsPathRooted(part) ? part : Path.Combine(applicationBase, part));
                }
            }

            // The host's own directory last, so a domain's assemblies win over the host's copies.
            _probePaths.Add(AppContext.BaseDirectory);
        }

        public void Install()
            => AppDomain.CurrentDomain.AssemblyResolve += (_, args) => Resolve(args.Name, args.RequestingAssembly?.FullName);

        /// <remarks>
        /// Only successful resolves are cached. A failure is not a stable answer here: the parent's
        /// resolver is installed after this object is constructed, so anything probed in that window
        /// would otherwise be remembered as unresolvable and the parent never asked for it again.
        /// </remarks>
        private Assembly? Resolve(string fullName, string? requestingAssembly)
        {
            if (_cache.TryGetValue(fullName, out var cached)) return cached;

            var resolved = Probe(fullName) ?? AskParent(fullName, requestingAssembly);
            if (resolved != null) _cache[fullName] = resolved;
            return resolved;
        }

        private Assembly? Probe(string fullName)
        {
            var simpleName = new AssemblyName(fullName).Name;
            if (string.IsNullOrEmpty(simpleName)) return null;

            foreach (var directory in _probePaths)
            {
                foreach (var extension in new[] { ".dll", ".exe" })
                {
                    var candidate = Path.Combine(directory, simpleName + extension);
                    if (!File.Exists(candidate)) continue;
                    try { return Assembly.LoadFrom(candidate); }
                    catch (BadImageFormatException) { /* native or mismatched; keep probing */ }
                    catch (FileLoadException) { }
                }
            }

            return null;
        }

        /// <summary>
        /// Last resort: the parent may know where the assembly lives, or hold it in memory.
        /// </summary>
        private Assembly? AskParent(string name, string? requestingAssembly)
        {
            var parent = ParentResolver;
            if (parent == null) return null;

            AssemblyResolveResponse? response;
            try
            {
                response = parent.Resolve(new AssemblyResolveRequest(name, requestingAssembly));
            }
            catch (Exception)
            {
                // The parent declining, or the connection dropping, is a failed resolve — not a crash.
                return null;
            }

            if (response == null) return null;

            try
            {
                if (response.RawAssembly != null)
                    return response.RawSymbols != null
                        ? Assembly.Load(response.RawAssembly, response.RawSymbols)
                        : Assembly.Load(response.RawAssembly);

                if (!string.IsNullOrEmpty(response.Path) && File.Exists(response.Path))
                    return Assembly.LoadFrom(response.Path!);
            }
            catch (Exception)
            {
                return null;
            }

            return null;
        }

        /// <summary>Loads by path, falling back to the probe paths when given a bare file name.</summary>
        public Assembly LoadFromFile(string assemblyFile)
        {
            if (File.Exists(assemblyFile)) return Assembly.LoadFrom(assemblyFile);

            foreach (var directory in _probePaths)
            {
                var candidate = Path.Combine(directory, assemblyFile);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }

            throw new FileNotFoundException(
                $"Assembly file '{assemblyFile}' was not found. Probed: {string.Join(", ", _probePaths)}.",
                assemblyFile);
        }
    }
}
