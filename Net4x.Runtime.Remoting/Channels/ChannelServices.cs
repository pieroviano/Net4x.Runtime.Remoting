using System.Collections.Generic;
using System.Linq;
using System.Runtime.Remoting.Messaging;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting.Channels
{
    /// <summary>The registry of channels this process can send on and receive from.</summary>
    public sealed class ChannelServices
    {
        private ChannelServices() { }

        private static readonly List<IChannel> Channels = new();
        private static readonly object Sync = new();

        public static IChannel[] RegisteredChannels
        {
            get { lock (Sync) return Channels.ToArray(); }
        }

        [Obsolete("Use RegisterChannel(IChannel, bool) so the security choice is explicit.")]
        public static void RegisterChannel(IChannel chnl) => RegisterChannel(chnl, ensureSecurity: false);

        public static void RegisterChannel(IChannel chnl, bool ensureSecurity)
        {
            if (chnl == null) throw new ArgumentNullException(nameof(chnl));

            lock (Sync)
            {
                if (Channels.Any(c => string.Equals(c.ChannelName, chnl.ChannelName, StringComparison.Ordinal)
                                      && !string.IsNullOrEmpty(chnl.ChannelName)))
                    throw new RemotingException($"A channel named '{chnl.ChannelName}' is already registered.");

                Channels.Add(chnl);
                // Higher priority first, matching .NET Framework's selection order.
                Channels.Sort((a, b) => b.ChannelPriority.CompareTo(a.ChannelPriority));
            }

            if (chnl is IChannelReceiver receiver)
                receiver.StartListening(null);
        }

        public static void UnregisterChannel(IChannel chnl)
        {
            if (chnl == null) throw new ArgumentNullException(nameof(chnl));

            bool removed, wasLast;
            lock (Sync)
            {
                removed = Channels.Remove(chnl);
                wasLast = Channels.Count == 0;
            }
            if (!removed) throw new RemotingException("The channel is not registered.");

            if (chnl is IChannelReceiver receiver) receiver.StopListening(null);
            (chnl as IDisposable)?.Dispose();

            // Outbound connections are pooled per endpoint and shared between channels, so they cannot
            // be attributed to the one being removed. Once nothing is registered, though, nothing can
            // still be using them — and leaving them open means unregistering never disconnects.
            if (wasLast) Tcp.TcpConnectionPool.CloseAll();
        }

        public static IChannel? GetChannel(string name)
        {
            lock (Sync)
                return Channels.FirstOrDefault(c => string.Equals(c.ChannelName, name, StringComparison.Ordinal));
        }

        /// <summary>Builds the client-side sink chain for a url, using the first channel that accepts it.</summary>
        public static IMessageSink? CreateMessageSink(string? url, object? remoteChannelData, out string? objectURI)
        {
            objectURI = null;
            if (url == null) return null;

            foreach (var channel in RegisteredChannels)
            {
                if (channel is not IChannelSender sender) continue;
                var sink = sender.CreateMessageSink(url, remoteChannelData, out objectURI);
                if (sink != null) return sink;
            }
            return null;
        }

        /// <summary>Every url an object published under <paramref name="objectUri"/> can be reached at.</summary>
        public static string[] GetUrlsForObjectUri(string objectUri)
        {
            var urls = new List<string>();
            foreach (var channel in RegisteredChannels)
                if (channel is IChannelReceiver receiver)
                    urls.AddRange(receiver.GetUrlsForUri(objectUri));
            return urls.ToArray();
        }

        public static string[] GetUrlsForObject(MarshalByRefObject obj)
        {
            var uri = RemotingServices.GetObjectUri(obj);
            return uri == null ? Array.Empty<string>() : GetUrlsForObjectUri(uri);
        }

        /// <summary>Dispatches a message to a local object. The server side of the pipeline.</summary>
        public static IMessage SyncDispatchMessage(IMessage msg)
            => Net4x.Runtime.Remoting.Internal.Dispatch.ServerDispatcher.Dispatch(msg);

        public static IMessageCtrl? AsyncDispatchMessage(IMessage msg, IMessageSink? replySink)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                var reply = SyncDispatchMessage(msg);
                replySink?.SyncProcessMessage(reply);
            });
            return null;
        }

        internal static void ResetForTests()
        {
            IChannel[] snapshot;
            lock (Sync) { snapshot = Channels.ToArray(); Channels.Clear(); }
            foreach (var c in snapshot)
            {
                if (c is IChannelReceiver r) { try { r.StopListening(null); } catch { } }
                (c as IDisposable)?.Dispose();
            }

            // Outbound connections are pooled statically, so they outlive the channel that created
            // them. Without this they survive teardown and the next test inherits live sockets.
            Tcp.TcpConnectionPool.CloseAll();
        }
    }
}
