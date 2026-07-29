namespace System.Runtime.Remoting
{
    /// <summary>
    /// The activation mode of a server-activated (well-known) object.
    /// </summary>
    public enum WellKnownObjectMode
    {
        /// <summary>One instance shared by every caller, created on first use.</summary>
        Singleton = 1,

        /// <summary>A fresh instance per call, discarded when the call returns.</summary>
        SingleCall = 2,
    }

    /// <summary>
    /// Controls how much detail is returned to a client when a server call fails.
    /// </summary>
    public enum CustomErrorsModes
    {
        /// <summary>Full exception detail for every caller.</summary>
        Off = 0,

        /// <summary>Full detail for local callers, sanitised for remote callers.</summary>
        RemoteOnly = 1,

        /// <summary>Sanitised for every caller.</summary>
        On = 2,
    }
}
