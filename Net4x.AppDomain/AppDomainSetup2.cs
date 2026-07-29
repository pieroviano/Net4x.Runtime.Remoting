using System.Collections.Generic;
using System.Runtime.Remoting.Channels;

namespace System
{
    /// <summary>
    /// Settings for a child application domain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Named with the <c>2</c> suffix because <see cref="AppDomainSetup"/> exists on net8.0 (with a
    /// read-only <c>ApplicationBase</c> and no public constructor) and so cannot be redefined. Classic
    /// property names are preserved, so porting a legacy setup block is a type-name change.
    /// </para>
    /// <para>
    /// Classic properties with no meaning off .NET Framework — <c>ShadowCopyFiles</c>,
    /// <c>LoaderOptimization</c>, evidence and permission sets — are deliberately <b>not</b> declared.
    /// A settable property that silently does nothing is a latent bug; a compile error is a prompt to
    /// think about what the code actually needed.
    /// </para>
    /// </remarks>
    public sealed class AppDomainSetup2
    {
        /// <summary>Root directory for assembly probing. Defaults to the parent's base directory.</summary>
        public string? ApplicationBase { get; set; }

        /// <summary>Extra probing directories, separated by <see cref="IO.Path.PathSeparator"/>.</summary>
        public string? PrivateBinPath { get; set; }

        /// <summary>Informational; surfaces as the domain's application name.</summary>
        public string? ApplicationName { get; set; }

        /// <summary>Config file the child should read, if any.</summary>
        public string? ConfigurationFile { get; set; }

        // ---- specific to a process-backed domain ----

        /// <summary>
        /// Explicit host program to launch, bypassing discovery. Set this when the parent is
        /// self-contained or single-file and the dotnet muxer cannot be located.
        /// </summary>
        public string? HostExecutable { get; set; }

        /// <summary>Extra environment variables for the child process.</summary>
        public IDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>How long to wait for the child to report readiness.</summary>
        public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>How long a graceful shutdown may take before the process is killed.</summary>
        public TimeSpan UnloadTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>Per-call timeout for calls into the domain.</summary>
        public TimeSpan CallTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Forward the child's stdout/stderr to <see cref="ChildAppDomain.OutputReceived"/>. On by
        /// default: a child that writes a diagnostic and exits is otherwise silent.
        /// </summary>
        public bool RedirectChildOutput { get; set; } = true;

        /// <summary>Values available to <see cref="ChildAppDomain.GetData"/> before the domain runs anything.</summary>
        public IDictionary<string, object?> InitialData { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

        /// <summary>
        /// Deserialization filter level inside the child, and for replies from it.
        /// </summary>
        /// <remarks>
        /// Defaults to <see cref="TypeFilterLevel.Full"/>, unlike a network endpoint. A child domain is
        /// spawned by the parent and runs as the same user, so it is inside the trust boundary rather
        /// than across it, and arbitrary application types are expected to flow both ways. Lower it if a
        /// domain runs code you do not trust — though a process boundary is not a security boundary
        /// between the same user's processes in any case.
        /// </remarks>
        public TypeFilterLevel TypeFilterLevel { get; set; } = TypeFilterLevel.Full;

        internal AppDomainSetup2 Clone()
        {
            var copy = new AppDomainSetup2
            {
                ApplicationBase = ApplicationBase,
                PrivateBinPath = PrivateBinPath,
                ApplicationName = ApplicationName,
                ConfigurationFile = ConfigurationFile,
                HostExecutable = HostExecutable,
                StartupTimeout = StartupTimeout,
                UnloadTimeout = UnloadTimeout,
                CallTimeout = CallTimeout,
                RedirectChildOutput = RedirectChildOutput,
                TypeFilterLevel = TypeFilterLevel,
            };
            foreach (var kv in Environment) copy.Environment[kv.Key] = kv.Value;
            foreach (var kv in InitialData) copy.InitialData[kv.Key] = kv.Value;
            return copy;
        }
    }
}
