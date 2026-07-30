using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Xunit;

namespace Net4x.AppDomains.Tests
{
    /// <summary>
    /// The three events a child domain raises in its parent. Each one crosses the process boundary by a
    /// different route: output rides the child's redirected stdio, while unhandled exceptions and
    /// assembly loads are remoting calls back into the parent over the connection the parent opened —
    /// the parent registers no receiver channel, so those prove callback routing works as well.
    /// </summary>
    public class ForwardedEventTests
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        private static AppDomainSetup2 Setup() => new()
        {
            ApplicationBase = AppContext.BaseDirectory,
            StartupTimeout = TimeSpan.FromSeconds(60),
        };

        // ---------------------------------------------------------------- output

        [Fact]
        public void OutputReceived_forwards_stdout_and_stderr_with_the_stream_they_came_from()
        {
            using var domain = AppDomain.CurrentDomain.CreateChildDomain("output-domain", Setup());
            var lines = new ConcurrentQueue<DomainOutputEventArgs>();
            var arrived = new CountdownEvent(2);

            domain.OutputReceived += (_, e) =>
            {
                if (!e.Line.Contains("marker-")) return;   // ignore anything the runtime writes
                lines.Enqueue(e);
                arrived.Signal();
            };

            var worker = domain.CreateInstanceAndUnwrap<Worker>();
            worker.Say("marker-out");
            worker.Complain("marker-err");

            Assert.True(arrived.Wait(Patience), "both forwarded lines should have arrived");

            var captured = lines.ToArray();
            var stdout = Assert.Single(captured, l => l.Line == "marker-out");
            var stderr = Assert.Single(captured, l => l.Line == "marker-err");

            Assert.False(stdout.IsError);
            Assert.True(stderr.IsError);
        }

        [Fact]
        public void OutputReceived_is_silent_when_redirection_is_turned_off()
        {
            var setup = Setup();
            setup.RedirectChildOutput = false;

            using var domain = AppDomain.CurrentDomain.CreateChildDomain("quiet-domain", setup);
            var seen = 0;
            domain.OutputReceived += (_, _) => Interlocked.Increment(ref seen);

            var worker = domain.CreateInstanceAndUnwrap<Worker>();
            worker.Say("marker-suppressed");

            // Nothing to wait for, so give the line every chance to arrive before concluding it did not.
            Thread.Sleep(TimeSpan.FromSeconds(2));
            Assert.Equal(0, Volatile.Read(ref seen));
        }

        // ---------------------------------------------------------------- unhandled exceptions

        /// <summary>
        /// The child dies afterwards — an unhandled exception terminates a .NET Core process — so the
        /// event has to reach the parent from inside the dying process.
        /// </summary>
        [Fact]
        public void UnhandledException_in_the_child_is_reported_to_the_parent()
        {
            var domain = AppDomain.CurrentDomain.CreateChildDomain("unhandled-domain", Setup());
            try
            {
                DomainUnhandledExceptionEventArgs captured = null;
                var raised = new ManualResetEventSlim(false);
                domain.UnhandledException += (_, e) => { captured = e; raised.Set(); };

                var worker = domain.CreateInstanceAndUnwrap<Worker>();
                worker.CrashOnBackgroundThread("unhandled on purpose");

                Assert.True(raised.Wait(Patience), "the child should have reported its unhandled exception");

                Assert.Contains("unhandled on purpose", captured.ExceptionText);
                Assert.Contains(nameof(InvalidOperationException), captured.ExceptionText);
                Assert.True(captured.IsTerminating);

                // And the parent is unharmed: the domain is gone, this process is not.
                Assert.True(SpinWait.SpinUntil(() => !domain.IsAlive, Patience));
            }
            finally
            {
                domain.Unload();
            }
        }

        // ---------------------------------------------------------------- assembly loads

        /// <summary>
        /// Subscribing before the first activation is what makes this deterministic: the child has not
        /// loaded the test assembly until something in it is constructed.
        /// </summary>
        [Fact]
        public void AssemblyLoad_reports_assemblies_the_child_loads()
        {
            using var domain = AppDomain.CurrentDomain.CreateChildDomain("assembly-load-domain", Setup());

            var loaded = new ConcurrentQueue<System.Reflection.AssemblyName>();
            var testAssemblySeen = new ManualResetEventSlim(false);
            var testAssembly = typeof(Worker).Assembly.GetName().Name;

            domain.AssemblyLoad += (_, e) =>
            {
                loaded.Enqueue(e.LoadedAssembly);
                if (string.Equals(e.LoadedAssembly.Name, testAssembly, StringComparison.Ordinal))
                    testAssemblySeen.Set();
            };

            domain.CreateInstanceAndUnwrap<Worker>();

            Assert.True(testAssemblySeen.Wait(Patience),
                $"the child should have reported loading '{testAssembly}'; saw: " +
                string.Join(", ", loaded.Select(a => a.Name)));

            // The event carries a usable identity, not just a string.
            var reported = loaded.First(a => a.Name == testAssembly);
            Assert.NotNull(reported.Version);
        }

        [Fact]
        public void AssemblyLoad_fires_for_an_assembly_requested_through_LoadAssembly()
        {
            using var domain = AppDomain.CurrentDomain.CreateChildDomain("load-assembly-domain", Setup());
            domain.CreateInstanceAndUnwrap<Worker>();   // gets the test assembly loaded and out of the way

            var seen = new ConcurrentQueue<string>();
            var arrived = new ManualResetEventSlim(false);
            domain.AssemblyLoad += (_, e) =>
            {
                seen.Enqueue(e.LoadedAssembly.Name);
                if (e.LoadedAssembly.Name == "System.Xml.Linq") arrived.Set();
            };

            // Not loaded by the host at startup: the config parser is the only thing that needs it, and
            // no domain test supplies a config file.
            var name = domain.LoadAssembly("System.Xml.Linq");

            Assert.Equal("System.Xml.Linq", name.Name);
            Assert.True(arrived.Wait(Patience),
                "loading an assembly into the domain should raise AssemblyLoad; saw: " + string.Join(", ", seen));
        }
    }
}
