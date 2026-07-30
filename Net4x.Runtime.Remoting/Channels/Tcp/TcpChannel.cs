using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Remoting.Messaging;
using System.Threading;
using System.Threading.Tasks;
using Net4x.Runtime.Remoting.Internal;
using Net4x.Runtime.Remoting.Internal.Dispatch;
using Net4x.Runtime.Remoting.Internal.Transport;

namespace System.Runtime.Remoting.Channels.Tcp
{
    /// <summary>Shared naming for the tcp channel family.</summary>
    internal static class TcpScheme
    {
        public const string Name = "tcp";

        public static bool Handles(string url)
            => url != null && url.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pools outbound connections. One connection per endpoint carries every call to that endpoint,
    /// multiplexed by correlation id.
    /// </summary>
    internal static class TcpConnectionPool
    {
        private static readonly ConcurrentDictionary<string, FramedConnection> Pool =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// One lock per endpoint, so that dialing one host does not hold up calls to any other.
        /// </summary>
        /// <remarks>
        /// The connect below blocks, and an unresponsive address takes the full OS timeout — around
        /// twenty seconds on Windows. Under a single process-wide lock that stalled the first call to
        /// every other endpoint too. These are never removed, but there is one per host:port ever
        /// contacted, which is bounded by the deployment rather than by traffic.
        /// </remarks>
        private static readonly ConcurrentDictionary<string, object> DialLocks =
            new(StringComparer.OrdinalIgnoreCase);

        public static FramedConnection Get(string host, int port)
        {
            var key = host + ":" + port;

            if (Pool.TryGetValue(key, out var existing) && existing.IsOpen) return existing;

            lock (DialLocks.GetOrAdd(key, static _ => new object()))
            {
                if (Pool.TryGetValue(key, out existing) && existing.IsOpen) return existing;

                Pool.TryRemove(key, out _);

                TcpClient client;
                try
                {
                    client = new TcpClient { NoDelay = true };
                    client.Connect(host, port);
                }
                catch (SocketException ex)
                {
                    throw new RemotingException(
                        $"Cannot reach the remoting endpoint at tcp://{host}:{port}. {ex.Message}", ex);
                }

                // The outbound connection also serves incoming calls: that is how a server calls back
                // into a client-supplied MarshalByRefObject without the client listening on a port.
                var connection = new FramedConnection(
                    client.GetStream(), ServerDispatcher.HandleRequest, $"tcp://{host}:{port}");

                connection.Closed += c => Pool.TryRemove(key, out _);
                Pool[key] = connection;
                return connection;
            }
        }

        /// <summary>
        /// Closes every pooled outbound connection. Called when the last channel is unregistered:
        /// the pool is static and keyed by endpoint, so nothing else ties a connection to the channel
        /// that happened to create it.
        /// </summary>
        public static void CloseAll()
        {
            foreach (var kv in Pool) kv.Value.Dispose();
            Pool.Clear();
        }
    }

    /// <summary>
    /// The terminal client sink: serializes the message, sends it, and deserializes the reply.
    /// </summary>
    internal sealed class TcpClientTransportSink : IMessageSink
    {
        private readonly string _host;
        private readonly int _port;

        public TcpClientTransportSink(string host, int port)
        {
            _host = host;
            _port = port;
        }

        public IMessageSink? NextSink => null;

        /// <summary>Per-call timeout. Zero or infinite means wait indefinitely.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        public IMessage? SyncProcessMessage(IMessage msg)
        {
            var formatter = ServerDispatcher.CreateFormatter();
            var payload = formatter.SerializeToArray(msg);

            var connection = TcpConnectionPool.Get(_host, _port);
            var response = connection.SendRequest(payload, Timeout);

            return formatter.DeserializeFromArray(response, 0, response.Length) as IMessage
                   ?? new ReturnMessage(new RemotingException("The reply did not contain a remoting message."),
                                        msg as IMethodCallMessage);
        }

        public IMessageCtrl? AsyncProcessMessage(IMessage msg, IMessageSink? replySink)
        {
            var formatter = ServerDispatcher.CreateFormatter();
            var payload = formatter.SerializeToArray(msg);

            if (replySink == null)
            {
                // A one-way call: fire the frame and do not wait for, or expect, a reply.
                TcpConnectionPool.Get(_host, _port).SendOneWay(payload);
                return null;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { replySink.SyncProcessMessage(SyncProcessMessage(msg)!); }
                catch (Exception ex) { replySink.SyncProcessMessage(new ReturnMessage(ex, msg as IMethodCallMessage)); }
            });
            return null;
        }
    }

    /// <summary>A tcp channel that can only originate calls.</summary>
    public class TcpClientChannel : IChannelSender
    {
        public TcpClientChannel() { }

        public TcpClientChannel(string? name, object? sinkProvider) => ChannelName = name ?? TcpScheme.Name;

        public string ChannelName { get; private set; } = TcpScheme.Name;
        public int ChannelPriority { get; private set; } = 1;

        /// <summary>Per-call timeout applied to sinks this channel creates.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        public string? Parse(string url, out string? objectURI)
        {
            objectURI = null;
            if (!TcpScheme.Handles(url)) return null;
            if (!RemotingUrl.TryParse(url, out _, out var host, out var port, out var obj)) return null;
            objectURI = obj;
            return $"tcp://{host}:{port}";
        }

