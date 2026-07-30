using System;
using System.Collections.Concurrent;
using System.IO;
using Net4x.Runtime.Remoting.Internal.Dispatch;

namespace Net4x.Runtime.Remoting.Internal.Transport
{
    /// <summary>
    /// Pools outbound connections across every transport. One connection per endpoint carries every
    /// call to that endpoint, multiplexed by correlation id.
    /// </summary>
    /// <remarks>
    /// Shared rather than one pool per transport because the interesting parts — the double-checked
    /// lookup, the per-endpoint dial lock, evicting on close — have nothing to do with sockets or
    /// pipes. A transport supplies a key, a way to open a stream, and a description for diagnostics.
    /// </remarks>
    internal static class ConnectionPool
    {
        private static readonly ConcurrentDictionary<string, FramedConnection> Pool =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// One lock per endpoint, so that dialing one peer does not hold up calls to any other.
        /// </summary>
        /// <remarks>
        /// Dialing blocks, and an unresponsive address takes the full OS timeout — around twenty
        /// seconds on Windows. Under a single process-wide lock that stalled the first call to every
        /// other endpoint too. These are never removed, but there is one per endpoint ever contacted,
        /// which is bounded by the deployment rather than by traffic.
        /// </remarks>
        private static readonly ConcurrentDictionary<string, object> DialLocks =
            new(StringComparer.OrdinalIgnoreCase);

        /// <param name="key">Identifies the endpoint. Two transports must not produce the same one.</param>
        /// <param name="dial">Opens the stream. Called under the endpoint's lock, at most once per race.</param>
        public static FramedConnection Get(string key, Func<Stream> dial, string description)
        {
            if (Pool.TryGetValue(key, out var existing) && existing.IsOpen) return existing;

            lock (DialLocks.GetOrAdd(key, static _ => new object()))
            {
                if (Pool.TryGetValue(key, out existing!) && existing.IsOpen) return existing;

                Pool.TryRemove(key, out _);

                // The outbound connection also serves incoming calls: that is how a server calls back
                // into a client-supplied MarshalByRefObject without the client listening at all.
                var connection = new FramedConnection(dial(), ServerDispatcher.HandleRequest, description);

                connection.Closed += _ => Pool.TryRemove(key, out FramedConnection? _);
                Pool[key] = connection;
                return connection;
            }
        }

        /// <summary>
        /// Closes every pooled outbound connection. Called when the last channel is unregistered: the
        /// pool is keyed by endpoint, so nothing ties a connection to the channel that created it.
        /// </summary>
        public static void CloseAll()
        {
            foreach (var kv in Pool) kv.Value.Dispose();
            Pool.Clear();
        }
    }
}
