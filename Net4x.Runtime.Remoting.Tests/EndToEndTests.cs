using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Remoting;
using System.Threading.Tasks;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// Real calls over a real tcp socket, through real serialization and real dispatch. Client and
    /// server share this process, so a MarshalByRefObject argument resolves back to its real instance
    /// rather than a proxy — cross-process reference behaviour is covered by the sample pair instead.
    /// </summary>
    public class EndToEndTests
    {
        [Fact]
        public void Singleton_call_returns_a_value()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            Assert.Equal(7, svc.Add(3, 4));
            Assert.Equal("abcdef", svc.Concat("abc", "def"));
        }

        [Fact]
        public void Complex_dto_round_trips_over_the_wire()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var order = svc.Get(42);

            Assert.Equal(42, order.Id);
            Assert.Equal("ACME", order.Customer);
            Assert.Equal(42.50m, order.Total);
            Assert.Equal(new DateTime(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc), order.Placed);
            Assert.Equal(new[] { "widget", "gadget" }, order.Lines);
            Assert.Null(order.NotSent);      // [NonSerialized] did not travel
        }

        [Fact]
        public void Dto_sent_from_client_to_server_and_back()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var sent = new Order { Id = 9, Customer = "Client", Total = 1.23m };
            sent.SetSecret("round-trip");
            sent.Lines.Add("line-1");

            var back = svc.RoundTrip(sent);

            Assert.Equal(9, back.Id);
            Assert.Equal("Client", back.Customer);
            Assert.Equal("round-trip", back.RevealSecret());
            Assert.Equal(new[] { "line-1" }, back.Lines);
            Assert.NotSame(sent, back);      // it really made the trip
        }

        [Fact]
        public void Arrays_and_enums_cross_the_wire()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            Assert.Equal(15, svc.Sum(new[] { 1, 2, 3, 4, 5 }));
            Assert.Equal(Priority.High, svc.Escalate(Priority.Low));
        }

        [Fact]
        public void Out_parameters_come_back()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            Assert.True(svc.TryLookup(3, out var found));
            Assert.Equal(3, found.Id);

            Assert.False(svc.TryLookup(0, out var missing));
            Assert.Null(missing);
        }

        [Fact]
        public void Ref_parameters_come_back()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var total = 100;
            svc.Accumulate(ref total, 23);
            Assert.Equal(123, total);
        }

        [Fact]
        public void Generic_methods_work_over_the_wire()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            Assert.Equal("hello", svc.Echo("hello"));
            Assert.Equal(42, svc.Echo(42));
            Assert.Equal(Priority.High, svc.Echo(Priority.High));
        }

        [Fact]
        public void Overloads_resolve_by_full_signature_not_by_name()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            Assert.Equal(10, svc.Overloaded(5));
            Assert.Equal("xx", svc.Overloaded("x"));
        }

        [Fact]
        public void Properties_work_over_the_wire()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            Assert.Equal("orders", svc.Name);
            svc.Name = "renamed";
            Assert.Equal("renamed", svc.Name);
        }

        [Fact]
        public void Server_exceptions_arrive_with_their_original_type_and_message()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var ex = Assert.Throws<InvalidOperationException>(() => svc.Fail("server said no"));
            Assert.Equal("server said no", ex.Message);
        }

        [Fact]
        public void Custom_exception_types_keep_their_data()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var ex = Assert.Throws<CustomFailure>(() => svc.FailCustom("bad input", 451));
            Assert.Equal("bad input", ex.Message);
            Assert.Equal(451, ex.Code);
        }

        [Fact]
        public void Singleton_shares_one_instance_across_calls()
        {
            using var host = new RemotingHost();
            OrderService.InstanceCount = 0;
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            svc.Ping();
            svc.Ping();
            svc.Ping();

            Assert.Equal(1, OrderService.InstanceCount);
        }

        [Fact]
        public void SingleCall_creates_a_fresh_instance_per_call()
        {
            using var host = new RemotingHost();
            OrderService.InstanceCount = 0;
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.SingleCall);

            svc.Ping();
            svc.Ping();
            svc.Ping();

            Assert.Equal(3, OrderService.InstanceCount);
        }

        [Fact]
        public void Same_url_yields_the_same_proxy_instance()
        {
            using var host = new RemotingHost();
            RemotingConfiguration.RegisterWellKnownServiceType(
                typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var a = RemotingServices.Connect(typeof(IOrderService), host.UrlFor("orders.rem"));
            var b = RemotingServices.Connect(typeof(IOrderService), host.UrlFor("orders.rem"));

            Assert.Same(a, b);      // remote reference identity is observable
        }

        [Fact]
        public void Calling_an_unpublished_uri_reports_it_clearly()
        {
            using var host = new RemotingHost();
            var svc = (IOrderService)RemotingServices.Connect(typeof(IOrderService), host.UrlFor("nothing-here.rem"));

            var ex = Assert.Throws<RemotingException>(() => svc.Ping());
            Assert.Contains("nothing-here.rem", ex.Message);
        }

        [Fact]
        public void Unreachable_endpoint_reports_it_clearly()
        {
            using var host = new RemotingHost();
            // Port 1 is reserved and nothing listens there.
            var svc = (IOrderService)RemotingServices.Connect(typeof(IOrderService), "tcp://localhost:1/orders.rem");

            // A socket that will not open is a connection failure, and says so by its type: a caller
            // can tell "nothing is there" from "it answered and refused".
            var ex = Assert.Throws<RemotingConnectionException>(() => svc.Ping());
            Assert.Contains("Cannot reach", ex.Message);
        }

        [Fact]
        public void Many_concurrent_calls_multiplex_over_one_connection()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var results = new int[200];
            Parallel.For(0, results.Length, i => results[i] = svc.Add(i, i));

            Assert.All(results.Select((r, i) => (r, i)), t => Assert.Equal(t.i * 2, t.r));
        }

        [Fact]
        public void Large_payloads_survive_framing()
        {
            using var host = new RemotingHost();
            var svc = host.Publish<IOrderService>(typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

            var big = new Order { Id = 1, Customer = new string('x', 400_000) };
            for (var i = 0; i < 2_000; i++) big.Lines.Add("line-" + i);

            var back = svc.RoundTrip(big);

            Assert.Equal(400_000, back.Customer.Length);
            Assert.Equal(2_000, back.Lines.Count);
            Assert.Equal("line-1999", back.Lines[1999]);
        }
    }
}
