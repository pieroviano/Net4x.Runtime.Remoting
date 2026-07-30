using System;
using System.Collections.Concurrent;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;
using System.Runtime.Remoting.Messaging;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// Custom sink chains: user code inserted between the proxy and the transport, and between the
    /// transport and dispatch.
    /// </summary>
    public sealed class SinkChainTests : IDisposable
    {
        public SinkChainTests()
        {
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            ChannelServices.ResetForTests();
            RemotingConfiguration.AllowAssembly(typeof(Order).Assembly);
        }

        public void Dispose()
        {
            ChannelServices.ResetForTests();
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
        }

        // ---------------------------------------------------------------- client side

        [Fact]
        public void A_client_sink_sees_every_call_and_its_reply()
        {
            var recorder = new RecordingProvider();
            var service = Publish("sink-client.rem", clientProvider: recorder);

            Assert.Equal(7, service.Add(3, 4));
            Assert.Equal("ab", service.Concat("a", "b"));

            Assert.Contains("Add", recorder.Calls);
            Assert.Contains("Concat", recorder.Calls);
            Assert.Equal(2, recorder.Replies);
        }

        /// <summary>
        /// A sink can answer without going to the transport at all — which is what makes caching,
        /// short-circuiting and offline stubs possible.
        /// </summary>
        [Fact]
        public void A_client_sink_can_answer_a_call_itself()
        {
            var service = Publish("sink-shortcircuit.rem", clientProvider: new ShortCircuitProvider());

            // The server would return 7; the sink answers 99 without asking it.
            Assert.Equal(99, service.Add(3, 4));
        }

        [Fact]
        public void Client_sinks_run_outermost_first()
        {
            var order = new ConcurrentQueue<string>();
            var outer = new OrderedProvider("outer", order);
            var inner = new OrderedProvider("inner", order);
            outer.Next = inner;

            var service = Publish("sink-order.rem", clientProvider: outer);
            service.Ping();

            Assert.Equal(new[] { "outer", "inner" }, order);
        }

        // ---------------------------------------------------------------- server side

        [Fact]
        public void A_server_sink_sees_every_dispatched_call()
        {
            var recorder = new ServerRecordingProvider();
            var service = Publish("sink-server.rem", serverProvider: recorder);

            Assert.Equal(9, service.Add(4, 5));

            Assert.Contains("Add", recorder.Calls);
        }

        /// <summary>A server sink wraps dispatch, so it sees the exception the call produced.</summary>
        [Fact]
        public void A_server_sink_observes_a_failure_without_changing_it()
        {
            var recorder = new ServerRecordingProvider();
            var service = Publish("sink-server-fail.rem", serverProvider: recorder);

            var ex = Assert.Throws<InvalidOperationException>(() => service.Fail("sink sees this"));

            Assert.Equal("sink sees this", ex.Message);
            Assert.Contains("Fail", recorder.Calls);
            Assert.Equal(1, recorder.Faults);
        }

        // ---------------------------------------------------------------- wiring

        [Fact]
        public void A_provider_of_the_wrong_shape_is_rejected_at_construction()
        {
            var ex = Assert.Throws<ArgumentException>(() => new TcpClientChannel("c", "not a provider"));
            Assert.Contains(nameof(IClientSinkProvider), ex.Message);

            Assert.Throws<ArgumentException>(() => new TcpServerChannel("s", 0, "not a provider"));
        }

        [Fact]
        public void No_provider_means_no_extra_sinks()
        {
            var service = Publish("sink-none.rem");
            Assert.Equal(3, service.Add(1, 2));
        }

        private IOrderService Publish(
            string objectUri, IClientSinkProvider clientProvider = null, IServerSinkProvider serverProvider = null)
        {
            var server = new TcpServerChannel("sink-server-channel", 0) { SinkProvider = serverProvider };
            ChannelServices.RegisterChannel(server, false);

            var client = new TcpClientChannel("sink-client-channel", null) { SinkProvider = clientProvider };
            ChannelServices.RegisterChannel(client, false);

            RemotingConfiguration.RegisterWellKnownServiceType(
                typeof(OrderService), objectUri, WellKnownObjectMode.Singleton);

            return (IOrderService)RemotingServices.Connect(
                typeof(IOrderService), $"tcp://localhost:{server.Port}/{objectUri}");
        }

        // ---------------------------------------------------------------- test sinks

        private sealed class RecordingProvider : IClientSinkProvider
        {
            public IClientSinkProvider Next { get; set; }
            public ConcurrentBag<string> Calls { get; } = new();
            public int Replies;

            public IMessageSink CreateSink(IChannelSender channel, string url, IMessageSink nextSink)
                => new Sink(this, nextSink);

            private sealed class Sink : DelegatingMessageSink
            {
                private readonly RecordingProvider _owner;
                public Sink(RecordingProvider owner, IMessageSink next) : base(next) => _owner = owner;

                public override IMessage SyncProcessMessage(IMessage msg)
                {
                    if (msg is IMethodMessage call) _owner.Calls.Add(call.MethodName);
                    var reply = base.SyncProcessMessage(msg);
                    System.Threading.Interlocked.Increment(ref _owner.Replies);
                    return reply;
                }
            }
        }

        private sealed class ShortCircuitProvider : IClientSinkProvider
        {
            public IClientSinkProvider Next { get; set; }

            public IMessageSink CreateSink(IChannelSender channel, string url, IMessageSink nextSink)
                => new Sink(nextSink);

            private sealed class Sink : DelegatingMessageSink
            {
                public Sink(IMessageSink next) : base(next) { }

                public override IMessage SyncProcessMessage(IMessage msg)
                    => msg is IMethodCallMessage { MethodName: "Add" } call
                        ? new ReturnMessage(99, null, 0, null, call)
                        : base.SyncProcessMessage(msg);
            }
        }

        private sealed class OrderedProvider : IClientSinkProvider
        {
            private readonly string _label;
            private readonly ConcurrentQueue<string> _order;

            public OrderedProvider(string label, ConcurrentQueue<string> order)
            {
                _label = label;
                _order = order;
            }

            public IClientSinkProvider Next { get; set; }

            public IMessageSink CreateSink(IChannelSender channel, string url, IMessageSink nextSink)
                => new Sink(_label, _order, nextSink);

            private sealed class Sink : DelegatingMessageSink
            {
                private readonly string _label;
                private readonly ConcurrentQueue<string> _order;

                public Sink(string label, ConcurrentQueue<string> order, IMessageSink next) : base(next)
                {
                    _label = label;
                    _order = order;
                }

                public override IMessage SyncProcessMessage(IMessage msg)
                {
                    _order.Enqueue(_label);
                    return base.SyncProcessMessage(msg);
                }
            }
        }

        private sealed class ServerRecordingProvider : IServerSinkProvider
        {
            public IServerSinkProvider Next { get; set; }
            public ConcurrentBag<string> Calls { get; } = new();
            public int Faults;

            public IMessageSink CreateSink(IChannelReceiver channel, IMessageSink nextSink)
                => new Sink(this, nextSink);

            private sealed class Sink : DelegatingMessageSink
            {
                private readonly ServerRecordingProvider _owner;
                public Sink(ServerRecordingProvider owner, IMessageSink next) : base(next) => _owner = owner;

                public override IMessage SyncProcessMessage(IMessage msg)
                {
                    if (msg is IMethodMessage call) _owner.Calls.Add(call.MethodName);

                    var reply = base.SyncProcessMessage(msg);
                    if (reply is IMethodReturnMessage { Exception: not null })
                        System.Threading.Interlocked.Increment(ref _owner.Faults);

                    return reply;
                }
            }
        }
    }
}
