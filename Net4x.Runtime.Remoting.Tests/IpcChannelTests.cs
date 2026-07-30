using System;
using System.Linq;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Ipc;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// The named-pipe transport. Every call here goes over a real pipe and through real serialization;
    /// the only thing that differs from the tcp tests is the stream underneath.
    /// </summary>
    public sealed class IpcChannelTests : IDisposable
    {
        private readonly string _portName = "net4x-test-" + Guid.NewGuid().ToString("N");
        private readonly IpcServerChannel _server;
        private readonly IpcClientChannel _client;

        public IpcChannelTests()
        {
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            ChannelServices.ResetForTests();
            RemotingConfiguration.AllowAssembly(typeof(Order).Assembly);

            _server = new IpcServerChannel("test-ipc-server", _portName);
            ChannelServices.RegisterChannel(_server, false);

            _client = new IpcClientChannel("test-ipc-client", null);
            ChannelServices.RegisterChannel(_client, false);
        }

        public void Dispose()
        {
            ChannelServices.ResetForTests();
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
        }

        private string UrlFor(string objectUri) => $"ipc://{_portName}/{objectUri}";

        private IOrderService Publish(string objectUri)
        {
            RemotingConfiguration.RegisterWellKnownServiceType(
                typeof(OrderService), objectUri, WellKnownObjectMode.Singleton);
            return (IOrderService)RemotingServices.Connect(typeof(IOrderService), UrlFor(objectUri));
        }

        [Fact]
        public void A_call_crosses_a_named_pipe()
        {
            var service = Publish("ipc-basic.rem");

            Assert.Equal(7, service.Add(3, 4));
            Assert.Equal("ab", service.Concat("a", "b"));
        }

        [Fact]
        public void A_serializable_graph_round_trips_over_a_pipe()
        {
            var service = Publish("ipc-graph.rem");

            var order = service.Get(11);

            Assert.Equal(11, order.Id);
            Assert.Equal("ACME", order.Customer);
            Assert.Equal(42.50m, order.Total);
            Assert.Equal(new[] { "widget", "gadget" }, order.Lines);
        }

        [Fact]
        public void Ref_and_out_parameters_come_back_over_a_pipe()
        {
            var service = Publish("ipc-byref.rem");

            Assert.True(service.TryLookup(3, out var order));
            Assert.Equal(3, order.Id);

            var total = 10;
            service.Accumulate(ref total, 5);
            Assert.Equal(15, total);
        }

        [Fact]
        public void A_server_exception_keeps_its_type_over_a_pipe()
        {
            var service = Publish("ipc-fail.rem");

            var ex = Assert.Throws<InvalidOperationException>(() => service.Fail("pipe failure"));
            Assert.Equal("pipe failure", ex.Message);
        }

        /// <summary>
        /// The property that makes the pipe transport worth having as a peer of tcp: the connection is
        /// symmetric, so a server calls back into a client that is not listening for anything.
        /// </summary>
        [Fact]
        public void A_server_calls_back_into_the_client_over_the_same_pipe()
        {
            var service = Publish("ipc-callback.rem");
            var callback = new RecordingCallback();

            service.Subscribe(callback);

            Assert.True(SpinWait.SpinUntil(() => callback.Messages.Count > 0, TimeSpan.FromSeconds(10)));
            Assert.Contains("subscribed", callback.Messages);
            Assert.Equal(1, service.CallbackCount);
        }

        [Fact]
        public void Concurrent_calls_are_multiplexed_over_one_pipe()
        {
            var service = Publish("ipc-concurrent.rem");

            var results = new int[100];
            Parallel.For(0, results.Length, i => results[i] = service.Add(i, i));

            Assert.All(results.Select((r, i) => (r, i)), t => Assert.Equal(t.i * 2, t.r));
        }

        [Fact]
        public void A_url_for_a_port_that_is_not_listening_says_so()
        {
            var original = IpcConnectionPool.ConnectTimeoutMilliseconds;
            IpcConnectionPool.ConnectTimeoutMilliseconds = 250;   // nothing will ever answer; do not wait
            try
            {
                var absent = (IOrderService)RemotingServices.Connect(
                    typeof(IOrderService), $"ipc://net4x-absent-{Guid.NewGuid():N}/nothing.rem");

                var ex = Assert.Throws<RemotingConnectionException>(() => absent.Add(1, 2));
                Assert.Contains("ipc://", ex.Message);
            }
            finally
            {
                IpcConnectionPool.ConnectTimeoutMilliseconds = original;
            }
        }

        [Fact]
        public void The_channel_publishes_an_ipc_url_for_a_published_object()
        {
            Publish("ipc-urls.rem");

            var url = Assert.Single(ChannelServices.GetUrlsForObjectUri("ipc-urls.rem"));
            Assert.Equal($"ipc://{_portName}/ipc-urls.rem", url);
        }

        [Theory]
        [InlineData("ipc://my-port/some.rem", "my-port", "some.rem")]
        [InlineData("ipc://my-port/", "my-port", "")]
        [InlineData("ipc://my-port", "my-port", "")]
        // A port name may contain a colon; splitting it like a tcp authority would truncate it.
        [InlineData("ipc://weird:name/obj.rem", "weird:name", "obj.rem")]
        public void Ipc_urls_parse(string url, string expectedPort, string expectedObject)
        {
            Assert.True(IpcUrl.TryParse(url, out var portName, out var objectUri));
            Assert.Equal(expectedPort, portName);
            Assert.Equal(expectedObject, objectUri);
        }

        [Fact]
        public void A_client_channel_declines_a_url_it_does_not_own()
        {
            Assert.Null(_client.Parse("tcp://localhost:9/obj", out _));
            Assert.NotNull(_client.Parse("ipc://port/obj", out _));
        }

        private sealed class RecordingCallback : MarshalByRefObject, ICallback
        {
            public System.Collections.Concurrent.ConcurrentBag<string> Messages { get; } = new();

            public void Notify(string message) => Messages.Add(message);
        }
    }
}
