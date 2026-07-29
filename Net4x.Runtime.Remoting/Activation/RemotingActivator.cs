using System.Reflection;
using System.Runtime.Remoting.Messaging;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting.Activation
{
    /// <summary>
    /// Creates client-activated objects on a remote host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the one API that has no drop-in equivalent.</b> On .NET Framework the CLR itself
    /// routed <c>new Foo()</c> through the activation services when <c>Foo</c> was registered with
    /// <see cref="RemotingConfiguration.RegisterActivatedClientType(Type, string)"/>. No such hook
    /// exists off .NET Framework (spike 0.3), so call sites must change:
    /// </para>
    /// <code>
    /// // before
    /// var session = new Session(userId);
    /// // after
    /// var session = RemotingActivator.CreateInstance&lt;Session&gt;(userId);
    /// </code>
    /// <para>
    /// Analyzer rule NRR002 finds these call sites and offers the rewrite as a code fix.
    /// </para>
    /// </remarks>
    public static class RemotingActivator
    {
        /// <summary>
        /// Creates <typeparamref name="T"/> on the host registered for it via
        /// <see cref="RemotingConfiguration.RegisterActivatedClientType(Type, string)"/>.
        /// </summary>
        public static T CreateInstance<T>(params object?[] args) where T : MarshalByRefObject
            => (T)CreateInstance(typeof(T), args);

        public static object CreateInstance(Type type, params object?[] args)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));

            var entry = RemotingConfiguration.GetActivatedClientEntry(type)
                ?? throw new RemotingException(
                    $"Type '{type.FullName}' is not registered as a client-activated type. Call " +
                    "RemotingConfiguration.RegisterActivatedClientType(type, url) first.");

            return CreateInstanceAt(type, entry.ApplicationUrl, args);
        }

        /// <summary>
        /// Creates <typeparamref name="T"/> on an explicitly named host.
        /// </summary>
        /// <remarks>
        /// Deliberately NOT an overload of <see cref="CreateInstance{T}(object[])"/>. With both present,
        /// <c>CreateInstance&lt;Cart&gt;("owner")</c> binds to the url overload and silently treats a
        /// constructor argument as an endpoint address.
        /// </remarks>
        public static T CreateInstanceAt<T>(string url, params object?[] args) where T : MarshalByRefObject
            => (T)CreateInstanceAt(typeof(T), url, args);

        public static object CreateInstanceAt(Type type, string url, params object?[] args)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            if (string.IsNullOrEmpty(url)) throw new ArgumentNullException(nameof(url));

            var channelUri = RemotingUrl.GetChannelUri(url) ?? url;
            var activatorUrl = RemotingUrl.Combine(channelUri, ActivationService.ActivatorUri);

            // The activation request is itself an ordinary remote call against a well-known service
            // that every receiver channel publishes.
            var activator = (IActivationService)RemotingServices.Connect(typeof(ActivationService), activatorUrl);

            var argTypeNames = new string[args.Length];
            for (var i = 0; i < args.Length; i++)
                argTypeNames[i] = args[i] == null
                    ? typeof(object).AssemblyQualifiedName!
                    : TypeNameHelper.GetAssemblyQualifiedName(args[i]!.GetType());

            var activated = activator.Activate(TypeNameHelper.GetAssemblyQualifiedName(type), argTypeNames, args);

            if (activated == null)
                throw new RemotingException($"The server returned no instance for '{type.FullName}'.");

            if (!type.IsInstanceOfType(activated))
                throw new RemotingException(
                    $"The server activated '{activated.GetType().FullName}', which is not assignable to " +
                    $"'{type.FullName}'.");

            return activated;
        }
    }

    /// <summary>Contract of the built-in activation service.</summary>
    /// <remarks>
    /// Returns <see cref="object"/> rather than <see cref="ObjRef"/> on purpose. <see cref="ObjRef"/>
    /// implements <see cref="System.Runtime.Serialization.IObjectReference"/>, so the deserializer has
    /// already turned it into a proxy by the time the client sees it — a declared return type of
    /// <c>ObjRef</c> could never be satisfied.
    /// </remarks>
    public interface IActivationService
    {
        object Activate(string typeName, string[] argTypeNames, object?[] args);
    }

    /// <summary>
    /// Server-side endpoint that creates client-activated objects. Published automatically under a
    /// reserved uri on every process that registers an activated service type.
    /// </summary>
    public class ActivationService : MarshalByRefObject, IActivationService
    {
        internal const string ActivatorUri = "Net4xRemotingActivationService.rem";

        private static readonly object Sync = new();
        private static bool _published;

        /// <summary>Publishes the activation endpoint once per process.</summary>
        internal static void EnsurePublished()
        {
            if (_published) return;
            lock (Sync)
            {
                if (_published) return;
                RemotingServices.Marshal(new ActivationService(), ActivatorUri, typeof(ActivationService));
                _published = true;
            }
        }

        public virtual object Activate(string typeName, string[] argTypeNames, object?[] args)
        {
            var type = TypeNameHelper.ResolveType(typeName, throwOnError: true)!;

            if (!RemotingConfiguration.IsActivationAllowed(type))
                throw new RemotingException(
                    $"Type '{type.FullName}' is not registered for client activation on this server. Call " +
                    "RemotingConfiguration.RegisterActivatedServiceType first.");

            if (!typeof(MarshalByRefObject).IsAssignableFrom(type))
                throw new RemotingException($"Type '{type.FullName}' does not derive from MarshalByRefObject.");

            var argTypes = new Type[argTypeNames.Length];
            for (var i = 0; i < argTypeNames.Length; i++)
                argTypes[i] = TypeNameHelper.ResolveType(argTypeNames[i], throwOnError: true)!;

            var ctor = type.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public, null, argTypes, null)
                ?? throw new RemotingException(
                    $"Type '{type.FullName}' has no public constructor matching the supplied arguments.");

            var instance = (MarshalByRefObject)ctor.Invoke(args);

            // Each activation gets its own uri, which is what makes the object per-client rather than
            // shared the way a well-known singleton is.
            return RemotingServices.Marshal(instance);
        }
    }
}
