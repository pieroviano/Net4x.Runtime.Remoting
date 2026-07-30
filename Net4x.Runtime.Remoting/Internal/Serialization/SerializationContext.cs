using System;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>
    /// Turns a <see cref="MarshalByRefObject"/> into an <see cref="ObjRef"/> on write, and an
    /// <see cref="ObjRef"/> back into a proxy or the real object on read.
    /// </summary>
    /// <remarks>
    /// This indirection is what keeps the serializer independent of the channel layer: the formatter
    /// knows only that MBRs become references, not how a reference is reached.
    /// </remarks>
    internal interface IObjRefMarshaller
    {
        ObjRef MarshalToObjRef(MarshalByRefObject obj);
        object UnmarshalFromObjRef(ObjRef objRef, Type requestedType);
    }

    /// <summary>Everything the graph walk needs at arbitrary depth.</summary>
    internal sealed class SerializationContext
    {
        public SerializationContext(IObjRefMarshaller marshaller, TypeFilterLevel filterLevel)
        {
            Marshaller = marshaller;
            FilterLevel = filterLevel;
        }

        public IObjRefMarshaller Marshaller { get; }
        public TypeFilterLevel FilterLevel { get; }
        public ISurrogateSelector? SurrogateSelector { get; set; }
        public SerializationBinder? Binder { get; set; }

        /// <summary>
        /// How deeply a graph may nest before it is rejected.
        /// </summary>
        /// <remarks>
        /// Both the reader and the writer walk a graph recursively, so nesting depth is stack depth. The
        /// sender chooses it and it costs about five bytes a level, which makes an unbounded reader a
        /// remote process kill: a stack overflow cannot be caught, so no handler anywhere runs. Bounding
        /// it turns that into an ordinary rejected payload. The writer enforces the same limit, so a
        /// graph that would be unreadable fails on the side that can still do something about it.
        /// </remarks>
        public int MaxDepth { get; set; } = RemotingConfiguration.MaxGraphDepth;

        public StreamingContext StreamingContext { get; } =
            new StreamingContext(StreamingContextStates.Remoting);

        /// <param name="allowDelegate">
        /// Delegate types are denied on the general path, because a delegate reached through an object
        /// graph is a classic gadget-chain step. The dedicated delegate record sets this, since there
        /// the shape is known and the receiver decides whether to invoke.
        /// </param>
        public Type ResolveType(string name, bool allowDelegate = false)
        {
            Type? type = null;

            if (Binder != null)
            {
                var comma = name.IndexOf(',');
                var typeName = comma < 0 ? name : name.Substring(0, comma).Trim();
                var asmName = comma < 0 ? string.Empty : name.Substring(comma + 1).Trim();
                type = Binder.BindToType(asmName, typeName);
            }

            type ??= TypeNameHelper.ResolveType(name, throwOnError: true);

            // The filter runs after resolution but before any instance is created, so a denied type
            // never reaches a constructor or a surrogate.
            TypeFilter.Validate(type!, FilterLevel, allowDelegate);
            return type!;
        }
    }
}
