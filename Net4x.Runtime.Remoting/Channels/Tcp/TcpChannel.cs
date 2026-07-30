using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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

    /// <summary>Opens outbound tcp connections, pooled per endpoint by <see cref="ConnectionPool"/>.</summary>
    internal static class TcpConnectionPool
    {
        public static FramedConnection Get(string host, int port)
            => Get(host, port, TcpChannelSecurity.None);

        public static FramedConnection Get(string host, int port, TcpChannelSecurity security)
        {
            // The key includes the security mode: a plaintext connection and a TLS one to the same
            // host:port are different endpoints, and handing a caller the wrong one would either fail
            // to negotiate or silently drop the protection they asked for.
            var key = security.IsSecure ? $"tcps://{host}:{port}" : $"tcp://{host}:{port}";

            return ConnectionPool.Get(key, () => Dial(host, port, security), key);
        }

        private static Stream Dial(string host, int port, TcpChannelSecurity security)
        {
            TcpClient client;
            try
            {
                client = new TcpClient { NoDelay = true };
                client.Connect(host, port);
            }
            catch (SocketException ex)
            {
                throw new RemotingConnectionException(
                    $"Cannot reach the remoting endpoint at tcp://{host}:{port}. {ex.Message}", ex);
            }

            return security.IsSecure ? security.AuthenticateAsClient(client.GetStream(), host) : client.GetStream();
        }

        public static void CloseAll() => ConnectionPool.CloseAll();
    }

    /// <summary>
    /// The terminal client sink: serializes the message, sends it, and deserializes the reply.
    /// </summary>
    internal sealed class TcpClientTransportSink : IMessageSink
    {
        private readonly string _host;
        private readonly int _port;
        private readonly TcpChannelSecurity _security;

        public TcpClientTransportSink(string host, int port, TcpChannelSecurity security)
        {
            _host = host;
            _port = port;
            _security = security;
        }

        public IMessageSink? NextSink => null;

        /// <summary>Per-call timeout. Zero or infinite means wait indefinitely.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        public IMessage? SyncProcessMessage(IMessage msg)
        {
            var formatter = ServerDispatcher.CreateFormatter();
            var payload = formatter.SerializeToArray(msg);

            var connection = TcpConnectionPool.Get(_host, _port, _security);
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
                TcpConnectionPool.Get(_host, _port, _security).SendOneWay(payload);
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

        public TcpClientChannel(string? name, object? sinkProvider)
        {
            ChannelName = name ?? TcpScheme.Name;
            SinkProvider = SinkChain.Coerce<IClientSinkProvider>(sinkProvider, nameof(sinkProvider));
        }

        /// <summary>Sinks wrapped around the transport, outermost first. Null for none.</summary>
        public IClientSinkProvider? SinkProvider { get; set; }

        public string ChannelName { get; private set; } = TcpScheme.Name;
        public int ChannelPriority { get; private set; } = 1;

        /// <summary>Per-call timeout applied to sinks this channel creates.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>TLS settings for connections this channel opens. Plaintext by default.</summary>
        public TcpChannelSecurity Security { get; set; } = TcpChannelSecurity.None;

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
            var transport = new TcpClientTransportSink(host, port, Security) { Timeout = Timeout };
            return SinkChain.Build(SinkProvider, this, url, transport);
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

        public TcpServerChannel(string? name, int port) : this(name, port, null) { }

        public TcpServerChannel(string? name, int port, object? sinkProvider)
        {
            ChannelName = name ?? TcpScheme.Name;
            _port = port;
            SinkProvider = SinkChain.Coerce<IServerSinkProvider>(sinkProvider, nameof(sinkProvider));
        }

        /// <summary>Sinks wrapped around dispatch, outermost first. Null for none.</summary>
        public IServerSinkProvider? SinkProvider { get; set; }

        /// <summary>Built once, on the first accepted connection, so the chain is per channel.</summary>
        private Lazy<Func<byte[], byte[]>> _handler = null!;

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

        /// <summary>
        /// TLS settings for connections this channel accepts. Plaintext by default.
        /// </summary>
        /// <remarks>
        /// Must be set before <c>StartListening</c>: a channel cannot start requiring TLS half way
        /// through, and a client that negotiated plaintext cannot be upgraded.
        /// </remarks>
        public TcpChannelSecurity Security { get; set; } = TcpChannelSecurity.None;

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

                _handler = new Lazy<Func<byte[], byte[]>>(
                    () => ServerDispatcher.CreateHandler(SinkProvider, this));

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

                // Negotiation happens off the accept loop: a client that opens a socket and then says
                // nothing would otherwise stall every other client waiting to be accepted.
                _ = Task.Run(() => AcceptOne(client));
            }
        }

        private void AcceptOne(TcpClient client)
        {
            Stream stream;
            try
            {
                stream = Security.IsSecure
                    ? Security.AuthenticateAsServer(client.GetStream())
                    : client.GetStream();
            }
            catch (Exception)
            {
                // A peer that cannot negotiate is not an error for this endpoint; it is one refused
                // client. The listener carries on.
                try { client.Dispose(); } catch { /* nothing further to do */ }
                return;
            }

            var connection = new FramedConnection(
                stream, _handler.Value, $"tcp://{client.Client.RemoteEndPoint}");

            lock (_sync) _connections.Add(connection);
            connection.Closed += c => { lock (_sync) _connections.Remove(c); };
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

        /// <summary>
        /// TLS settings, applied to both halves. Set before registering the channel.
        /// </summary>
        public TcpChannelSecurity Security
        {
            get => _client.Security;
            set
            {
                _client.Security = value;
                if (_server != null) _server.Security = value;
            }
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
            _client.SinkProvider = SinkChain.Coerce<IClientSinkProvider>(clientSinkProvider, nameof(clientSinkProvider));
            if (port > 0) _server = new TcpServerChannel(name, port, serverSinkProvider);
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
