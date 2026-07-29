using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using Net4x.Runtime.Remoting.Internal;
using Net4x.Runtime.Remoting.Internal.Emit;

namespace System.Runtime.Remoting
{
    /// <summary>
    /// Publishes objects for remote access and turns references back into usable objects.
    /// </summary>
    public static class RemotingServices
    {
        // ---------------------------------------------------------------- marshal

        public static ObjRef Marshal(MarshalByRefObject obj) => Marshal(obj, null, null);

        public static ObjRef Marshal(MarshalByRefObject obj, string? uri) => Marshal(obj, uri, null);

        public static ObjRef Marshal(MarshalByRefObject obj, string? uri, Type? requestedType)
        {
            if (obj == null) throw new ArgumentNullException(nameof(obj));

            // Already remote: marshalling a proxy hands on the original reference rather than
            // publishing the proxy itself, so a reference that makes two hops still points home.
            if (obj is IRemotingProxy proxy) return proxy.ObjRef;

            var objectUri = IdentityTable.PublishInstance(obj, uri);
            var type = requestedType ?? obj.GetType();

            var channelUris = ChannelServices.GetUrlsForObjectUri(objectUri);
            var fullUrl = channelUris.Length > 0
                ? channelUris[0]
                : objectUri;   // no receiver channel registered yet; the uri alone is still resolvable in-process

            return new ObjRef(fullUrl, new RemotingTypeInfo(type), new ChannelInfo(channelUris.Cast<object>().ToArray()));
        }

        // ---------------------------------------------------------------- unmarshal

        public static object Unmarshal(ObjRef objectRef) => Unmarshal(objectRef, fRefine: false);

        public static object Unmarshal(ObjRef objectRef, bool fRefine)
        {
            if (objectRef == null) throw new ArgumentNullException(nameof(objectRef));

            var typeInfo = objectRef.TypeInfo as RemotingTypeInfo
                ?? throw new RemotingException("The reference carries no usable type information.");

            // Prefer the concrete type, but only if it is proxyable; a sealed or non-public server type
            // is legitimate and should resolve to one of its interfaces instead of failing.
            var type = TypeNameHelper.ResolveType(typeInfo.TypeName, throwOnError: false);
            if (type == null || !ProxyFactory.CanProxy(type))
            {
                foreach (var name in typeInfo.InterfaceNames)
                {
                    var candidate = TypeNameHelper.ResolveType(name, throwOnError: false);
                    if (candidate != null && candidate != typeof(IDisposable) && ProxyFactory.CanProxy(candidate))
                    {
                        type = candidate;
                        break;
                    }
                }
            }

            if (type == null || !ProxyFactory.CanProxy(type))
                throw new RemotingException(
                    $"Cannot build a proxy for '{typeInfo.TypeName}': the type is not loadable or not proxyable " +
                    "in this process, and none of its interfaces are either.");

            return CreateProxy(type, objectRef);
        }

        internal static object CreateProxy(Type contract, ObjRef objRef)
            => CreateProxy(contract, objRef, boundConnection: null);

        internal static object CreateProxy(
            Type contract, ObjRef objRef, Net4x.Runtime.Remoting.Internal.Transport.FramedConnection? boundConnection)
        {
            var url = objRef.URI ?? throw new RemotingException("The reference has no URI.");

            // A reference with no scheme names an object on a peer we cannot dial. Bind it to the
            // connection it arrived on; the cache key must then include that connection, because the
            // same bare uri from two different peers is two different objects.
            var cacheKey = boundConnection != null
                ? "conn:" + boundConnection.GetHashCode().ToString("x8") + "/" + url
                : url;

            // Same instance for the same reference: remote reference identity is observable.
            return IdentityTable.GetOrAddProxy(cacheKey, () =>
            {
                var interceptor = new RemotingInterceptor(objRef, boundConnection);
                return ProxyFactory.CreateProxy(contract, interceptor, objRef);
            });
        }

        // ---------------------------------------------------------------- connect / disconnect

        public static object Connect(Type classToProxy, string url) => Connect(classToProxy, url, null);

        public static object Connect(Type classToProxy, string url, object? data)
        {
            if (classToProxy == null) throw new ArgumentNullException(nameof(classToProxy));
            if (string.IsNullOrEmpty(url)) throw new ArgumentNullException(nameof(url));

            var objRef = new ObjRef(url, new RemotingTypeInfo(classToProxy), new ChannelInfo(new object[] { url }))
            {
                // A connect-by-url reference names a remote process we have not talked to yet, so it
                // must never look local — otherwise GetRealObject would short-circuit to a local lookup.
                ProcessId = "remote:" + (RemotingUrl.GetChannelUri(url) ?? url),
            };
            return CreateProxy(classToProxy, objRef);
        }

        public static bool Disconnect(MarshalByRefObject obj)
        {
            if (obj == null) throw new ArgumentNullException(nameof(obj));
            return IdentityTable.RevokeInstance(obj);
        }

        // ---------------------------------------------------------------- queries

        public static bool IsTransparentProxy(object proxy) => proxy is IRemotingProxy;

        public static bool IsObjectOutOfProcess(object tp)
            => tp is IRemotingProxy p && !p.ObjRef.IsFromThisProcess();

        public static bool IsObjectOutOfAppDomain(object tp) => IsObjectOutOfProcess(tp);

        public static ObjRef? GetObjRefForProxy(MarshalByRefObject obj)
            => obj is IRemotingProxy p ? p.ObjRef : null;

        public static string? GetObjectUri(MarshalByRefObject obj)
        {
            if (obj is IRemotingProxy p) return p.ObjRef.URI;
            return IdentityTable.GetMarshalledUri(obj);
        }

        public static void SetObjectUriForMarshal(MarshalByRefObject obj, string uri)
        {
            if (obj == null) throw new ArgumentNullException(nameof(obj));
            if (IdentityTable.GetMarshalledUri(obj) != null)
                throw new RemotingException("The object has already been marshalled and its uri cannot be changed.");
            IdentityTable.PublishInstance(obj, uri);
        }

        public static Type? GetServerTypeForUri(string URI)
        {
            var objectUri = RemotingUrl.GetObjectUri(URI);
            return objectUri != null && IdentityTable.TryGetIdentity(objectUri, out var identity)
                ? identity.ObjectType
                : null;
        }

        public static MethodBase GetMethodBaseFromMethodMessage(IMethodMessage msg)
            => msg == null ? throw new ArgumentNullException(nameof(msg)) : msg.MethodBase;

        public static IMessageSink? GetEnvoyChainForProxy(MarshalByRefObject obj)
            => (obj as IRemotingProxy)?.ObjRef.EnvoyInfo?.EnvoySinks;

        /// <summary>
        /// Executes a message against a local object. Used by server dispatch and available to custom
        /// sinks that want to run a call themselves.
        /// </summary>
        public static IMethodReturnMessage ExecuteMessage(MarshalByRefObject target, IMethodCallMessage reqMsg)
            => Net4x.Runtime.Remoting.Internal.Dispatch.MessageExecutor.Execute(target, reqMsg);

        public static object? GetLifetimeService(MarshalByRefObject obj)
            => Lifetime.LifetimeServices.GetLease(obj);
    }
}
