using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;

namespace Net4x.AppDomains.Internal
{
    /// <summary>Tracks the child domains this process owns, and kills them if it exits.</summary>
    internal static class DomainRegistry
    {
        private static readonly List<ChildAppDomain> Domains = new();
        private static readonly object Sync = new();
        private static bool _shutdownHooked;

        public static void Add(ChildAppDomain domain)
        {
            lock (Sync)
            {
                Domains.Add(domain);
                HookProcessExit();
            }
        }

        public static void Remove(ChildAppDomain domain)
        {
            lock (Sync) Domains.Remove(domain);
        }

        public static ChildAppDomain[] All
        {
            get { lock (Sync) return Domains.ToArray(); }
        }

        /// <summary>
        /// The child also watches the parent, but an orderly exit should not depend on the watchdog's
        /// polling interval.
        /// </summary>
        private static void HookProcessExit()
        {
            if (_shutdownHooked) return;
            _shutdownHooked = true;

            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                foreach (var domain in All)
                {
                    try { domain.Unload(); }
                    catch (Exception) { /* shutting down; nothing useful to do with a failure here */ }
                }
            };
        }

        /// <summary>
        /// Makes sure this process can originate tcp calls. Child domains are reached over tcp, and the
        /// application may not have registered a channel of its own.
        /// </summary>
        public static void EnsureClientChannel()
        {
            lock (Sync)
            {
                var canSendTcp = ChannelServices.RegisteredChannels
                    .OfType<IChannelSender>()
                    .Any(sender => sender.Parse("tcp://127.0.0.1:1/probe", out _) != null);

                if (canSendTcp) return;

                ChannelServices.RegisterChannel(
                    new TcpClientChannel("net4x-appdomain-client", null), ensureSecurity: false);
            }
        }
    }
}
