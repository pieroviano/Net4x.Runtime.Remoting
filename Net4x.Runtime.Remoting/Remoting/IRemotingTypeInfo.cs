namespace System.Runtime.Remoting
{
    /// <summary>
    /// Describes the type of the object an <see cref="ObjRef"/> refers to.
    /// </summary>
    public interface IRemotingTypeInfo
    {
        /// <summary>The assembly-qualified name of the server object's type.</summary>
        string TypeName { get; set; }

        /// <summary>Whether a proxy shaped for <paramref name="fromType"/> can stand in for this object.</summary>
        bool CanCastTo(Type fromType, object o);
    }

    /// <summary>
    /// Carries the channel-specific data needed to reach the object an <see cref="ObjRef"/> refers to.
    /// </summary>
    public interface IChannelInfo
    {
        /// <summary>The channel data published by each registered receiver channel.</summary>
        object[] ChannelData { get; set; }
    }

    /// <summary>
    /// Carries the envoy sink chain for an <see cref="ObjRef"/>. Envoy sinks are supported as a
    /// pass-through only; see docs/deviations.md.
    /// </summary>
    public interface IEnvoyInfo
    {
        Messaging.IMessageSink? EnvoySinks { get; set; }
    }
}
