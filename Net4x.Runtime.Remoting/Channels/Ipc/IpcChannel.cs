using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Remoting.Messaging;
using System.Threading;
using System.Threading.Tasks;
using Net4x.Runtime.Remoting.Internal;
using Net4x.Runtime.Remoting.Internal.Dispatch;
using Net4x.Runtime.Remoting.Internal.Transport;

namespace System.Runtime.Remoting.Channels.Ipc
{
    /// <summary>Shared naming for the ipc channel family.</summary>
    internal static class IpcScheme
    {
        public const string Name = "ipc";

        public static bool Handles(string url)
            => url != null && url.StartsWith("ipc://", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The pipe name behind a port name. Prefixed so an ipc channel cannot be reached by, or
        /// collide with, an unrelated pipe that happens to share the port name.
        /// </summary>
        public static string PipeName(string portName) => "net4x-remoting." + portName;
    }

    /// <summary>Opens outbound pipe connections, pooled per port name by <see cref="ConnectionPool"/>.</summary>
    internal static class IpcConnectionPool
    {
        /// <summary>How long to wait for a pipe that exists but has no free server instance.</summary>
        internal static int ConnectTimeoutMilliseconds { get; set; } = 10_000;

        public static FramedConnection Get(string portName)
        {
            var key = "ipc://" + portName;
            return ConnectionPool.Get(key, () => Dial(portName), key);
        }

        private static Stream Dial(string portName)
        {
            var pipe = new NamedPipeClientStream(
                ".", IpcScheme.PipeName(portName), PipeDirection.InOut, PipeOptions.Asynchronous);

            try
            {
                pipe.Connect(ConnectTimeoutMilliseconds);
                return pipe;
            }
            catch (Exception ex)
            {
                pipe.Dispose();
                throw new RemotingConnectionException(
                    $"Cannot reach the remoting endpoint at ipc://{portName}. Either nothing is listening on " +
                    "that port name, or it belongs to another user. " + ex.Message, ex);
            }
        }
    }

    /// <summary>The terminal client sink: serializes, sends over the pipe, deserializes the reply.</summary>
    internal sealed class IpcClientTransportSink : IMessageSink
    {
        private readonly string _portName;

        public IpcClientTransportSink(string portName) => _portName = portName;

        public IMessageSink? NextSink => null;