        public IMessageSink? CreateMessageSink(string? url, object? remoteChannelData, out string? objectURI)
        {
            objectURI = null;
            if (url == null || !TcpScheme.Handles(url)) return null;
            if (!RemotingUrl.TryParse(url, out _, out var host, out var port, out var obj)) return null;

            objectURI = obj;
            return new TcpClientTransportSink(host, port) { Timeout = Timeout };
        }
    }

    /// <summary>A tcp channel that listens for incoming calls.</summary>
    public class TcpServerChannel : IChannelReceiver, IDisposable
    {
        private readonly List<FramedConnection> _connections = new();
        private readonly object _sync = new();
        private TcpListener? _listener;
        private CancellationTokenSource? _shutdown;
        private int _port;

        public TcpServerChannel(int port) : this(null, port) { }

        public TcpServerChannel(string? name, int port)
        {
            ChannelName = name ?? TcpScheme.Name;
            _port = port;
        }

        public string ChannelName { get; }
        public int ChannelPriority { get; } = 1;

        /// <summary>The address advertised in urls. Defaults to the machine name.</summary>
        public string MachineName { get; set; } = Dns.GetHostName();

        /// <summary>
        /// The local address to bind. Defaults to <see cref="IPAddress.Any"/>, matching .NET Framework.
        /// </summary>
        /// <remarks>
        /// Set to <see cref="IPAddress.Loopback"/> for endpoints that must not be reachable off the
        /// machine — a child application domain, for instance, whose objects are private to its parent.
        /// </remarks>
        public IPAddress BindAddress { get; set; } = IPAddress.Any;

        /// <summary>The port actually bound. Differs from the requested port when 0 was requested.</summary>
        public int Port => _port;

        public object? ChannelData => new ChannelDataStore(new[] { ChannelUri });

        private string ChannelUri => $"tcp://{MachineName}:{_port}";

        public string? Parse(string url, out string? objectURI)
        {
            objectURI = null;
            if (!TcpScheme.Handles(url)) return null;
            if (!RemotingUrl.TryParse(url, out _, out var host, out var port, out var obj)) return null;
            objectURI = obj;
            return $"tcp://{host}:{port}";
        }

        public string[] GetUrlsForUri(string objectURI)
            => new[] { RemotingUrl.Combine(ChannelUri, objectURI) };

        public void StartListening(object? data)
        {
            lock (_sync)
            {
                if (_listener != null) return;

                _listener = new TcpListener(BindAddress, _port);
                _listener.Start();

                // Requesting port 0 means "any free port"; discover which one we got so urls are right.
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _shutdown = new CancellationTokenSource();

                var listener = _listener;
                var token = _shutdown.Token;
                _ = Task.Run(() => AcceptLoopAsync(listener, token));
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }

                client.NoDelay = true;

                var connection = new FramedConnection(
                    client.GetStream(), ServerDispatcher.HandleRequest,
                    $"tcp://{client.Client.RemoteEndPoint}");

                lock (_sync) _connections.Add(connection);
                connection.Closed += c => { lock (_sync) _connections.Remove(c); };
            }
        }

        public void StopListening(object? data)
        {
            lock (_sync)
            {
                _shutdown?.Cancel();
                _listener?.Stop();
                _listener = null;
                foreach (var c in _connections.ToArray()) c.Dispose();
                _connections.Clear();
                _shutdown?.Dispose();
                _shutdown = null;
            }
        }

        public void Dispose() => StopListening(null);
    }

    /// <summary>
    /// A tcp channel that both sends and receives. Passing port 0 (or using the parameterless
    /// constructor) makes it send-only, matching .NET Framework usage.
    /// </summary>
    public class TcpChannel : IChannelSender, IChannelReceiver, IDisposable
    {
        private readonly TcpClientChannel _client;
        private readonly TcpServerChannel? _server;

        public TcpChannel() : this(0) { }

        public TcpChannel(int port)
        {
            _client = new TcpClientChannel();
            if (port > 0) _server = new TcpServerChannel(port);
        }

        public TcpChannel(IDictionary? properties, object? clientSinkProvider, object? serverSinkProvider)
        {
            _client = new TcpClientChannel();

            var port = 0;
            string? name = null;
            if (properties != null)
            {
                if (properties["port"] is { } p) int.TryParse(p.ToString(), out port);
                name = properties["name"]?.ToString();
            }

            ChannelName = name ?? TcpScheme.Name;
            if (port > 0) _server = new TcpServerChannel(name, port);
        }

        public string ChannelName { get; } = TcpScheme.Name;
        public int ChannelPriority => 1;

        /// <summary>The bound port, or 0 when this channel does not listen.</summary>
        public int Port => _server?.Port ?? 0;

        public object? ChannelData => _server?.ChannelData;

        public string? Parse(string url, out string? objectURI) => _client.Parse(url, out objectURI);

        public IMessageSink? CreateMessageSink(string? url, object? remoteChannelData, out string? objectURI)
            => _client.CreateMessageSink(url, remoteChannelData, out objectURI);

        public string[] GetUrlsForUri(string objectURI)
            => _server?.GetUrlsForUri(objectURI) ?? Array.Empty<string>();

        public void StartListening(object? data) => _server?.StartListening(data);

        public void StopListening(object? data) => _server?.StopListening(data);

        public void Dispose() => _server?.Dispose();
    }
}
