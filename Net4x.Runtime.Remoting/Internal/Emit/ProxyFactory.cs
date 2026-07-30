using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Proxies;
using System.Text;
using Net4x.Runtime.Remoting.Internal.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Emit
{
    /// <summary>
    /// Emits proxy types at runtime. For a class contract the proxy is a sealed subclass; for an
    /// interface contract it derives from <see cref="MarshalByRefObject"/> and implements the interface.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The central limitation, confirmed empirically in docs/spikes/M0-results.md: a subclass proxy can
    /// only intercept members that are <c>virtual</c> and not <c>final</c>. A member that is not
    /// overridable runs its base implementation on the caller's side, silently returning wrong results,
    /// and there is no way to emit a guard for it —
    /// <see cref="TypeBuilder.DefineMethodOverride"/> against a non-virtual method fails at type
    /// creation with <c>TypeLoadException</c>, and a <c>new</c> member is never reached through a
    /// base-typed reference.
    /// </para>
    /// <para>
    /// Three defences follow from that:
    /// </para>
    /// <list type="number">
    /// <item>Non-overridable members cause <see cref="RemotingProxyException"/> at creation time,
    /// naming every offender, unless the type opts out with
    /// <see cref="RemotingProxyOptionsAttribute"/>.</item>
    /// <item>Interface slots are re-implemented even when the class implements them non-virtually, so
    /// calls through an interface-typed reference are always intercepted.</item>
    /// <item>Members that CAN be overridden but cannot be remoted (an unserializable signature) get an
    /// emitted body that throws <see cref="InvalidOperationException"/> — a guard, not a silent local
    /// call.</item>
    /// </list>
    /// </remarks>
    internal static class ProxyFactory
    {
        private sealed record ProxyKey(Type Contract, string Interfaces);

        private static readonly ConcurrentDictionary<ProxyKey, Lazy<ProxyType>> Cache = new();

        private static readonly Lazy<ModuleBuilder> Module = new(() =>
        {
            var name = new AssemblyName("Net4x.Runtime.Remoting.DynamicProxies");
            var asm = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run);
            return asm.DefineDynamicModule("Main");
        }, isThreadSafe: true);

        private static int _typeCounter;

        /// <summary>One member the proxy will implement.</summary>
        private sealed class Target
        {
            /// <summary>The method to override, and the one whose identity travels to the server.</summary>
            public MethodInfo Declaration = null!;

            /// <summary>Set when this member cannot be remoted; the emitted body throws this message.</summary>
            public string? RejectionMessage;
        }

        private sealed class ProxyType
        {
            public Type Type = null!;
            public MethodBase[] Methods = null!;
            public ConstructorInfo? Ctor;
            public FieldInfo InterceptorField = null!;
            public FieldInfo ObjRefField = null!;
        }

        public static object CreateProxy(Type contract, IRemotingInterceptor interceptor, ObjRef objRef)
        {
            if (contract == null) throw new ArgumentNullException(nameof(contract));
            if (interceptor == null) throw new ArgumentNullException(nameof(interceptor));

            var built = GetOrBuild(contract);

            object instance;
            if (built.Ctor != null)
            {
                instance = built.Ctor.Invoke(new object[] { interceptor, objRef });
            }
            else
            {
                // No usable base constructor: create without running one and inject the fields. The
                // alternative would be to demand a parameterless constructor on every remotable class,
                // which a lot of legacy code does not have.
                instance = ObjectFactory.CreateUninitialized(built.Type);
                built.InterceptorField.SetValue(instance, interceptor);
                built.ObjRefField.SetValue(instance, objRef);
            }
            return instance;
        }

        public static bool IsProxyType(Type type) => typeof(IRemotingProxy).IsAssignableFrom(type);

        /// <summary>
        /// Whether a proxy could be shaped for this contract at all.
        /// </summary>
        /// <remarks>
        /// Used when choosing what an incoming reference should be proxied as. A server type that is
        /// sealed or non-public cannot be subclassed, but one of its interfaces usually can be
        /// implemented — and an interface proxy is the better answer anyway, since interface slots are
        /// always intercepted. Cheap structural checks only: this must not throw.
        /// </remarks>
        public static bool CanProxy(Type contract)
        {
            if (contract == null) return false;
            if (contract == typeof(object) || contract == typeof(MarshalByRefObject)) return false;
            if (!contract.IsPublic && !contract.IsNestedPublic) return false;
            if (contract.IsInterface) return true;
            if (contract.IsSealed) return false;
            return typeof(MarshalByRefObject).IsAssignableFrom(contract);
        }

        private static ProxyType GetOrBuild(Type contract)
        {
            var interfaces = contract.IsInterface
                ? new[] { contract }.Concat(contract.GetInterfaces()).Distinct().ToArray()
                : Array.Empty<Type>();

            var key = new ProxyKey(contract,
                string.Join(";", interfaces.Select(i => i.FullName).OrderBy(x => x, StringComparer.Ordinal)));
            // Lazy: GetOrAdd may run its factory more than once under contention, and every extra run
            // emits a dynamic type that can never be unloaded.
            try
            {
                return Cache.GetOrAdd(key, _ => new Lazy<ProxyType>(() => Build(contract, interfaces))).Value;
            }
            catch (RemotingProxyException cached)
            {
                // Lazy caches the failure as well as the value, which is what we want — an un-proxyable
                // contract stays un-proxyable without re-emitting a type per attempt. But every later
                // caller would otherwise receive the first attempt's exception object, carrying a stack
                // from a call they did not make. Rethrow so the stack belongs to this caller, keeping
                // the original as the inner exception.
                throw new RemotingProxyException(cached.Message, cached);
            }
        }

        // ------------------------------------------------------------------ build

        private static ProxyType Build(Type contract, Type[] interfaces)
        {
            Validate(contract);

            var baseType = contract.IsInterface ? typeof(MarshalByRefObject) : contract;
            var targets = CollectTargets(contract, interfaces);

            if (targets.Count == 0)
                throw new RemotingProxyException(
                    $"No member of '{contract.FullName}' can be remoted. A remotable contract needs either " +
                    "overridable members or an interface.");

            var tb = Module.Value.DefineType(
                $"Proxy_{SanitizeName(contract)}_{System.Threading.Interlocked.Increment(ref _typeCounter)}",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                baseType);

            foreach (var i in interfaces) tb.AddInterfaceImplementation(i);
            tb.AddInterfaceImplementation(typeof(IRemotingProxy));

            var interceptorField = tb.DefineField("__interceptor", typeof(IRemotingInterceptor), FieldAttributes.Private);
            var objRefField = tb.DefineField("__objRef", typeof(ObjRef), FieldAttributes.Private);
            var methodsField = tb.DefineField("__methods", typeof(MethodBase[]),
                FieldAttributes.Public | FieldAttributes.Static);

            var hasCtor = EmitConstructor(tb, baseType, interceptorField, objRefField);
            EmitProxyInterface(tb, interceptorField, objRefField);

            for (var i = 0; i < targets.Count; i++)
                EmitMethod(tb, targets[i], i, interceptorField, methodsField);

            var type = tb.CreateTypeInfo()!.AsType();

            var result = new ProxyType
            {
                Type = type,
                Methods = targets.Select(t => (MethodBase)t.Declaration).ToArray(),
                InterceptorField = type.GetField("__interceptor", BindingFlags.Instance | BindingFlags.NonPublic)!,
                ObjRefField = type.GetField("__objRef", BindingFlags.Instance | BindingFlags.NonPublic)!,
            };
            type.GetField("__methods", BindingFlags.Static | BindingFlags.Public)!.SetValue(null, result.Methods);

            if (hasCtor)
                result.Ctor = type.GetConstructor(new[] { typeof(IRemotingInterceptor), typeof(ObjRef) });

            return result;
        }

        /// <summary>A member is interceptable only if we can override it.</summary>
        private static bool IsOverridable(MethodInfo m) => m.IsVirtual && !m.IsFinal;

        private static void Validate(Type contract)
        {
            if (contract.IsSealed && !contract.IsInterface)
                throw new RemotingProxyException(
                    $"'{contract.FullName}' is sealed and cannot be proxied. Remove 'sealed', or expose the " +
                    "contract as an interface.");

            if (!contract.IsPublic && !contract.IsNestedPublic)
                throw new RemotingProxyException(
                    $"'{contract.FullName}' is not public. A dynamic assembly cannot subclass or implement a " +
                    "non-public type, so it cannot be proxied. Make the type public, or use a public interface.");

            if (!contract.IsInterface && !typeof(MarshalByRefObject).IsAssignableFrom(contract))
                throw new RemotingProxyException(
                    $"'{contract.FullName}' does not derive from MarshalByRefObject, so it cannot be used as a " +
                    "remote contract.");

            if (contract.IsInterface) return;

            var handling = contract.GetCustomAttribute<RemotingProxyOptionsAttribute>()?.NonVirtualMembers
                           ?? NonVirtualMemberHandling.Reject;
            if (handling == NonVirtualMemberHandling.RunLocally) return;

            var offenders = FindNonInterceptableMembers(contract);
            if (offenders.Count == 0) return;

            var sb = new StringBuilder();
            sb.AppendLine($"'{contract.FullName}' cannot be proxied safely. These public members cannot be")
              .AppendLine("overridden, so a generated proxy would run them LOCALLY on the caller instead of on")
              .AppendLine("the server — silently returning wrong results:");
            foreach (var m in offenders) sb.Append("  - ").AppendLine(Describe(m));
            sb.AppendLine()
              .AppendLine("A throwing stub cannot be emitted for them either: the CLR rejects an override of a")
              .AppendLine("non-virtual method, and a 'new' member is not reached through a base-typed reference.")
              .AppendLine()
              .AppendLine("Fix by one of:")
              .AppendLine("  1. Mark the members 'virtual' (recommended for an existing class contract).")
              .AppendLine("  2. Expose the contract as an interface and remote the interface instead. Interface")
              .AppendLine("     slots are always intercepted, even when the class implements them non-virtually.")
              .AppendLine("  3. If these members are pure local computation over already-fetched state, opt out")
              .AppendLine("     with [RemotingProxyOptions(NonVirtualMembers = NonVirtualMemberHandling.RunLocally)].");
            throw new RemotingProxyException(sb.ToString());
        }

        private static List<MethodInfo> FindNonInterceptableMembers(Type contract)
        {
            var result = new List<MethodInfo>();
            foreach (var m in contract.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.DeclaringType == typeof(object) || m.DeclaringType == typeof(MarshalByRefObject)) continue;
                // Sealed overrides and implicit interface implementations are virtual-but-final, which
                // is just as un-interceptable as non-virtual. Checking IsVirtual alone would miss them.
                if (IsOverridable(m)) continue;
                result.Add(m);
            }
            return result;
        }

        private static string Describe(MethodInfo m)
        {
            var reason = m.IsVirtual && m.IsFinal ? " (sealed or an implicit interface implementation)" : " (not virtual)";
            return $"{m.ReturnType.Name} {m.Name}(" +
                   string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")" + reason;
        }

        /// <summary>The members the proxy will implement.</summary>
        private static List<Target> CollectTargets(Type contract, Type[] interfaces)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var targets = new List<Target>();

            void Add(MethodInfo m)
            {
                if (m.DeclaringType == typeof(object) || m.DeclaringType == typeof(MarshalByRefObject)) return;
                if (m.IsStatic) return;
                if (!m.DeclaringType!.IsInterface && !IsOverridable(m)) return;
                if (!m.IsPublic && !m.IsFamily && !m.IsFamilyOrAssembly && !m.DeclaringType.IsInterface) return;
                if (!seen.Add(Signature(m))) return;

                targets.Add(new Target { Declaration = m, RejectionMessage = WhyNotRemotable(m) });
            }

            if (contract.IsInterface)
            {
                foreach (var i in interfaces)
                    foreach (var m in i.GetMethods())
                        Add(m);
                return targets;
            }

            foreach (var m in contract.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Add(m);

            // Re-implement interface slots the class satisfies with a non-overridable method. Overriding
            // the class member is impossible there, but the interface slot is ours to fill — so a call
            // through an interface-typed reference is still intercepted.
            foreach (var iface in contract.GetInterfaces())
            {
                if (iface == typeof(IRemotingProxy)) continue;

                InterfaceMapping map;
                try { map = contract.GetInterfaceMap(iface); }
                catch (ArgumentException) { continue; }

                for (var i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    var implementation = map.TargetMethods[i];
                    if (IsOverridable(implementation)) continue;   // already covered by overriding the class member

                    var interfaceMethod = map.InterfaceMethods[i];
                    if (!seen.Add("iface:" + Signature(interfaceMethod))) continue;

                    targets.Add(new Target
                    {
                        Declaration = interfaceMethod,
                        RejectionMessage = WhyNotRemotable(interfaceMethod),
                    });
                }
            }

            return targets;
        }

        /// <summary>
        /// Null when the member can be remoted; otherwise the message its emitted body will throw.
        /// </summary>
        private static string? WhyNotRemotable(MethodInfo m)
        {
            var returnType = m.ReturnType;
            if (returnType != typeof(void) && !RemotingBinaryFormatter.CanSerialize(returnType))
                return $"Cannot remote '{m.DeclaringType?.Name}.{m.Name}': its return type " +
                       $"'{returnType.FullName}' cannot cross a remoting boundary. Mark it [Serializable], " +
                       "implement ISerializable, derive from MarshalByRefObject, or register a surrogate.";

            foreach (var p in m.GetParameters())
            {
                var pt = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
                if (!RemotingBinaryFormatter.CanSerialize(pt))
                    return $"Cannot remote '{m.DeclaringType?.Name}.{m.Name}': parameter '{p.Name}' of type " +
                           $"'{pt.FullName}' cannot cross a remoting boundary. Mark it [Serializable], " +
                           "implement ISerializable, derive from MarshalByRefObject, or register a surrogate.";
            }

            return null;
        }

        private static string Signature(MethodInfo m)
            => m.Name + "|" + m.GetGenericArguments().Length + "|" +
               string.Join(",", m.GetParameters().Select(p => p.ParameterType.ToString()));

        private static string SanitizeName(Type t)
        {
            var name = t.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            var sb = new StringBuilder(name.Length);
            foreach (var c in name) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }

        // ------------------------------------------------------------------ emit

        private static bool EmitConstructor(TypeBuilder tb, Type baseType, FieldBuilder interceptorField, FieldBuilder objRefField)
        {
            var baseCtor = baseType.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);

            if (baseCtor == null || baseCtor.IsPrivate) return false;

            var ctor = tb.DefineConstructor(
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                CallingConventions.Standard,
                new[] { typeof(IRemotingInterceptor), typeof(ObjRef) });

            var il = ctor.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, baseCtor);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, interceptorField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, objRefField);
            il.Emit(OpCodes.Ret);
            return true;
        }

        /// <summary>
        /// Implements IRemotingProxy explicitly, so a contract that declares its own <c>ObjRef</c> or
        /// <c>Interceptor</c> member does not collide with ours.
        /// </summary>
        private static void EmitProxyInterface(TypeBuilder tb, FieldBuilder interceptorField, FieldBuilder objRefField)
        {
            EmitGetter(tb, typeof(IRemotingProxy).GetProperty(nameof(IRemotingProxy.ObjRef))!.GetMethod!, objRefField);
            EmitGetter(tb, typeof(IRemotingProxy).GetProperty(nameof(IRemotingProxy.Interceptor))!.GetMethod!, interceptorField);
        }

        private static void EmitGetter(TypeBuilder tb, MethodInfo ifaceGetter, FieldBuilder field)
        {
            var mb = tb.DefineMethod(
                ifaceGetter.DeclaringType!.FullName + "." + ifaceGetter.Name,
                MethodAttributes.Private | MethodAttributes.Final | MethodAttributes.Virtual |
                MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.SpecialName,
                ifaceGetter.ReturnType, Type.EmptyTypes);

            var il = mb.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(mb, ifaceGetter);
        }

        private static readonly MethodInfo GetTypeFromHandle =
            typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), new[] { typeof(RuntimeTypeHandle) })!;

        private static readonly MethodInfo CloseGenericMethod =
            typeof(ProxyRuntime).GetMethod(nameof(ProxyRuntime.CloseGenericMethod))!;

        private static readonly ConstructorInfo InvalidOperationCtor =
            typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) })!;

        private static void EmitMethod(TypeBuilder tb, Target target, int index,
                                       FieldBuilder interceptorField, FieldBuilder methodsField)
        {
            var declaration = target.Declaration;
            var parameters = declaration.GetParameters();
            var paramTypes = parameters.Select(p => p.ParameterType).ToArray();

            var onInterface = declaration.DeclaringType!.IsInterface;
            var attrs = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig;
            if (onInterface) attrs |= MethodAttributes.NewSlot | MethodAttributes.Final;
            if (declaration.IsSpecialName) attrs |= MethodAttributes.SpecialName;

            var name = declaration.Name;
            var mb = tb.DefineMethod(name, attrs, declaration.CallingConvention, declaration.ReturnType, paramTypes);

            GenericTypeParameterBuilder[]? genericParameters = null;
            if (declaration.IsGenericMethodDefinition)
            {
                var sourceArgs = declaration.GetGenericArguments();
                genericParameters = mb.DefineGenericParameters(sourceArgs.Select(a => a.Name).ToArray());

                var map = new Dictionary<Type, Type>();
                for (var i = 0; i < sourceArgs.Length; i++) map[sourceArgs[i]] = genericParameters[i];

                paramTypes = paramTypes.Select(t => Substitute(t, map)).ToArray();
                mb.SetParameters(paramTypes);
                mb.SetReturnType(Substitute(declaration.ReturnType, map));
            }

            var il = mb.GetILGenerator();

            // A member that cannot be remoted gets a guard instead of a call. This is only reachable
            // for overridable members; a non-virtual one is rejected in Validate.
            if (target.RejectionMessage != null)
            {
                il.Emit(OpCodes.Ldstr, target.RejectionMessage);
                il.Emit(OpCodes.Newobj, InvalidOperationCtor);
                il.Emit(OpCodes.Throw);
                tb.DefineMethodOverride(mb, declaration);
                return;
            }

            var returnType = mb.ReturnType;
            var argsLocal = il.DeclareLocal(typeof(object[]));
            var resultLocal = il.DeclareLocal(typeof(object));

            il.Emit(OpCodes.Ldc_I4, parameters.Length);
            il.Emit(OpCodes.Newarr, typeof(object));
            il.Emit(OpCodes.Stloc, argsLocal);

            for (var i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                var pt = paramTypes[i];

                il.Emit(OpCodes.Ldloc, argsLocal);
                il.Emit(OpCodes.Ldc_I4, i);

                if (pt.IsByRef)
                {
                    var elem = pt.GetElementType()!;
                    if (p.IsOut)
                    {
                        // An out parameter carries no incoming value; reading it would be undefined.
                        il.Emit(OpCodes.Ldnull);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg, i + 1);
                        il.Emit(OpCodes.Ldobj, elem);
                        il.Emit(OpCodes.Box, elem);
                    }
                }
                else
                {
                    il.Emit(OpCodes.Ldarg, i + 1);
                    il.Emit(OpCodes.Box, pt);      // a no-op for reference types, correct for generic parameters
                }

                il.Emit(OpCodes.Stelem_Ref);
            }

            // this.__interceptor
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, interceptorField);

            // __methods[index]
            il.Emit(OpCodes.Ldsfld, methodsField);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);

            if (genericParameters != null)
            {
                // The method table holds the open definition. Close it over the type arguments this
                // call actually used, otherwise the server receives an unbound T whose parameter types
                // have no resolvable names.
                il.Emit(OpCodes.Ldc_I4, genericParameters.Length);
                il.Emit(OpCodes.Newarr, typeof(Type));
                for (var i = 0; i < genericParameters.Length; i++)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldc_I4, i);
                    il.Emit(OpCodes.Ldtoken, genericParameters[i]);
                    il.Emit(OpCodes.Call, GetTypeFromHandle);
                    il.Emit(OpCodes.Stelem_Ref);
                }
                il.Emit(OpCodes.Call, CloseGenericMethod);
            }

            il.Emit(OpCodes.Ldloc, argsLocal);
            il.Emit(OpCodes.Callvirt, typeof(IRemotingInterceptor).GetMethod(nameof(IRemotingInterceptor.Invoke))!);
            il.Emit(OpCodes.Stloc, resultLocal);

            for (var i = 0; i < parameters.Length; i++)
            {
                var pt = paramTypes[i];
                if (!pt.IsByRef) continue;
                var elem = pt.GetElementType()!;

                il.Emit(OpCodes.Ldarg, i + 1);
                il.Emit(OpCodes.Ldloc, argsLocal);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Unbox_Any, elem);
                il.Emit(OpCodes.Stobj, elem);
            }

            if (returnType == typeof(void))
            {
                il.Emit(OpCodes.Ret);
            }
            else
            {
                il.Emit(OpCodes.Ldloc, resultLocal);
                // unbox.any unboxes value types and behaves like castclass for reference types, so it is
                // correct for generic parameters where we cannot know which we have.
                il.Emit(OpCodes.Unbox_Any, returnType);
                il.Emit(OpCodes.Ret);
            }

            tb.DefineMethodOverride(mb, declaration);
        }

        private static Type Substitute(Type t, Dictionary<Type, Type> map)
        {
            if (map.TryGetValue(t, out var mapped)) return mapped;
            if (t.IsByRef) return Substitute(t.GetElementType()!, map).MakeByRefType();
            if (t.IsArray)
            {
                var rank = t.GetArrayRank();
                var elem = Substitute(t.GetElementType()!, map);
                return rank == 1 ? elem.MakeArrayType() : elem.MakeArrayType(rank);
            }
            if (t.IsGenericType && t.ContainsGenericParameters)
                return t.GetGenericTypeDefinition().MakeGenericType(
                    t.GetGenericArguments().Select(a => Substitute(a, map)).ToArray());
            return t;
        }
    }
}