        /// <summary>Per-call timeout. Zero or infinite means wait indefinitely.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        public IMessage? SyncProcessMessage(IMessage msg)
        {
            var formatter = ServerDispatcher.CreateFormatter();
            var payload = formatter.SerializeToArray(msg);

            var response = IpcConnectionPool.Get(_portName).SendRequest(payload, Timeout);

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
                IpcConnectionPool.Get(_portName).SendOneWay(payload);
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

    /// <summary>An ipc channel that can only originate calls.</summary>
    public class IpcClientChannel : IChannelSender
    {
        public IpcClientChannel() { }

        public IpcClientChannel(string? name, object? sinkProvider) => ChannelName = name ?? IpcScheme.Name;

        public string ChannelName { get; } = IpcScheme.Name;
        public int ChannelPriority { get; } = 1;

        /// <summary>Per-call timeout applied to sinks this channel creates.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        public string? Parse(string url, out string? objectURI)
        {
            objectURI = null;
            if (!IpcScheme.Handles(url)) return null;
            if (!IpcUrl.TryParse(url, out var portName, out var obj)) return null;
            objectURI = obj;
            return "ipc://" + portName;
        }

        public IMessageSink? CreateMessageSink(string? url, object? remoteChannelData, out string? objectURI)
        {
            objectURI = null;
            if (url == null || !IpcScheme.Handles(url)) return null;
            if (!IpcUrl.TryParse(url, out var portName, out var obj)) return null;

            objectURI = obj;
            return new IpcClientTransportSink(portName) { Timeout = Timeout };
        }
    }

    /// <summary>
    /// An ipc channel that listens on a named pipe.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reason to prefer this over tcp for same-machine work: there is no port, so nothing is
    /// reachable from off the machine and nothing can collide with, or be pre-empted by, another
    /// process binding the same port. A child application domain is the obvious case — its objects are
    /// private to its parent, and a loopback socket is a wider door than that needs.
    /// </para>
    /// <para>
    /// The pipe is created with default security, which on Windows means the creating user and
    /// administrators. Explicit ACLs are not wired up: <c>PipeSecurity</c> lives in a separate package
    /// on both target frameworks, and adding a dependency to express the default would be a poor
    /// trade. See docs/deviations.md.
    /// </para>
    /// </remarks>
    public class IpcServerChannel : IChannelReceiver, IDisposable
    {
        private readonly List<FramedConnection> _connections = new();
        private readonly object _sync = new();
        private CancellationTokenSource? _shutdown;
        private bool _listening;

        /// <summary>Built once, on the first accepted connection, so the chain is per channel.</summary>
        private Lazy<Func<byte[], byte[]>> _handler = null!;

        public IpcServerChannel(string portName) : this(null, portName) { }

        public IpcServerChannel(string? name, string portName)
        {
            if (string.IsNullOrEmpty(portName)) throw new ArgumentNullException(nameof(portName));
            ChannelName = name ?? IpcScheme.Name;
            PortName = portName;
        }

        public string ChannelName { get; }
        public int ChannelPriority { get; } = 1;

        /// <summary>Sinks wrapped around dispatch, outermost first. Null for none.</summary>
        public IServerSinkProvider? SinkProvider { get; set; }

        /// <summary>The name clients dial: <c>ipc://portName/objectUri</c>.</summary>
        public string PortName { get; }

        /// <summary>
        /// How many pipe instances accept concurrently. Each carries many multiplexed calls, so this
        /// bounds distinct connecting processes rather than calls in flight.
        /// </summary>
        public int MaxConcurrentConnections { get; set; } = 8;

        public object? ChannelData => new ChannelDataStore(new[] { ChannelUri });

        private string ChannelUri => "ipc://" + PortName;

        public string? Parse(string url, out string? objectURI)
        {
            objectURI = null;
            if (!IpcScheme.Handles(url)) return null;
            if (!IpcUrl.TryParse(url, out var portName, out var obj)) return null;
            objectURI = obj;
            return "ipc://" + portName;
        }

        public string[] GetUrlsForUri(string objectURI)
            => new[] { RemotingUrl.Combine(ChannelUri, objectURI) };

        public void StartListening(object? data)
        {
            lock (_sync)
            {
                if (_listening) return;
                _listening = true;
                _shutdown = new CancellationTokenSource();
                _handler = new Lazy<Func<byte[], byte[]>>(
                    () => ServerDispatcher.CreateHandler(SinkProvider, this));

                var token = _shutdown.Token;

                // One accept loop per instance. Unlike a socket listener, a pipe server *is* the
                // connection once a client attaches, so accepting concurrently needs several of them.
                for (var i = 0; i < Math.Max(1, MaxConcurrentConnections); i++)
                    _ = Task.Run(() => AcceptLoopAsync(token));
            }
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream pipe;
                try
                {
                    pipe = new NamedPipeServerStream(
                        IpcScheme.PipeName(PortName), PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                }
                catch (IOException)
                {
                    // Every instance is busy. Back off rather than spinning; one will free up as
                    // clients disconnect.
                    try { await Task.Delay(50, token).ConfigureAwait(false); } catch (OperationCanceledException) { }
                    continue;
                }

                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    pipe.Dispose();
                    return;      // cancelled, or the pipe was torn down under us
                }

                var connection = new FramedConnection(
                    pipe, _handler.Value, $"ipc://{PortName}");

                lock (_sync) _connections.Add(connection);
                connection.Closed += c => { lock (_sync) _connections.Remove(c); };
            }
        }

        public void StopListening(object? data)
        {
            lock (_sync)
            {
                if (!_listening) return;
                _listening = false;

                _shutdown?.Cancel();
                foreach (var c in _connections.ToArray()) c.Dispose();
                _connections.Clear();
                _shutdown?.Dispose();
                _shutdown = null;
            }
        }

        public void Dispose() => StopListening(null);
    }

    /// <summary>
    /// An ipc channel that both sends and receives. The parameterless form is send-only, matching the
    /// tcp channel's shape.
    /// </summary>
    public class IpcChannel : IChannelSender, IChannelReceiver, IDisposable
    {
        private readonly IpcClientChannel _client;
        private readonly IpcServerChannel? _server;

        public IpcChannel() => _client = new IpcClientChannel();

        public IpcChannel(string portName)
        {
            _client = new IpcClientChannel();
            if (!string.IsNullOrEmpty(portName)) _server = new IpcServerChannel(portName);
        }

        public IpcChannel(IDictionary? properties, object? clientSinkProvider, object? serverSinkProvider)
        {
            _client = new IpcClientChannel();

            string? portName = null;
            string? name = null;
            if (properties != null)
            {
                portName = properties["portName"]?.ToString();
                name = properties["name"]?.ToString();
            }

            ChannelName = name ?? IpcScheme.Name;
            if (!string.IsNullOrEmpty(portName)) _server = new IpcServerChannel(name, portName!);
        }

        public string ChannelName { get; } = IpcScheme.Name;
        public int ChannelPriority => 1;

        /// <summary>The port name this channel listens on, or null when it only sends.</summary>
        public string? PortName => _server?.PortName;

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

    /// <summary>
    /// Parsing for <c>ipc://portName/objectUri</c>.
    /// </summary>
    /// <remarks>
    /// Separate from <c>RemotingUrl</c> because an ipc url has no host and no port: the authority is
    /// the whole port name, and splitting it on a colon the way a tcp url is split would truncate any
    /// port name containing one.
    /// </remarks>
    internal static class IpcUrl
    {
        public static bool TryParse(string url, out string portName, out string objectUri)
        {
            portName = objectUri = string.Empty;
            if (string.IsNullOrEmpty(url)) return false;

            var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return false;

            var rest = url.Substring(schemeEnd + 3);
            var slash = rest.IndexOf('/');
            portName = slash < 0 ? rest : rest.Substring(0, slash);
            objectUri = slash < 0 ? string.Empty : rest.Substring(slash + 1);

            return portName.Length > 0;
        }
    }
}
