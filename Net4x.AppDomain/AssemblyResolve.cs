using System.Reflection;

namespace System
{
    /// <summary>
    /// A child domain's request for an assembly it could not resolve locally.
    /// </summary>
    /// <remarks>
    /// The classic <see cref="ResolveEventHandler"/> returns an <see cref="Assembly"/>, which cannot
    /// cross a process boundary. The parent therefore answers with a path or with raw bytes, and the
    /// child does the loading.
    /// </remarks>
    [Serializable]
    public sealed class AssemblyResolveRequest
    {
        public AssemblyResolveRequest(string name, string? requestingAssembly)
        {
            Name = name;
            RequestingAssembly = requestingAssembly;
        }

        /// <summary>Full name of the assembly the child needs.</summary>
        public string Name { get; }

        /// <summary>Full name of the assembly whose load triggered this, when known.</summary>
        public string? RequestingAssembly { get; }

        public AssemblyName AssemblyName => new(Name);

        public override string ToString() => Name;
    }

    /// <summary>The parent's answer to an <see cref="AssemblyResolveRequest"/>.</summary>
    [Serializable]
    public sealed class AssemblyResolveResponse
    {
        private AssemblyResolveResponse() { }

        /// <summary>Path the child should load from. Must be reachable by the child process.</summary>
        public string? Path { get; private set; }

        /// <summary>Raw assembly image. Used when the assembly is not on disk where the child can see it.</summary>
        public byte[]? RawAssembly { get; private set; }

        /// <summary>Matching debug symbols, optional.</summary>
        public byte[]? RawSymbols { get; private set; }

        public static AssemblyResolveResponse FromPath(string path) => new() { Path = path };

        public static AssemblyResolveResponse FromBytes(byte[] rawAssembly, byte[]? rawSymbols = null)
            => new() { RawAssembly = rawAssembly, RawSymbols = rawSymbols };
    }

    /// <summary>Handles a child domain's assembly resolution request. Return null to decline.</summary>
    public delegate AssemblyResolveResponse? DomainAssemblyResolveHandler(
        ChildAppDomain domain, AssemblyResolveRequest request);
}
