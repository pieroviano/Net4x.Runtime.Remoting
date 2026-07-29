using System;
using System.Runtime.Remoting;
using Net4x.Runtime.Remoting.Internal.Serialization;

namespace Net4x.Runtime.Remoting.Internal
{
    /// <summary>
    /// Connects the serializer to the remoting object model: MBR out, reference in.
    /// </summary>
    internal sealed class ObjRefMarshaller : IObjRefMarshaller
    {
        public static readonly ObjRefMarshaller Instance = new();

        public ObjRef MarshalToObjRef(MarshalByRefObject obj) => RemotingServices.Marshal(obj);

        public object UnmarshalFromObjRef(ObjRef objRef, Type requestedType)
        {
            // A reference that has found its way home resolves to the real object, not another proxy.
            if (objRef.IsFromThisProcess())
            {
                var objectUri = RemotingUrl.GetObjectUri(objRef.URI);
                if (objectUri != null && IdentityTable.TryGetServerObject(objectUri, out var real) && real != null)
                    return real;
            }

            // No channel in the url means the peer published this object without a receiver channel, so
            // there is nothing to dial. Bind it to the connection this call arrived on instead. A
            // reference that DOES carry a channel is dialed normally, so a third-party reference is not
            // mistakenly routed through the wrong peer.
            var connection = RemotingUrl.GetChannelUri(objRef.URI) == null
                ? Transport.ConnectionContext.Current
                : null;

            return RemotingServices.CreateProxy(requestedType, objRef, connection);
        }
    }
}
