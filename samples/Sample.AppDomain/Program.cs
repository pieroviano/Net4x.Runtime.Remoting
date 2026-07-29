using System;
using System.Diagnostics;
using System.Linq;

namespace Sample.AppDomains
{
    /// <summary>
    /// Everything the classic AppDomain was used for, running against process-backed domains.
    ///
    /// Each check prints PASS or FAIL; the exit code is the number of failures, so this doubles as a
    /// smoke test.
    /// </summary>
    public static class Program
    {
        private static int _failures;

        private static void Check(string name, bool ok, string detail = null)
        {
            if (ok) { Console.WriteLine($"  PASS  {name}"); return; }
            _failures++;
            Console.WriteLine($"  FAIL  {name}{(detail == null ? "" : " -- " + detail)}");
        }

        private static void Section(string title)
        {
            Console.WriteLine();
            Console.WriteLine(title);
            Console.WriteLine(new string('-', title.Length));
        }

        public static int Main()
        {
            Console.WriteLine("AppDomain replacement sample");
            Console.WriteLine($"  host application process: {Environment.ProcessId}");

            IsolatedExecution();
            IsolatedStatics();
            CallbacksAndData();
            CrashIsolation();
            AssemblyProbing();

            Console.WriteLine();
            Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
            return _failures;
        }

        // ------------------------------------------------------------------
        // The classic pattern: load a plugin into a domain, use it, unload.
        //
        //   before                                   after
        //   AppDomain.CreateDomain("plugin")         AppDomain.CurrentDomain.CreateChildDomain("plugin")
        //   AppDomain.Unload(domain)                 domain.Unload()
        // ------------------------------------------------------------------
        private static void IsolatedExecution()
        {
            Section("1. Running a plugin in an isolated domain");

            using var domain = AppDomain.CurrentDomain.CreateChildDomain("plugin-host");

            var plugin = domain.CreateInstanceAndUnwrap<Plugin>(new object[] { "reporting" });

            Console.WriteLine($"  domain '{domain.FriendlyName}' is process {domain.ProcessId}");

            Check("plugin runs in another process",
                plugin.ProcessId != Environment.ProcessId,
                $"plugin says {plugin.ProcessId}, we are {Environment.ProcessId}");

            Check("constructor argument reached the domain", plugin.Name == "reporting", plugin.Name);

            plugin.Execute("load");
            plugin.Execute("transform");
            var calls = plugin.Execute("save");

            Check("state accumulates inside the domain", calls == 3, calls.ToString());
            Check("collections come back", plugin.History().SequenceEqual(new[] { "load", "transform", "save" }));

            // A [Serializable] type travels by value, private fields included.
            var report = plugin.Summarise();
            Check("serializable result crossed the boundary",
                report.Calls == 3 && report.PluginName == "reporting" && report.Stamp == "generated-in-domain");
            Check("the report was produced in the domain", report.RanInProcess == domain.ProcessId);

            // Exceptions keep their type and message.
            try
            {
                plugin.Fail("plugin rejected the request");
                Check("exception propagates", false, "no exception thrown");
            }
            catch (InvalidOperationException ex)
            {
                Check("exception propagates with type and message", ex.Message == "plugin rejected the request");
            }
        }

        // ------------------------------------------------------------------
        // The original reason AppDomains existed.
        // ------------------------------------------------------------------
        private static void IsolatedStatics()
        {
            Section("2. Static state is isolated per domain");

            using var first = AppDomain.CurrentDomain.CreateChildDomain("tenant-a");
            using var second = AppDomain.CurrentDomain.CreateChildDomain("tenant-b");

            var a = first.CreateInstanceAndUnwrap<Plugin>(new object[] { "tenant-a" });
            var b = second.CreateInstanceAndUnwrap<Plugin>(new object[] { "tenant-b" });

            a.Execute("one");
            a.Execute("two");
            b.Execute("one");

            Check("tenant A counted its own calls", a.Summarise().Calls == 2, a.Summarise().Calls.ToString());
            Check("tenant B is unaffected", b.Summarise().Calls == 1, b.Summarise().Calls.ToString());
            Check("the two domains are different processes", a.ProcessId != b.ProcessId);
        }

