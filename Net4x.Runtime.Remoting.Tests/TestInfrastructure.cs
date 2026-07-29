using System;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;
using Xunit;

// The library keeps process-wide state (registered channels, the identity table), so tests must not
// run concurrently with one another.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// Brings up a real tcp server channel on an ephemeral port plus a client channel, and tears
    /// everything down afterwards. Calls made through it go over a real socket and through real
    /// serialization.
    /// </summary>
    public sealed class RemotingHost : IDisposable
    {
        private readonly TcpServerChannel _server;
        private readonly TcpClientChannel _client;

        public RemotingHost()
        {
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            ChannelServices.ResetForTests();

            RemotingConfiguration.AllowAssembly(typeof(Order).Assembly);

            _server = new TcpServerChannel("test-server", 0);
            ChannelServices.RegisterChannel(_server, false);

            _client = new TcpClientChannel("test-client", null);
            ChannelServices.RegisterChannel(_client, false);

            Port = _server.Port;
        }

        public int Port { get; }

        public string UrlFor(string objectUri) => $"tcp://localhost:{Port}/{objectUri}";

        /// <summary>Publishes a well-known type and returns a client proxy shaped for <typeparamref name="TContract"/>.</summary>
        public TContract Publish<TContract>(Type serviceType, string objectUri, WellKnownObjectMode mode)
        {
            RemotingConfiguration.RegisterWellKnownServiceType(serviceType, objectUri, mode);
            return (TContract)RemotingServices.Connect(typeof(TContract), UrlFor(objectUri));
        }

        public void Dispose()
        {
            ChannelServices.ResetForTests();
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
        }
    }
}
