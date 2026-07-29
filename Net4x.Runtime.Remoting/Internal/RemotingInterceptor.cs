using System;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;

namespace Net4x.Runtime.Remoting.Internal
{
    /// <summary>
    /// The client half of a remote call: turns an intercepted method invocation into a
    /// <see cref="MethodCall"/>, pushes it through the sink chain, and reconstitutes the result.
    /// </summary>
    internal sealed class RemotingInterceptor : IRemotingInterceptor
    {
        private readonly ObjRef _objRef;
        private readonly Transport.FramedConnection? _boundConnection;
        private IMessageSink? _sink;
        private readonly object _sinkLock = new();

        public RemotingInterceptor(ObjRef objRef, Transport.FramedConnection? boundConnection = null)
        {
            _objRef = objRef;
            _boundConnection = boundConnection;
        }

        private IMessageSink Sink
        {
            get
            {
                if (_sink != null) return _sink;
                lock (_sinkLock)
                {
                    if (_sink != null) return _sink;

                    // A reference bound to an existing connection is one the peer sent us but that we
                    // cannot dial — typically a callback object on a client with no receiver channel.
                    if (_boundConnection != null)
                        return _sink = new Transport.ConnectionBoundSink(_boundConnection);

                    var url = _objRef.URI ?? throw new RemotingException("The reference has no URI.");
                    _sink = ChannelServices.CreateMessageSink(url, null, out _)
                        ?? throw new RemotingException(
                            $"No registered channel can reach '{url}'. Register a client channel first, e.g. " +
                            "ChannelServices.RegisterChannel(new TcpClientChannel(), false).");
                    return _sink;
                }
            }
        }

        public object? Invoke(MethodBase method, object?[] args)
        {
            var objectUri = _objRef.URI!;
            var call = new MethodCall(objectUri, method, args, CallContext.Capture());

            var oneWay = method.IsDefined(typeof(OneWayAttribute), inherit: true);
            if (oneWay)
            {
                Sink.AsyncProcessMessage(call, null);
                return null;
            }

            var response = Sink.SyncProcessMessage(call);

            if (response is not IMethodReturnMessage ret)
                throw new RemotingException(
                    $"The channel returned {response?.GetType().Name ?? "null"} instead of a method return message.");

            if (ret.Exception != null)
            {
                // Rethrow preserving the server-side stack, so the client's catch block sees the same
                // exception type and a stack that spans both processes.
                ExceptionDispatchInfo.Capture(ret.Exception).Throw();
            }

            CopyBackByRefArguments(method, args, ret);
            return ret.ReturnValue;
        }

        private static void CopyBackByRefArguments(MethodBase method, object?[] args, IMethodReturnMessage ret)
        {
            var outArgs = ret.OutArgs;
            if (outArgs == null || outArgs.Length == 0) return;

            var parameters = method.GetParameters();
            // The server returns a slot for every parameter, so indexes line up with the call's args.
            var count = Math.Min(Math.Min(parameters.Length, args.Length), outArgs.Length);
            for (var i = 0; i < count; i++)
                if (parameters[i].ParameterType.IsByRef)
                    args[i] = outArgs[i];
        }
    }
}
