using System;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Messaging;

namespace Net4x.Runtime.Remoting.Internal.Dispatch
{
    /// <summary>
    /// Runs a received call against a local object and packages the outcome. This is the server-side
    /// terminus of the message pipeline — the equivalent of remoting's StackBuilderSink.
    /// </summary>
    internal static class MessageExecutor
    {
        public static IMethodReturnMessage Execute(MarshalByRefObject target, IMethodCallMessage call)
        {
            MethodBase method;
            try
            {
                method = ResolveAgainstTarget(target, call);
            }
            catch (Exception ex)
            {
                return new ReturnMessage(ex, call);
            }

            var parameters = method.GetParameters();
            var args = PrepareArguments(call, parameters);

            // Each incoming frame is dispatched on a fresh pool thread, so there is no caller context
            // here to preserve: the received one is installed for the call and cleared afterwards.
            CallContext.Restore(call.LogicalCallContext);

            try
            {
                var result = method.Invoke(target, args);
                var outArgs = CollectOutArguments(args, parameters);
                return new ReturnMessage(result, outArgs, outArgs.Length, CallContext.Capture(), call);
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                // The client must see what the server actually threw, not the reflection wrapper.
                return new ReturnMessage(tie.InnerException, call);
            }
            catch (Exception ex)
            {
                return new ReturnMessage(ex, call);
            }
            finally
            {
                CallContext.Restore(null);
            }
        }

        /// <summary>
        /// Rebinds the call's method onto the concrete target type. The message names the contract type,
        /// which for an interface contract is not the type that carries the implementation.
        /// </summary>
        private static MethodBase ResolveAgainstTarget(MarshalByRefObject target, IMethodCallMessage call)
        {
            var declared = call.MethodBase;
            var targetType = target.GetType();

            if (declared.DeclaringType != null && declared.DeclaringType.IsAssignableFrom(targetType))
                return declared;

            var paramTypes = Array.ConvertAll(declared.GetParameters(),
                p => p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType);

            var genericNames = declared is MethodInfo { IsGenericMethod: true } gm
                ? Array.ConvertAll(gm.GetGenericArguments(), TypeNameHelper.GetAssemblyQualifiedName)
                : null;

            return MethodCall.ResolveMethod(targetType, declared.Name, paramTypes, genericNames)
                ?? throw new RemotingException(
                    $"Method '{declared.Name}' was not found on server type '{targetType.FullName}'.");
        }

        private static object?[] PrepareArguments(IMethodCallMessage call, ParameterInfo[] parameters)
        {
            var incoming = call.Args;
            var args = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                var value = i < incoming.Length ? incoming[i] : null;
                var pt = parameters[i].ParameterType;
                if (pt.IsByRef) pt = pt.GetElementType()!;

                // A value type parameter cannot take null; a default instance is what an out parameter
                // would have held anyway.
                if (value == null && pt.IsValueType && Nullable.GetUnderlyingType(pt) == null)
                    value = Activator.CreateInstance(pt);

                args[i] = value;
            }
            return args;
        }

        /// <summary>
        /// One slot per parameter, populated only for by-ref ones. Keeping the positions aligned with
        /// the call's arguments is what lets the client copy values back by index.
        /// </summary>
        private static object?[] CollectOutArguments(object?[] args, ParameterInfo[] parameters)
        {
            var any = false;
            foreach (var p in parameters)
                if (p.ParameterType.IsByRef) { any = true; break; }
            if (!any) return Array.Empty<object?>();

            var outArgs = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
                outArgs[i] = parameters[i].ParameterType.IsByRef ? args[i] : null;
            return outArgs;
        }
    }
}