        // ------------------------------------------------------------------
        // DoCallBack and SetData/GetData, unchanged from the classic API.
        // ------------------------------------------------------------------
        private static void CallbacksAndData()
        {
            Section("3. Callbacks and domain data");

            var setup = new AppDomainSetup2();
            setup.InitialData["tenant"] = "acme";

            using var domain = AppDomain.CurrentDomain.CreateChildDomain("configured", setup);

            Check("data seeded before the domain ran anything", (string)domain.GetData("tenant") == "acme");

            domain.SetData("region", "eu-west");
            Check("SetData / GetData round-trip", (string)domain.GetData("region") == "eu-west");

            // Runs INSIDE the domain. Must be a static method: a lambda capturing local state compiles
            // to a closure object, which has no identity the child can reach.
            domain.DoCallBack(Settings.ApplyDefaults);

            var plugin = domain.CreateInstanceAndUnwrap<Plugin>();
            Check("callback ran inside the domain", plugin.ReadSetting("mode") == "configured-by-callback");
            Check("callback ran in the domain's process",
                plugin.ReadSetting("pid") == domain.ProcessId.ToString(),
                plugin.ReadSetting("pid"));
            Check("callback did NOT run in this process", Settings.Read("mode") == "(unset)");

            try
            {
                var captured = 1;
                domain.DoCallBack(() => captured++);
                Check("closure is rejected", false, "no exception thrown");
            }
            catch (Exception ex)
            {
                Check("closure is rejected with an explanation", ex.Message.Contains("MarshalByRefObject"));
            }
        }

        // ------------------------------------------------------------------
        // What a .NET Framework AppDomain could never do.
        // ------------------------------------------------------------------
        private static void CrashIsolation()
        {
            Section("4. A crashing domain cannot take this application down");

            var domain = AppDomain.CurrentDomain.CreateChildDomain("doomed");
            var plugin = domain.CreateInstanceAndUnwrap<Plugin>();

            Console.WriteLine($"  about to hard-crash process {domain.ProcessId} (FailFast)");

            try { plugin.Crash(); }
            catch (Exception) { /* the connection dies with the process; that is the point */ }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (domain.IsAlive && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(50);

            Check("the domain is reported dead", !domain.IsAlive);

            try
            {
                domain.CreateInstanceAndUnwrap<Plugin>();
                Check("further calls fail cleanly", false, "no exception thrown");
            }
            catch (AppDomainUnloadedException)
            {
                Check("further calls throw AppDomainUnloadedException", true);
            }

            Console.WriteLine("  ...and this application is still running");

            using var healthy = AppDomain.CurrentDomain.CreateChildDomain("recovered");
            var recovered = healthy.CreateInstanceAndUnwrap<Plugin>();
            Check("a new domain still works after the crash", recovered.Execute("ping") == 1);
        }

        // ------------------------------------------------------------------
        private static void AssemblyProbing()
        {
            Section("5. Domain inspection");

            using var domain = AppDomain.CurrentDomain.CreateChildDomain("inspected");
            domain.OutputReceived += (_, e) => Console.WriteLine($"  [domain] {e.Line}");

            domain.CreateInstanceAndUnwrap<Plugin>();

            var loaded = domain.GetLoadedAssemblies().Select(a => a.Name).ToArray();

            Check("the domain reports its own assemblies", loaded.Contains("Net4x.AppDomain.Host"));
            Check("the sample assembly was loaded into the domain", loaded.Contains("Sample.AppDomain"));
            Check("base directory is reported", !string.IsNullOrEmpty(domain.BaseDirectory));

            var identity = domain.LoadAssembly(typeof(Plugin).Assembly.GetName().Name);
            Check("LoadAssembly returns the identity it loaded", identity.Name == "Sample.AppDomain", identity.Name);

            var before = AppDomain.CurrentDomain.GetChildDomains().Length;
            Check("live domains are tracked", before >= 1, before.ToString());
        }
    }
}
