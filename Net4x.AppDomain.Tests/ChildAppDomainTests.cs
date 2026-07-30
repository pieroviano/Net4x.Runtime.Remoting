using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Remoting;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

// Domains are process-backed and the remoting layer keeps process-wide state, so these must not
// interleave.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Net4x.AppDomains.Tests
{
    public class ChildAppDomainTests
    {
        private static AppDomainSetup2 Setup() => new()
        {
            ApplicationBase = AppContext.BaseDirectory,
            StartupTimeout = TimeSpan.FromSeconds(60),
        };

        private static ChildAppDomain Create(string name = "test-domain")
            => AppDomain.CurrentDomain.CreateChildDomain(name, Setup());

        // ---------------------------------------------------------------- isolation

        [Fact]
        public void Domain_runs_in_a_separate_process()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            var childPid = worker.ProcessId;

            Assert.NotEqual(Environment.ProcessId, childPid);
            Assert.Equal(domain.ProcessId, childPid);
            Assert.True(Process.GetProcessById(childPid) != null);
        }

        [Fact]
        public void Two_domains_are_two_processes()
        {
            using var first = Create("first");
            using var second = Create("second");

            var a = first.CreateInstanceAndUnwrap<Worker>();
            var b = second.CreateInstanceAndUnwrap<Worker>();

            Assert.NotEqual(a.ProcessId, b.ProcessId);
        }

        /// <summary>The reason application domains existed: independent static state.</summary>
        [Fact]
        public void Static_state_is_isolated_per_domain()
        {
            using var first = Create("first");
            using var second = Create("second");

            var a = first.CreateInstanceAndUnwrap<Worker>();
            var b = second.CreateInstanceAndUnwrap<Worker>();

            a.Increment();
            a.Increment();
            a.Increment();
            b.Increment();

            Assert.Equal(3, a.CounterValue);
            Assert.Equal(1, b.CounterValue);

            // And neither touched the parent's copy of the same static.
            Assert.Equal(0, StaticCounterInThisProcess());
        }

        private static int StaticCounterInThisProcess()
        {
            var field = typeof(Worker).GetField("_counter",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            return (int)field.GetValue(null);
        }

        // ---------------------------------------------------------------- calls

        [Fact]
        public void Calls_and_state_work_across_the_boundary()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            Assert.Equal(7, worker.Add(3, 4));

            worker.Remember("one");
            worker.Remember("two");
            Assert.Equal(new[] { "one", "two" }, worker.Entries());
        }

        [Fact]
        public void Constructor_arguments_are_passed_to_the_child()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>(new object[] { "labelled" });

            Assert.Equal("labelled", worker.Label);
        }

        [Fact]
        public void Serializable_payloads_round_trip_with_private_state()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            var sent = new Payload { Id = 5, Name = "payload" };
            sent.Numbers.AddRange(new[] { 1, 2, 3 });
            sent.SetSecret("classified");

            var back = worker.RoundTrip(sent);

            Assert.NotSame(sent, back);
            Assert.Equal(5, back.Id);
            Assert.Equal("payload", back.Name);
            Assert.Equal(new[] { 1, 2, 3 }, back.Numbers);
            Assert.Equal("classified", back.Secret);
        }

        [Fact]
        public void Exceptions_from_the_child_keep_their_type_and_message()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            var ex = Assert.Throws<InvalidOperationException>(() => worker.Boom("child failure"));
            Assert.Equal("child failure", ex.Message);
        }

        [Fact]
        public void Untyped_CreateInstanceAndUnwrap_matches_the_classic_signature()
        {
            using var domain = Create();

            var instance = domain.CreateInstanceAndUnwrap(
                typeof(Worker).Assembly.GetName().Name, typeof(Worker).FullName);

            var worker = Assert.IsAssignableFrom<Worker>(instance);
            Assert.Equal(4, worker.Add(2, 2));
        }

        // ---------------------------------------------------------------- crash isolation

        /// <summary>
        /// The property real application domains never delivered: a child that hard-crashes cannot take
        /// the parent with it.
        /// </summary>
        [Fact]
        public void A_crashing_domain_does_not_harm_the_parent()
        {
            var domain = Create("doomed");
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            // A call on a worker proxy is an ordinary remoting call, so a connection that dies under it
            // surfaces as RemotingConnectionException — not as the raw socket error, and not wrapped in
            // an AggregateException that no documented catch block would match.
            Assert.Throws<RemotingConnectionException>(() => worker.Suicide());

            // Wait for the process death to be observed, then confirm the domain reports it properly.
            SpinWait.SpinUntil(() => !domain.IsAlive, TimeSpan.FromSeconds(10));
            Assert.False(domain.IsAlive);
            Assert.Throws<AppDomainUnloadedException>(() => domain.CreateInstanceAndUnwrap<Worker>());

            // The parent is still perfectly usable.
            using var healthy = Create("healthy");
            Assert.Equal(9, healthy.CreateInstanceAndUnwrap<Worker>().Add(4, 5));
        }

        /// <summary>
        /// A domain call — as opposed to a call on a worker the domain handed back — is translated:
        /// the classic API's callers already handle <see cref="AppDomainUnloadedException"/>, and a
        /// child that dies mid-call must not reach them as a socket error.
        /// </summary>
        [Fact]
        public void A_domain_call_that_dies_mid_flight_reports_the_domain_as_unloaded()
        {
            var domain = Create("doomed-mid-call");

            var ex = Assert.Throws<AppDomainUnloadedException>(
                () => domain.DoCallBack(CallbackWitness.Suicide));

            Assert.Contains("doomed-mid-call", ex.Message);
            Assert.False(domain.IsAlive);
        }

        /// <summary>
        /// A domain holds every worker it hands back, which is right by default and a leak without a
        /// way out. After release the domain no longer publishes it.
        /// </summary>
        [Fact]
        public void Release_lets_the_domain_let_go_of_a_worker()
        {
            using var domain = Create("releasing");
            var worker = domain.CreateInstanceAndUnwrap<Worker>();
            Assert.Equal(3, worker.Add(1, 2));

            Assert.True(domain.Release(worker));
            Assert.False(domain.Release(worker), "releasing twice should report that it was already gone");

            // The reference is dead now: the domain has unpublished the object behind it.
            var ex = Assert.Throws<RemotingException>(() => worker.Add(1, 2));
            Assert.Contains("No object is published", ex.Message);

            // The domain itself is unaffected and still hands out new workers.
            Assert.Equal(9, domain.CreateInstanceAndUnwrap<Worker>().Add(4, 5));
        }

        [Fact]
        public void Release_rejects_something_the_domain_never_created()
        {
            using var domain = Create("releasing-stranger");

            Assert.Throws<ArgumentException>(() => domain.Release(new Worker()));
        }

        // ---------------------------------------------------------------- lifetime

        [Fact]
        public void Unload_ends_the_process_and_invalidates_the_domain()
        {
            var domain = Create("short-lived");
            var pid = domain.ProcessId;
            var worker = domain.CreateInstanceAndUnwrap<Worker>();
            Assert.Equal(1, worker.Add(0, 1));

            domain.Unload();

            Assert.False(domain.IsAlive);
            Assert.True(SpinWait.SpinUntil(() => HasExited(pid), TimeSpan.FromSeconds(15)),
                "the child process should have exited");
            Assert.Throws<AppDomainUnloadedException>(() => domain.CreateInstanceAndUnwrap<Worker>());
        }

        [Fact]
        public void Unload_is_idempotent_and_Dispose_is_equivalent()
        {
            var domain = Create();
            domain.Unload();
            domain.Unload();
            domain.Dispose();
        }

        [Fact]
        public void DomainUnloaded_fires_once()
        {
            var domain = Create();
            var count = 0;
            domain.DomainUnloaded += (_, _) => Interlocked.Increment(ref count);

            domain.Unload();
            domain.Unload();

            Assert.Equal(1, count);
        }

        [Fact]
        public void Registry_tracks_live_domains()
        {
            var before = AppDomain.CurrentDomain.GetChildDomains().Length;
            using (var domain = Create("tracked"))
            {
                Assert.Contains(domain, AppDomain.CurrentDomain.GetChildDomains());
                Assert.Equal(before + 1, AppDomain.CurrentDomain.GetChildDomains().Length);
            }
            Assert.Equal(before, AppDomain.CurrentDomain.GetChildDomains().Length);
        }

        private static bool HasExited(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return process.HasExited;
            }
            catch (ArgumentException)
            {
                return true;   // already reaped
            }
        }

        // ---------------------------------------------------------------- callbacks and data

        [Fact]
        public void DoCallBack_runs_a_static_method_in_the_child()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            Assert.Null(worker.ReadDomainData("callback"));

            domain.DoCallBack(CallbackWitness.MarkVisited);

            var witness = worker.ReadDomainData("callback");
            Assert.NotNull(witness);
            Assert.Equal("visited-in-" + domain.ProcessId, witness);

            // And it did NOT run here.
            Assert.Null(AppDomainSlot.Read("callback"));
        }

        [Fact]
        public void DoCallBack_propagates_a_failure_from_the_child()
        {
            using var domain = Create();
            var ex = Assert.Throws<InvalidOperationException>(() => domain.DoCallBack(CallbackWitness.Throw));
            Assert.Equal("callback failed on purpose", ex.Message);
        }

        [Fact]
        public void DoCallBack_rejects_a_closure_with_an_explanation()
        {
            using var domain = Create();
            var captured = 42;

            var ex = Assert.ThrowsAny<Exception>(() => domain.DoCallBack(() => { captured++; }));

            Assert.Contains("MarshalByRefObject", ex.Message);
            Assert.Equal(42, captured);      // it certainly did not run anywhere
        }

        [Fact]
        public void SetData_and_GetData_round_trip()
        {
            using var domain = Create();

            domain.SetData("answer", 42);
            domain.SetData("name", "child");

            Assert.Equal(42, domain.GetData("answer"));
            Assert.Equal("child", domain.GetData("name"));
            Assert.Null(domain.GetData("absent"));
        }

        [Fact]
        public void InitialData_is_available_before_anything_runs()
        {
            var setup = Setup();
            setup.InitialData["seeded"] = "from-parent";

            using var domain = AppDomain.CurrentDomain.CreateChildDomain("seeded-domain", setup);

            Assert.Equal("from-parent", domain.GetData("seeded"));
        }

        // ---------------------------------------------------------------- assemblies

        [Fact]
        public void Child_loads_assemblies_from_its_application_base()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            var location = worker.WhereAmI();
            Assert.False(string.IsNullOrEmpty(location));
            Assert.Equal(
                Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(Path.GetDirectoryName(location)).TrimEnd(Path.DirectorySeparatorChar),
                ignoreCase: true);
        }

        [Fact]
        public void GetLoadedAssemblies_reports_the_child_not_the_parent()
        {
            using var domain = Create();
            domain.CreateInstanceAndUnwrap<Worker>();

            var names = domain.GetLoadedAssemblies().Select(a => a.Name).ToArray();

            Assert.Contains("Net4x.AppDomain.Host", names);          // only the child has this
            Assert.Contains("Net4x.AppDomain.Tests", names);
            Assert.DoesNotContain("xunit.runner.visualstudio", names);
        }

        [Fact]
        public void LoadAssembly_returns_the_identity_it_loaded()
        {
            using var domain = Create();
            var name = domain.LoadAssembly(typeof(Worker).Assembly.GetName().Name);
            Assert.Equal(typeof(Worker).Assembly.GetName().Name, name.Name);
        }

        // ---------------------------------------------------------------- diagnostics and scale

        [Fact]
        public void Startup_failure_reports_what_it_tried()
        {
            var setup = Setup();
            setup.HostExecutable = Path.Combine(AppContext.BaseDirectory, "definitely-not-here.dll");

            var ex = Assert.Throws<FileNotFoundException>(
                () => AppDomain.CurrentDomain.CreateChildDomain("broken", setup));

            Assert.Contains("definitely-not-here.dll", ex.Message);
        }

        [Fact]
        public void Many_domains_can_run_at_once()
        {
            const int count = 8;
            var domains = Enumerable.Range(0, count).Select(i => Create("bulk-" + i)).ToArray();
            try
            {
                var pids = domains.Select(d => d.CreateInstanceAndUnwrap<Worker>().ProcessId).ToArray();

                Assert.Equal(count, pids.Distinct().Count());
                Assert.DoesNotContain(Environment.ProcessId, pids);
            }
            finally
            {
                foreach (var d in domains) d.Unload();
            }
        }

        [Fact]
        public void Concurrent_calls_into_one_domain_are_multiplexed()
        {
            using var domain = Create();
            var worker = domain.CreateInstanceAndUnwrap<Worker>();

            var results = new int[100];
            Parallel.For(0, results.Length, i => results[i] = worker.Add(i, i));

            Assert.All(results.Select((r, i) => (r, i)), t => Assert.Equal(t.i * 2, t.r));
        }
    }
}
