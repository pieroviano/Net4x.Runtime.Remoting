using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;
using System.Threading;

namespace Net4x.AppDomains.Host
{
    /// <summary>
    /// The program that <i>is</i> a child application domain.
    /// </summary>
    /// <remarks>
    /// stdout is reserved for the startup handshake and for whatever the hosted code writes; anything
    /// this host wants to say goes to stderr, so it can never be mistaken for the handshake line.
    /// </remarks>
    public static class Program
    {
        private static readonly ManualResetEventSlim Shutdown = new(false);
        private static DomainController? _controller;

        public static int Main(string[] args)
        {
            try
            {
                return Run(args);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("domain host failed to start: " + ex);
                return 1;
            }
        }

        private static int Run(string[] args)
        {
            var options = ParseArguments(args);
            var friendlyName = options.GetValueOrDefault("name") ?? "child";
            var applicationBase = options.GetValueOrDefault("base") ?? AppContext.BaseDirectory;
            var privateBinPath = options.GetValueOrDefault("private-bin");
            var configurationFile = options.GetValueOrDefault("config");
            var parentPid = int.TryParse(options.GetValueOrDefault("parent-pid"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : (int?)null;

            if (!string.IsNullOrEmpty(configurationFile))
                AppDomain.CurrentDomain.SetData("APP_CONFIG_FILE", configurationFile);

            var resolver = new HostAssemblyResolver(applicationBase, privateBinPath);
            resolver.Install();

            if (Enum.TryParse<TypeFilterLevel>(options.GetValueOrDefault("filter-level"), out var filterLevel))
                RemotingConfiguration.TypeFilterLevel = filterLevel;

            // Loopback only. A domain's objects are private to its parent and must never be reachable
            // from off the machine.
            var channel = new TcpServerChannel("net4x-appdomain", 0)
            {
                BindAddress = IPAddress.Loopback,
                MachineName = "127.0.0.1",
            };
            ChannelServices.RegisterChannel(channel, ensureSecurity: false);

            RemotingConfiguration.AllowAssembly(typeof(Program).Assembly);
            RemotingConfiguration.AllowAssembly(typeof(ChildAppDomain).Assembly);

            _controller = new DomainController(friendlyName, resolver, Shutdown);

            // An unguessable uri: the parent learns it over the child's stdout, which is a private
            // channel. A local process that cannot guess 128 bits cannot reach the controller.
            var controllerUri = "__domain/" + Guid.NewGuid().ToString("N") + ".rem";
            RemotingServices.Marshal(_controller, controllerUri, typeof(Internal.IDomainController));

            InstallUnhandledExceptionForwarding();
            InstallAssemblyLoadForwarding();

            if (parentPid.HasValue) WatchParent(parentPid.Value);

            // The handshake. The child picks the port so there is no bind race with the parent.
            Console.WriteLine($"READY {channel.Port} {controllerUri}");
            Console.Out.Flush();

            Shutdown.Wait();

            try { ChannelServices.UnregisterChannel(channel); }
            catch (Exception) { /* exiting anyway */ }

            return 0;
        }

        private static Dictionary<string, string> ParseArguments(string[] args)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
                result[args[i].Substring(2)] = args[i + 1];
                i++;
            }
            return result;
        }

        private static void InstallUnhandledExceptionForwarding()
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var text = e.ExceptionObject?.ToString() ?? "unknown exception";

                // Text, not the exception object: an arbitrary exception type may not be loadable in
                // the parent, and losing the report would be worse than losing the type.
                try { _controller?.EventSink?.OnUnhandledException(text, e.IsTerminating); }
                catch (Exception) { /* the parent may already be gone */ }

                Console.Error.WriteLine("unhandled exception in domain: " + text);
            };
        }

        private static void InstallAssemblyLoadForwarding()
        {
            AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
            {
                try { _controller?.EventSink?.OnAssemblyLoad(e.LoadedAssembly.FullName!); }
                catch (Exception) { /* not worth failing a load over */ }
            };
        }

        /// <summary>
        /// Exits when the parent does. Without this a crashed parent leaves orphan domains holding
        /// ports. Polling a process id rather than using a Windows job object keeps this portable.
        /// </summary>
        private static void WatchParent(int parentPid)
        {
            Process parent;
            try
            {
                parent = Process.GetProcessById(parentPid);
            }
            catch (ArgumentException)
            {
                Shutdown.Set();     // parent already gone
                return;
            }

            var watchdog = new Thread(() =>
            {
                try
                {
                    parent.WaitForExit();
                }
                catch (Exception)
                {
                    // Fall through: treat an unwatchable parent as a dead one rather than lingering.
                }
                Console.Error.WriteLine("parent process exited; shutting the domain down");
                Shutdown.Set();
            })
            {
                IsBackground = true,
                Name = "net4x-appdomain-parent-watchdog",
            };
            watchdog.Start();
        }
    }
}
