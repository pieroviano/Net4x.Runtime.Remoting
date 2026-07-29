using System.Runtime.Remoting;
using Net4x.AppDomains.Internal;

namespace System
{
    /// <summary>
    /// Creates and manages child application domains, each backed by its own process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In namespace <c>System</c> deliberately, so these extensions are in scope wherever
    /// <c>using System;</c> already is — no new import, no type alias, no <c>extern alias</c>.
    /// </para>
    /// <para>
    /// C# has no static extension methods, so the classic statics have no direct equivalent:
    /// </para>
    /// <code>
    /// // before                                  after
    /// AppDomain.CreateDomain("worker")           AppDomain.CurrentDomain.CreateChildDomain("worker")
    /// AppDomain.Unload(domain)                   domain.Unload()
    /// </code>
    /// </remarks>
    public static class AppDomainExtensions
    {
        /// <summary>Creates a child domain with default settings.</summary>
        public static ChildAppDomain CreateChildDomain(this AppDomain parent, string friendlyName)
            => CreateChildDomain(parent, friendlyName, new AppDomainSetup2());

        /// <summary>Creates a child domain.</summary>
        /// <param name="parent">The current domain. Present so this reads as an AppDomain operation.</param>
        /// <param name="friendlyName">Name for the domain; appears in diagnostics.</param>
        /// <param name="setup">Probing paths, timeouts, environment and seeded data.</param>
        public static ChildAppDomain CreateChildDomain(this AppDomain parent, string friendlyName, AppDomainSetup2 setup)
        {
            if (parent == null) throw new ArgumentNullException(nameof(parent));
            if (string.IsNullOrEmpty(friendlyName)) throw new ArgumentNullException(nameof(friendlyName));
            if (setup == null) throw new ArgumentNullException(nameof(setup));

            // Snapshot the settings: a caller mutating the setup afterwards must not change a domain
            // that is already running under them.
            var effective = setup.Clone();
            effective.ApplicationBase ??= AppContext.BaseDirectory;

            DomainRegistry.EnsureClientChannel();
            RemotingConfiguration.AllowAssembly(typeof(ChildAppDomain).Assembly);

            var process = DomainProcess.Start(friendlyName, effective);

            ChildAppDomain domain;
            try
            {
                var url = $"tcp://127.0.0.1:{process.Port}/{process.ControllerUri}";
                var controller = (IDomainController)RemotingServices.Connect(typeof(IDomainController), url);

                domain = new ChildAppDomain(friendlyName, effective, process, controller);

                foreach (var kv in effective.InitialData)
                    domain.SetData(kv.Key, kv.Value);
            }
            catch (Exception)
            {
                // A domain we could not finish wiring up must not be left running.
                process.KillNow();
                process.Dispose();
                throw;
            }

            DomainRegistry.Add(domain);
            return domain;
        }

        /// <summary>Every child domain this process currently owns.</summary>
        public static ChildAppDomain[] GetChildDomains(this AppDomain parent) => DomainRegistry.All;

        /// <summary>
        /// Unloads a child domain. Provided for symmetry with the classic
        /// <c>AppDomain.Unload(domain)</c>; <see cref="ChildAppDomain.Unload"/> is equivalent.
        /// </summary>
        public static void UnloadChildDomain(this AppDomain parent, ChildAppDomain domain)
        {
            if (domain == null) throw new ArgumentNullException(nameof(domain));
            domain.Unload();
        }
    }
}
