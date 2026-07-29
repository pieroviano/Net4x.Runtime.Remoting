namespace System.Runtime.Remoting.Lifetime
{
    /// <summary>The state of a lease over a remoted object's lifetime.</summary>
    public enum LeaseState
    {
        Null = 0,
        Initial = 1,
        Active = 2,
        Renewing = 3,
        Expired = 4,
    }

    /// <summary>Controls how long a published object stays alive without being called.</summary>
    public interface ILease
    {
        TimeSpan CurrentLeaseTime { get; }
        LeaseState CurrentState { get; }
        TimeSpan InitialLeaseTime { get; set; }
        TimeSpan RenewOnCallTime { get; set; }
        TimeSpan SponsorshipTimeout { get; set; }

        void Register(ISponsor obj);
        void Register(ISponsor obj, TimeSpan renewalTime);
        void Unregister(ISponsor obj);
        TimeSpan Renew(TimeSpan renewalTime);
    }

    /// <summary>Asked to extend a lease when it is about to expire.</summary>
    public interface ISponsor
    {
        TimeSpan Renewal(ILease lease);
    }
}
