using System;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Lifetime;
using System.Runtime.Remoting.Messaging;
using System.Threading;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// Leases and sponsors: how long a published object stays published, and who gets to extend it.
    /// </summary>
    public class LifetimeTests : IDisposable
    {
        private readonly TimeSpan _lease = LifetimeServices.LeaseTime;
        private readonly TimeSpan _renew = LifetimeServices.RenewOnCallTime;
        private readonly TimeSpan _poll = LifetimeServices.LeaseManagerPollTime;

        public void Dispose()
        {
            LifetimeServices.LeaseTime = _lease;
            LifetimeServices.RenewOnCallTime = _renew;
            LifetimeServices.LeaseManagerPollTime = _poll;
            LeaseManager.ResetForTests();
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
        }

        [Fact]
        public void A_lease_starts_from_the_configured_defaults()
        {
            LifetimeServices.LeaseTime = TimeSpan.FromMinutes(9);
            LifetimeServices.RenewOnCallTime = TimeSpan.FromMinutes(3);

            var lease = LifetimeServices.GetLease(new OrderService());

            Assert.Equal(TimeSpan.FromMinutes(9), lease.InitialLeaseTime);
            Assert.Equal(TimeSpan.FromMinutes(3), lease.RenewOnCallTime);
            Assert.Equal(LeaseState.Active, lease.CurrentState);
            Assert.True(lease.CurrentLeaseTime > TimeSpan.Zero);
        }

        [Fact]
        public void The_same_object_keeps_the_same_lease()
        {
            var target = new OrderService();

            Assert.Same(LifetimeServices.GetLease(target), LifetimeServices.GetLease(target));
        }

        [Fact]
        public void Renew_extends_but_never_shortens()
        {
            LifetimeServices.LeaseTime = TimeSpan.FromMinutes(5);
            var lease = LifetimeServices.GetLease(new OrderService());

            var afterLonger = lease.Renew(TimeSpan.FromMinutes(30));
            Assert.True(afterLonger > TimeSpan.FromMinutes(29));

            // A shorter renewal is not a truncation: the longest wins, as on .NET Framework.
            lease.Renew(TimeSpan.FromSeconds(1));
            Assert.True(lease.CurrentLeaseTime > TimeSpan.FromMinutes(29));
        }

        [Fact]
        public void A_zero_lease_time_means_never_expires()
        {
            LifetimeServices.LeaseTime = TimeSpan.Zero;
            var lease = LifetimeServices.GetLease(new OrderService());

            Assert.Equal(LeaseState.Active, lease.CurrentState);
        }

        [Fact]
        public void An_expired_lease_reports_itself_expired()
        {
            LifetimeServices.LeaseTime = TimeSpan.FromMilliseconds(50);
            var lease = LifetimeServices.GetLease(new OrderService());

            Assert.True(SpinWait.SpinUntil(() => lease.CurrentState == LeaseState.Expired,
                TimeSpan.FromSeconds(5)));
        }

        /// <summary>
        /// The reaper is what makes a lease mean anything: it unpublishes the object behind it.
        /// </summary>
        [Fact]
        public void The_reaper_unpublishes_an_object_whose_lease_ran_out()
        {
            LifetimeServices.LeaseTime = TimeSpan.FromMilliseconds(50);
            LifetimeServices.RenewOnCallTime = TimeSpan.Zero;
            LifetimeServices.LeaseManagerPollTime = TimeSpan.FromMilliseconds(100);

            var target = new OrderService();
            RemotingServices.Marshal(target, "reaped.rem");
            LifetimeServices.GetLease(target);          // tracking only starts once a lease exists

            Assert.True(
                SpinWait.SpinUntil(() => RemotingServices.GetObjectUri(target) == null, TimeSpan.FromSeconds(15)),
                "the reaper should have revoked the identity once the lease expired");
        }

        /// <summary>A sponsor that answers keeps the object alive; the reaper asks before revoking.</summary>
        [Fact]
        public void A_sponsor_can_keep_an_object_alive()
        {
            LifetimeServices.LeaseTime = TimeSpan.FromMilliseconds(50);
            LifetimeServices.RenewOnCallTime = TimeSpan.Zero;
            LifetimeServices.LeaseManagerPollTime = TimeSpan.FromMilliseconds(100);

            var target = new OrderService();
            RemotingServices.Marshal(target, "sponsored.rem");

            var sponsor = new CountingSponsor(TimeSpan.FromMinutes(10));
            LifetimeServices.GetLease(target).Register(sponsor);

            Assert.True(SpinWait.SpinUntil(() => sponsor.Asked > 0, TimeSpan.FromSeconds(15)),
                "the reaper should have asked the sponsor");
            Assert.NotNull(RemotingServices.GetObjectUri(target));
        }

        [Fact]
        public void A_sponsor_that_declines_does_not_keep_it_alive()
        {
            LifetimeServices.LeaseTime = TimeSpan.FromMilliseconds(50);
            LifetimeServices.RenewOnCallTime = TimeSpan.Zero;
            LifetimeServices.LeaseManagerPollTime = TimeSpan.FromMilliseconds(100);

            var target = new OrderService();
            RemotingServices.Marshal(target, "declined.rem");
            LifetimeServices.GetLease(target).Register(new CountingSponsor(TimeSpan.Zero));

            Assert.True(
                SpinWait.SpinUntil(() => RemotingServices.GetObjectUri(target) == null, TimeSpan.FromSeconds(15)),
                "a sponsor returning zero should not extend the lease");
        }

        [Fact]
        public void ClientSponsor_registers_and_unregisters()
        {
            var target = new OrderService();
            var sponsor = new ClientSponsor(TimeSpan.FromMinutes(4));

            Assert.True(sponsor.Register(target));
            Assert.Equal(TimeSpan.FromMinutes(4), sponsor.Renewal(LifetimeServices.GetLease(target)));

            sponsor.Unregister(target);
            sponsor.Close();
        }

        private sealed class CountingSponsor : MarshalByRefObject, ISponsor
        {
            private readonly TimeSpan _renewal;
            private int _asked;

            public CountingSponsor(TimeSpan renewal) => _renewal = renewal;

            public int Asked => Volatile.Read(ref _asked);

            public TimeSpan Renewal(ILease lease)
            {
                Interlocked.Increment(ref _asked);
                return _renewal;
            }
        }
    }

    /// <summary>
    /// One-way calls and logical call-context flow — both cross the wire, so both need a real host.
    /// </summary>
    public class OneWayAndCallContextTests
    {
        private static IOrderService Publish(RemotingHost host, string uri)
            => host.Publish<IOrderService>(typeof(OrderService), uri, WellKnownObjectMode.Singleton);

        // ---------------------------------------------------------------- one-way

        [Fact]
        public void A_one_way_call_reaches_the_server()
        {
            using var host = new RemotingHost();
            var service = Publish(host, "oneway.rem");

            service.FireAndForget("hello");

            Assert.True(SpinWait.SpinUntil(() => service.FireAndForgetCount == 1, TimeSpan.FromSeconds(10)),
                "the one-way call should still have arrived");
            Assert.Equal("hello", service.LastFireAndForget);
        }

        /// <summary>
        /// The defining property: nothing comes back, including a failure. A caller that needs to know
        /// must not mark the method one-way.
        /// </summary>
        [Fact]
        public void A_one_way_call_does_not_report_a_server_side_failure()
        {
            using var host = new RemotingHost();
            var service = Publish(host, "oneway-fail.rem");

            service.FireAndFail();

            // And the connection is still usable afterwards.
            Assert.Equal(4, service.Add(2, 2));
        }

        [Fact]
        public void Many_one_way_calls_all_arrive()
        {
            using var host = new RemotingHost();
            var service = Publish(host, "oneway-many.rem");

            for (var i = 0; i < 50; i++) service.FireAndForget("m" + i);

            Assert.True(SpinWait.SpinUntil(() => service.FireAndForgetCount == 50, TimeSpan.FromSeconds(15)),
                $"expected 50 one-way calls to arrive, saw {service.FireAndForgetCount}");
        }

        // ---------------------------------------------------------------- call context

        [Fact]
        public void A_flow_eligible_call_context_entry_crosses_the_wire()
        {
            using var host = new RemotingHost();
            var service = Publish(host, "ctx.rem");

            CallContext.LogicalSetData("tenant", new FlowedValue { Value = "acme" });
            try
            {
                Assert.Equal("acme", service.ReadFlowedContext("tenant"));
            }
            finally
            {
                CallContext.FreeNamedDataSlot("tenant");
            }
        }

        /// <summary>
        /// Only <c>ILogicalThreadAffinative</c> entries travel, matching .NET Framework — otherwise
        /// every ambient value a process happened to set would leak across the boundary.
        /// </summary>
        [Fact]
        public void An_ordinary_call_context_entry_stays_local()
        {
            using var host = new RemotingHost();
            var service = Publish(host, "ctx-local.rem");

            CallContext.LogicalSetData("secret", "not-affinative");
            try
            {
                Assert.Null(service.ReadFlowedContext("secret"));
                Assert.Equal("not-affinative", CallContext.LogicalGetData("secret"));
            }
            finally
            {
                CallContext.FreeNamedDataSlot("secret");
            }
        }

        [Fact]
        public void A_call_context_entry_does_not_linger_on_the_server_between_calls()
        {
            using var host = new RemotingHost();
            var service = Publish(host, "ctx-clean.rem");

            CallContext.LogicalSetData("once", new FlowedValue { Value = "first" });
            Assert.Equal("first", service.ReadFlowedContext("once"));
            CallContext.FreeNamedDataSlot("once");

            // The second call carries nothing, so the server must see nothing.
            Assert.Null(service.ReadFlowedContext("once"));
        }
    }
}
