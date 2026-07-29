using System;
using System.IO;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Lifetime;
using System.Runtime.Remoting.Messaging;
using Net4x.Runtime.Remoting.Internal.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Dispatch
{
    /// <summary>
    /// Turns a received payload into a call against a published object and serializes the result.
    /// Used by every receiver channel, and by the client side too when a server calls back.
    /// </summary>
    internal static class ServerDispatcher
    {
        /// <summary>The entry point a transport hands raw request bytes to.</summary>
        public static byte[] HandleRequest(byte[] payload)
        {
            var formatter = CreateFormatter();

            IMessage request;
            try
            {
                request = formatter.DeserializeFromArray(payload, 0, payload.Length) as IMessage
                          ?? throw new RemotingException("The request payload did not contain a remoting message.");
            }
            catch (Exception ex)
            {
                // Cannot even read the request, so there is no call message to correlate a fault with;
                // reply with a synthetic return message carrying the failure.
                return formatter.SerializeToArray(new ReturnMessage(ex, null));
            }

            var response = Dispatch(request);
            return formatter.SerializeToArray(response);
        }

        public static IMessage Dispatch(IMessage message)
        {
            if (message is not IMethodCallMessage call)
                return new ReturnMessage(
                    new RemotingException($"Unsupported message type '{message?.GetType().Name ?? "null"}'."), null);

            try
            {
                var objectUri = RemotingUrl.GetObjectUri(call.Uri)
                    ?? throw new RemotingException("The call carries no object uri.");

                if (!IdentityTable.TryGetIdentity(objectUri, out var identity))
                    return new ReturnMessage(
                        new RemotingException(
                            $"No object is published at '{objectUri}'. Register the type with " +
                            "RemotingConfiguration.RegisterWellKnownServiceType, or marshal the instance first."),
                        call);

                var target = identity.GetTarget();

                // Any call renews the lease, which is what RenewOnCallTime means.
                if (LifetimeServices.PeekLease(target) is Lease lease) lease.RenewOnCall();

                return MessageExecutor.Execute(target, call);
            }
            catch (Exception ex)
            {
                return new ReturnMessage(ex, call);
            }
        }

        internal static RemotingBinaryFormatter CreateFormatter()
            => new(ObjRefMarshaller.Instance) { FilterLevel = DefaultFilterLevel };

        /// <summary>
        /// Process-wide default, overridable per channel from configuration. Low by default, as on
        /// .NET Framework.
        /// </summary>
        internal static System.Runtime.Remoting.Channels.TypeFilterLevel DefaultFilterLevel { get; set; }
            = System.Runtime.Remoting.Channels.TypeFilterLevel.Low;
    }
}
