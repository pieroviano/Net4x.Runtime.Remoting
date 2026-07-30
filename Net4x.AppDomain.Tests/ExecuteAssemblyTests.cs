using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using Xunit;

namespace Net4x.AppDomains.Tests
{
    /// <summary>
    /// <c>ExecuteAssembly</c> runs another assembly's entry point inside the domain and hands back its
    /// exit code. The fixture it runs is <c>Net4x.AppDomain.Tests.Runnable</c>, staged into this
    /// project's output directory by the build.
    /// </summary>
    public class ExecuteAssemblyTests
    {
        private const string FixtureFileName = "Net4x.AppDomain.Tests.Runnable.dll";
        private const string FixtureMarker = "runnable-fixture:";

        private static string FixturePath => Path.Combine(AppContext.BaseDirectory, FixtureFileName);

        private static AppDomainSetup2 Setup() => new()
        {
            ApplicationBase = AppContext.BaseDirectory,
            StartupTimeout = TimeSpan.FromSeconds(60),
        };

        private static ChildAppDomain Create(string name)
            => AppDomain.CurrentDomain.CreateChildDomain(name, Setup());

        [Fact]
        public void The_fixture_assembly_is_staged_next_to_the_tests()
        {
            // A missing fixture would otherwise surface as a confusing FileNotFoundException from
            // inside a child process.
            Assert.True(File.Exists(FixturePath),
                $"'{FixtureFileName}' should have been copied to '{AppContext.BaseDirectory}' by the build.");
        }

        [Fact]
        public void ExecuteAssembly_runs_the_entry_point_and_returns_its_exit_code()
        {
            using var domain = Create("execute-domain");

            Assert.Equal(0, domain.ExecuteAssembly(FixturePath));
        }

        [Fact]
        public void ExecuteAssembly_passes_arguments_through_to_Main()
        {
            using var domain = Create("execute-args-domain");

            // The fixture returns the exit code named by its first argument, so a non-trivial code
            // proves both the argument array and the return value survived the round trip.
            Assert.Equal(42, domain.ExecuteAssembly(FixturePath, new[] { "42" }));
        }

        /// <summary>
        /// The point of the API: the entry point runs in the domain, not in the caller. The fixture
        /// prints its own process id, so the forwarded output settles it.
        /// </summary>
        [Fact]
        public void ExecuteAssembly_runs_the_entry_point_inside_the_child_process()
        {
            using var domain = Create("execute-where-domain");

            var output = new ConcurrentQueue<string>();
            var printed = new ManualResetEventSlim(false);
            domain.OutputReceived += (_, e) =>
            {
                if (!e.Line.StartsWith(FixtureMarker, StringComparison.Ordinal)) return;
                output.Enqueue(e.Line);
                printed.Set();
            };

            domain.ExecuteAssembly(FixturePath, new[] { "0", "second" });

            Assert.True(printed.Wait(TimeSpan.FromSeconds(30)), "the fixture should have printed its marker line");

            var line = output.First();
            Assert.Contains("pid=" + domain.ProcessId, line);
            Assert.DoesNotContain("pid=" + Environment.ProcessId, line);
            Assert.Contains("args=[0,second]", line);
        }

        /// <summary>A bare file name resolves against the domain's probing path, as ApplicationBase implies.</summary>
        [Fact]
        public void ExecuteAssembly_resolves_a_bare_file_name_from_the_application_base()
        {
            using var domain = Create("execute-probe-domain");

            Assert.Equal(7, domain.ExecuteAssembly(FixtureFileName, new[] { "7" }));
        }

        [Fact]
        public void ExecuteAssembly_reports_an_assembly_with_no_entry_point()
        {
            using var domain = Create("execute-library-domain");

            var library = Path.Combine(AppContext.BaseDirectory, "Net4x.AppDomain.dll");
            var ex = Assert.Throws<MissingMethodException>(() => domain.ExecuteAssembly(library));

            Assert.Contains("entry point", ex.Message);
            Assert.Contains("execute-library-domain", ex.Message);
        }

        [Fact]
        public void ExecuteAssembly_reports_a_missing_file_with_the_paths_it_probed()
        {
            using var domain = Create("execute-missing-domain");

            var ex = Assert.Throws<FileNotFoundException>(
                () => domain.ExecuteAssembly("definitely-not-an-assembly.dll"));

            Assert.Contains("definitely-not-an-assembly.dll", ex.Message);
            Assert.Contains("Probed", ex.Message);
        }

        [Fact]
        public void ExecuteAssembly_is_refused_once_the_domain_is_unloaded()
        {
            var domain = Create("execute-unloaded-domain");
            domain.Unload();

            Assert.Throws<AppDomainUnloadedException>(() => domain.ExecuteAssembly(FixturePath));
        }
    }
}
