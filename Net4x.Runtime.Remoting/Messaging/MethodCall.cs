using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting.Messaging
{
    /// <summary>A method call travelling from client to server.</summary>
    [Serializable]
    public class MethodCall : IMethodCallMessage, ISerializable
    {
        private string _uri = string.Empty;
        private string _methodName = string.Empty;
        private string _typeName = string.Empty;
        private string[] _methodSignature = Array.Empty<string>();
        private string[]? _genericArguments;
        private object?[] _args = Array.Empty<object?>();
        private LogicalCallContext _callContext = new();
        private MethodBase? _methodBase;
        private Hashtable? _properties;

        public MethodCall() { }

        protected MethodCall(SerializationInfo info, StreamingContext context)
        {
            _uri = info.GetString("__Uri") ?? string.Empty;
            _methodName = info.GetString("__MethodName") ?? string.Empty;
            _typeName = info.GetString("__TypeName") ?? string.Empty;
            _methodSignature = (string[]?)info.GetValue("__MethodSignature", typeof(string[])) ?? Array.Empty<string>();
            _genericArguments = (string[]?)info.GetValue("__GenericArguments", typeof(string[]));
            _args = (object?[]?)info.GetValue("__Args", typeof(object[])) ?? Array.Empty<object?>();
            _callContext = (LogicalCallContext?)info.GetValue("__CallContext", typeof(LogicalCallContext)) ?? new LogicalCallContext();
        }

        internal MethodCall(string uri, MethodBase method, object?[] args, LogicalCallContext callContext)
        {
            _uri = uri;
            _methodBase = method;
            _methodName = method.Name;
            _typeName = TypeNameHelper.GetAssemblyQualifiedName(method.DeclaringType!);
            _methodSignature = method.GetParameters()
                                     .Select(p => TypeNameHelper.GetAssemblyQualifiedName(
                                         p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType))
                                     .ToArray();
            if (method is MethodInfo mi && mi.IsGenericMethod)
                _genericArguments = mi.GetGenericArguments().Select(TypeNameHelper.GetAssemblyQualifiedName).ToArray();
            _args = args;
            _callContext = callContext;
        }

        public string Uri { get => _uri; set => _uri = value; }
        public string MethodName => _methodName;
        public string TypeName => _typeName;
        public object? MethodSignature => _methodSignature;
        public int ArgCount => _args.Length;
        public object?[] Args => _args;
        public bool HasVarArgs => false;
        public LogicalCallContext LogicalCallContext => _callContext;

        /// <summary>Assembly-qualified names of the generic type arguments, or null for a non-generic method.</summary>
        internal string[]? GenericArguments => _genericArguments;

        /// <summary>Parameter type names, in declaration order. Used for overload resolution.</summary>
        internal string[] ParameterTypeNames => _methodSignature;

        public IDictionary Properties => _properties ??= new Hashtable();

        /// <summary>
        /// Resolves the target method on the server. Overload resolution uses the full parameter type
        /// list, never the name alone — matching by name silently picks the wrong overload.
        /// </summary>
        public MethodBase MethodBase
        {
            get
            {
                if (_methodBase != null) return _methodBase;

                var type = ResolveWireType(_typeName);

                // The contract a call names has to be one a proxy could have been built for, and
                // ProxyFactory refuses anything non-public. Without this check a caller can name an
                // internal interface the server type happens to implement and reach its members —
                // which no client could have called, because no client can see the interface.
                if (!type.IsPublic && !type.IsNestedPublic)
                    throw new RemotingException(
                        $"'{type.FullName}' is not public, so it cannot be a remoting contract: no proxy " +
                        "could have been built for it, and a call naming it did not come from one.");

                var paramTypes = new Type[_methodSignature.Length];
                for (var i = 0; i < _methodSignature.Length; i++)
                    paramTypes[i] = ResolveWireType(_methodSignature[i]);

                var resolved = ResolveMethod(type, _methodName, paramTypes, _genericArguments);
                _methodBase = resolved ?? throw new RemotingException(
                    $"Method '{_methodName}' with the requested signature was not found on type '{type.FullName}'.");
                return _methodBase;
            }
        }

        /// <summary>
        /// Resolves a type named on an incoming message.
        /// </summary>
        /// <remarks>
        /// <para>
        /// These names arrive with the message and would otherwise reach
        /// <see cref="Type.GetType(string)"/>, which loads assemblies by name — letting a caller have
        /// any assembly on the server's probing path loaded, and its module initializer run, before
        /// dispatch begins. Resolution is therefore restricted to assemblies already loaded. That costs
        /// nothing legitimate: for the server to hold an object satisfying this contract, the contract's
        /// assembly is loaded by definition.
        /// </para>
        /// <para>
        /// The deny list applies, so a message cannot name a known code-execution vector as a parameter
        /// type. The <see cref="Channels.TypeFilterLevel"/> allow list deliberately does not: a
        /// signature type is looked up, never constructed, and applying it here would reject a perfectly
        /// ordinary contract whose assembly happens not to be registered. Values still pass through the
        /// configured level when the serializer reconstructs them.
        /// </para>
        /// <para>
        /// Delegates are permitted for the same reason: naming a delegate type in a signature is not
        /// reconstructing a delegate instance, and a contract may legitimately take one — DoCallBack
        /// does.
        /// </para>
        /// </remarks>
        private static Type ResolveWireType(string name)
        {
            var type = TypeNameHelper.ResolveType(name, throwOnError: true, allowAssemblyLoad: false)!;
            Net4x.Runtime.Remoting.Internal.Serialization.TypeFilter.Validate(
                type, Channels.TypeFilterLevel.Full, allowDelegate: true);
            return type;
        }

        /// <summary>
        /// Finds the method a received message names.
        /// </summary>
        /// <remarks>
        /// Public instance members only. The message names a method and a parameter list, and nothing
        /// downstream re-checks that the member was part of the published contract — so searching
        /// non-public or static members would let a caller invoke a server type's private helpers, which
        /// .NET Framework remoting never did. Explicit interface implementations are still reachable:
        /// they are found through the interface, and invoking an interface MethodInfo dispatches to
        /// them.
        /// </remarks>
        internal static MethodBase? ResolveMethod(Type type, string name, Type[] paramTypes, string[]? genericArgNames)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

            foreach (var candidate in EnumerateMethods(type, name, flags))
            {
                var m = candidate;

                if (genericArgNames != null)
                {
                    if (!m.IsGenericMethodDefinition) continue;
                    var genericArgs = new Type[genericArgNames.Length];
                    for (var i = 0; i < genericArgNames.Length; i++)
                        genericArgs[i] = ResolveWireType(genericArgNames[i]);
                    if (m.GetGenericArguments().Length != genericArgs.Length) continue;
                    m = m.MakeGenericMethod(genericArgs);
                }
                else if (m.IsGenericMethodDefinition)
                {
                    continue;
                }

                var ps = m.GetParameters();
                if (ps.Length != paramTypes.Length) continue;

                var match = true;
                for (var i = 0; i < ps.Length; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (pt.IsByRef) pt = pt.GetElementType()!;
                    if (pt != paramTypes[i]) { match = false; break; }
                }
                if (match) return m;
            }
            return null;
        }

        private static IEnumerable<MethodInfo> EnumerateMethods(Type type, string name, BindingFlags flags)
        {
            foreach (var m in type.GetMethods(flags))
                if (string.Equals(m.Name, name, StringComparison.Ordinal))
                    yield return m;

            // Interface contracts: the server type implements the interface, but the call may name the
            // interface's declaring type. Walk implemented interfaces as a fallback — this is also what
            // keeps an explicit implementation reachable, since that is private on the class.
            //
            // Public interfaces only. A non-public one cannot be a remoting contract in the first place
            // (ProxyFactory refuses to proxy it), so reaching its members here would expose something
            // no client could legitimately have called.
            foreach (var iface in type.GetInterfaces())
            {
                if (!iface.IsPublic && !iface.IsNestedPublic) continue;
                foreach (var m in iface.GetMethods())
                    if (string.Equals(m.Name, name, StringComparison.Ordinal))
                        yield return m;
            }
        }

        public string GetArgName(int index)
        {
            var ps = _methodBase?.GetParameters();
            return ps != null && index < ps.Length ? ps[index].Name ?? $"arg{index}" : $"arg{index}";
        }

        public object? GetArg(int argNum) => _args[argNum];

        public int InArgCount => InArgs.Length;

        public object?[] InArgs
        {
            get
            {
                var ps = _methodBase?.GetParameters();
                if (ps == null) return _args;
                var list = new List<object?>(ps.Length);
                for (var i = 0; i < ps.Length && i < _args.Length; i++)
                    if (!ps[i].IsOut) list.Add(_args[i]);
                return list.ToArray();
            }
        }

        public string GetInArgName(int index) => GetArgName(index);
        public object? GetInArg(int argNum) => InArgs[argNum];

        public virtual void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            info.AddValue("__Uri", _uri);
            info.AddValue("__MethodName", _methodName);
            info.AddValue("__TypeName", _typeName);
            info.AddValue("__MethodSignature", _methodSignature, typeof(string[]));
            info.AddValue("__GenericArguments", _genericArguments, typeof(string[]));
            info.AddValue("__Args", _args, typeof(object[]));
            info.AddValue("__CallContext", _callContext, typeof(LogicalCallContext));
        }
    }
}
