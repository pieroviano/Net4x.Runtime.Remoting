using System.Reflection;

namespace System.Runtime.Remoting.Proxies
{
    /// <summary>
    /// Implemented by every generated proxy. Lets <see cref="RemotingServices.IsTransparentProxy"/> and
    /// the serializer recognise a proxy without depending on the emitter.
    /// </summary>
    public interface IRemotingProxy
    {
        /// <summary>The reference this proxy stands for.</summary>
        ObjRef ObjRef { get; }

        /// <summary>The interceptor that turns a method call into a message.</summary>
        IRemotingInterceptor Interceptor { get; }
    }

    /// <summary>
    /// Receives every intercepted call from a generated proxy.
    /// </summary>
    /// <remarks>
    /// Synchronous by design: remoting's public API is synchronous, and a proxy that returned a Task and
    /// blocked on it would deadlock under any single-threaded synchronization context.
    /// <paramref name="args"/> is mutated in place to carry <c>ref</c>/<c>out</c> values back out.
    /// </remarks>
    public interface IRemotingInterceptor
    {
        object? Invoke(MethodBase method, object?[] args);
    }

    /// <summary>
    /// Thrown when a type cannot be proxied. Always thrown at proxy-creation time rather than letting a
    /// call silently run against a local object.
    /// </summary>
    [Serializable]
    public class RemotingProxyException : RemotingException
    {
        public RemotingProxyException() { }
        public RemotingProxyException(string? message) : base(message) { }
        public RemotingProxyException(string? message, Exception? inner) : base(message, inner) { }
        protected RemotingProxyException(Serialization.SerializationInfo info, Serialization.StreamingContext context)
            : base(info, context) { }
    }

    /// <summary>How a proxy should treat public members that cannot be intercepted.</summary>
    public enum NonVirtualMemberHandling
    {
        /// <summary>
        /// Refuse to build the proxy, naming every offending member. The default, because the
        /// alternative fails silently.
        /// </summary>
        Reject = 0,

        /// <summary>
        /// Build the proxy anyway. Non-virtual members will execute their base implementation
        /// <b>locally on the client</b>. Only ever correct for members that are pure computation over
        /// already-fetched state.
        /// </summary>
        RunLocally = 1,
    }

    /// <summary>
    /// Opts a type out of the non-virtual member check. Applying this is an explicit, greppable
    /// acknowledgement that some members will not be remoted.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, Inherited = false)]
    public sealed class RemotingProxyOptionsAttribute : Attribute
    {
        public NonVirtualMemberHandling NonVirtualMembers { get; set; } = NonVirtualMemberHandling.Reject;
    }
}
