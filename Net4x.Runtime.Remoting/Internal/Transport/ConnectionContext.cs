using System;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Messaging;
using System.Threading;
using Net4x.Runtime.Remoting.Internal.Dispatch;

namespace Net4x.Runtime.Remoting.Internal.Transport
{
    /// <summary>
    /// The connection the call currently being dispatched arrived on.
    /// </summary>
    /// <remarks>
    /// This is what lets a callback reach a peer that is not addressable. A client with no receiver
    /// channel marshals an object under a bare uri with no scheme; when the server unmarshals that
    /// reference it has nothing to dial, so the proxy binds to the connection the request came in on and
    /// sends its calls back down it. See docs/deviations.md.
    /// </remarks>
    internal static class ConnectionContext
    {
        private static readonly AsyncLocal<FramedConnection?> CurrentConnection = new();

        public static FramedConnection? Current
        {
            get => CurrentConnection.Value;
            set => CurrentConnection.Value = value;
        }
    }

    /// <summary>
    /// A terminal message sink bound to one already-established connection, rather than to a url that
    /// would have to be dialed.
    /// </summary>
    internal sealed class ConnectionBoundSink : IMessageSink
    {
        private readonly FramedConnection _connection;

        public ConnectionBoundSink(FramedConnection connection) => _connection = connection;

        public IMessageSink? NextSink => null;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

        public IMessage? SyncProcessMessage(IMessage msg)
        {
            if (!_connection.IsOpen)
                throw new RemotingException(
                    $"The callback connection to {_connection.Description} has closed, so this reference can no " +
                    "longer be used. The peer disconnected.");

            var formatter = ServerDispatcher.CreateFormatter();
            var payload = formatter.SerializeToArray(msg);
            var response = _connection.SendRequest(payload, Timeout);

            return formatter.DeserializeFromArray(response, 0, response.Length) as IMessage
                   ?? new ReturnMessage(
                       new RemotingException("The reply did not contain a remoting message."),
                       msg as IMethodCallMessage);
        }

        public IMessageCtrl? AsyncProcessMessage(IMessage msg, IMessageSink? replySink)
        {
            var formatter = ServerDispatcher.CreateFormatter();
            var payload = formatter.SerializeToArray(msg);

            if (replySink == null)
            {
                _connection.SendOneWay(payload);
                return null;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { replySink.SyncProcessMessage(SyncProcessMessage(msg)!); }
                catch (Exception ex) { replySink.SyncProcessMessage(new ReturnMessage(ex, msg as IMethodCallMessage)); }
            });
            return null;
        }

        /// <summary>Stable per-connection identity, used to key the proxy cache.</summary>
        public string ConnectionKey => "conn:" + _connection.GetHashCode().ToString("x8");
    }
}
