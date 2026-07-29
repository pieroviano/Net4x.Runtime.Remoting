using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace System.Runtime.Remoting.Lifetime
{
    /// <summary>Process-wide lease defaults and the lease table.</summary>
    public static class LifetimeServices
    {
        private static TimeSpan _leaseTime = TimeSpan.FromMinutes(5);
        private static TimeSpan _renewOnCallTime = TimeSpan.FromMinutes(2);
        private static TimeSpan _sponsorshipTimeout = TimeSpan.FromMinutes(2);
        private static TimeSpan _leaseManagerPollTime = TimeSpan.FromSeconds(10);

        public static TimeSpan LeaseTime
        {
            get => _leaseTime;
            set => _leaseTime = value;
        }

        public static TimeSpan RenewOnCallTime
        {
            get => _renewOnCallTime;
            set => _renewOnCallTime = value;
        }

        public static TimeSpan SponsorshipTimeout
        {
            get => _sponsorshipTimeout;
            set => _sponsorshipTimeout = value;
        }

        public static TimeSpan LeaseManagerPollTime
        {
            get => _leaseManagerPollTime;
            set { _leaseManagerPollTime = value; LeaseManager.Reschedule(); }
        }

        private static readonly ConditionalWeakTable<MarshalByRefObject, ILease> Leases = new();

        /// <summary>
        /// The lease for an object, created on first use.
        /// </summary>
        /// <remarks>
        /// Spike 0.4 confirmed that <c>MarshalByRefObject.InitializeLifetimeService</c> throws
        /// <see cref="PlatformNotSupportedException"/> off .NET Framework, including when an override
        /// calls <c>base.InitializeLifetimeService()</c>. We therefore call the object's override
        /// ourselves and tolerate that exception, falling back to the configured defaults — so a class
        /// that returns its own lease is honoured, and one that defers to base still works.
        /// </remarks>
        public static ILease GetLease(MarshalByRefObject obj)
        {
            if (obj == null) throw new ArgumentNullException(nameof(obj));
            if (Leases.TryGetValue(obj, out var existing)) return existing;

            ILease lease;
            try
            {
                lease = obj.InitializeLifetimeService() as ILease ?? new Lease();
            }
            catch (PlatformNotSupportedException)
            {
                lease = new Lease();
            }
            catch (NotSupportedException)
            {
                lease = new Lease();
            }

#if NET8_0_OR_GREATER
            Leases.AddOrUpdate(obj, lease);
#else
            Leases.Remove(obj);
            Leases.Add(obj, lease);
#endif
            LeaseManager.Track(obj, lease);
            return lease;
        }

        internal static ILease? PeekLease(MarshalByRefObject obj)
            => Leases.TryGetValue(obj, out var lease) ? lease : null;
    }

    /// <summary>Default <see cref="ILease"/>.</summary>
    public sealed class Lease : ILease
    {
        private readonly object _sync = new();
        private readonly Dictionary<ISponsor, TimeSpan> _sponsors = new();
        private DateTime _expiry;
        private LeaseState _state = LeaseState.Initial;

        public Lease()
        {
            InitialLeaseTime = LifetimeServices.LeaseTime;
            RenewOnCallTime = LifetimeServices.RenewOnCallTime;
            SponsorshipTimeout = LifetimeServices.SponsorshipTimeout;
            _expiry = DateTime.UtcNow + InitialLeaseTime;
        }

        public TimeSpan InitialLeaseTime { get; set; }
        public TimeSpan RenewOnCallTime { get; set; }
        public TimeSpan SponsorshipTimeout { get; set; }

        public TimeSpan CurrentLeaseTime
        {
            get
            {
                lock (_sync)
                {
                    var remaining = _expiry - DateTime.UtcNow;
                    return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
                }
            }
        }

        public LeaseState CurrentState
        {
            get
            {
                lock (_sync)
                {
                    if (_state == LeaseState.Expired) return _state;
                    // An infinite lease never expires; TimeSpan.Zero means "no expiry" as on .NET Framework.
                    if (InitialLeaseTime == TimeSpan.Zero) return LeaseState.Active;
                    return DateTime.UtcNow >= _expiry ? LeaseState.Expired : LeaseState.Active;
                }
            }
        }

        public TimeSpan Renew(TimeSpan renewalTime)
        {
            lock (_sync)
            {
                var candidate = DateTime.UtcNow + renewalTime;
                if (candidate > _expiry) _expiry = candidate;
                if (_state != LeaseState.Expired) _state = LeaseState.Active;
                return _expiry - DateTime.UtcNow;
            }
        }

        /// <summary>Called on every dispatched call, implementing RenewOnCallTime.</summary>
        internal void RenewOnCall()
        {
            if (RenewOnCallTime > TimeSpan.Zero) Renew(RenewOnCallTime);
        }

        internal bool IsInfinite => InitialLeaseTime == TimeSpan.Zero;

        public void Register(ISponsor obj) => Register(obj, TimeSpan.Zero);

        public void Register(ISponsor obj, TimeSpan renewalTime)
        {
            if (obj == null) throw new ArgumentNullException(nameof(obj));
            lock (_sync) _sponsors[obj] = renewalTime;
            if (renewalTime > TimeSpan.Zero) Renew(renewalTime);
        }

        public void Unregister(ISponsor obj)
        {
            if (obj == null) return;
            lock (_sync) _sponsors.Remove(obj);
        }

        internal ISponsor[] Sponsors
        {
            get { lock (_sync) { var a = new ISponsor[_sponsors.Count]; _sponsors.Keys.CopyTo(a, 0); return a; } }
        }

        internal void MarkExpired()
        {
            lock (_sync) _state = LeaseState.Expired;
        }
    }

    /// <summary>
    /// A client-side sponsor that keeps remote objects alive for as long as the client cares about
    /// them. It is itself a <see cref="MarshalByRefObject"/>, so the server calls back into it over the
    /// existing connection.
    /// </summary>
    public class ClientSponsor : MarshalByRefObject, ISponsor
    {
        private readonly Dictionary<MarshalByRefObject, ILease> _registered = new();
        private readonly object _sync = new();

        public ClientSponsor() => RenewalTime = TimeSpan.FromMinutes(2);

        public ClientSponsor(TimeSpan renewalTime) => RenewalTime = renewalTime;

        public TimeSpan RenewalTime { get; set; }

        public bool Register(MarshalByRefObject obj)
        {
            if (obj == null) return false;
            var lease = RemotingServices.GetLifetimeService(obj) as ILease;
            if (lease == null) return false;
            lease.Register(this);
            lock (_sync) _registered[obj] = lease;
            return true;
        }

        public void Unregister(MarshalByRefObject obj)
        {
            if (obj == null) return;
            ILease? lease;
            lock (_sync)
            {
                if (!_registered.TryGetValue(obj, out lease)) return;
                _registered.Remove(obj);
            }
            lease.Unregister(this);
        }

        public TimeSpan Renewal(ILease lease) => RenewalTime;

        public void Close()
        {
            KeyValuePair<MarshalByRefObject, ILease>[] snapshot;
            lock (_sync)
            {
                snapshot = new KeyValuePair<MarshalByRefObject, ILease>[_registered.Count];
                ((ICollection<KeyValuePair<MarshalByRefObject, ILease>>)_registered).CopyTo(snapshot, 0);
                _registered.Clear();
            }
            foreach (var kv in snapshot) kv.Value.Unregister(this);
        }
    }
}
