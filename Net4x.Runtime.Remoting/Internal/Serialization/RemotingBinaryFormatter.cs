using System;
using System.IO;
using System.Runtime.Remoting.Channels;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>
    /// The remoting payload formatter. Replaces <c>BinaryFormatter</c>, which throws on .NET 9+ and was
    /// never available as a supported option here.
    /// </summary>
    internal sealed class RemotingBinaryFormatter
    {
        private readonly IObjRefMarshaller _marshaller;

        public RemotingBinaryFormatter(IObjRefMarshaller marshaller) => _marshaller = marshaller;

        public TypeFilterLevel FilterLevel { get; set; } = TypeFilterLevel.Low;
        public ISurrogateSelector? SurrogateSelector { get; set; }
        public SerializationBinder? Binder { get; set; }

        public string Name => "remoting-binary/1";

        public void Serialize(Stream stream, object? graph)
        {
            var writer = new RemotingBinaryWriter(stream, CreateContext());
            writer.WriteGraph(graph);
        }

        /// <summary>
        /// Reads a graph. A stream that cannot report its length is buffered first.
        /// </summary>
        /// <remarks>
        /// The reader bounds every declared count against the bytes remaining, which it can only know
        /// on a seekable stream. Buffering rather than silently dropping the bound matters: the
        /// unbounded case is exactly the one the bound exists for, and a caller handing over a network
        /// stream would have no way to tell that the protection had switched itself off.
        /// </remarks>
        public object? Deserialize(Stream stream)
        {
            if (stream.CanSeek)
                return new RemotingBinaryReader(stream, CreateContext()).ReadGraph();

            using var buffered = new MemoryStream();
            stream.CopyTo(buffered);
            buffered.Position = 0;
            return new RemotingBinaryReader(buffered, CreateContext()).ReadGraph();
        }

        public byte[] SerializeToArray(object? graph)
        {
            using var ms = new MemoryStream();
            Serialize(ms, graph);
            return ms.ToArray();
        }

        public object? DeserializeFromArray(byte[] buffer, int offset, int count)
        {
            using var ms = new MemoryStream(buffer, offset, count, writable: false);
            return Deserialize(ms);
        }

        private SerializationContext CreateContext() => new(_marshaller, FilterLevel)
        {
            SurrogateSelector = SurrogateSelector,
            Binder = Binder,
        };

        /// <summary>
        /// True when a value can cross the wire at all. Used by the proxy emitter to reject a contract
        /// early rather than at first call.
        /// </summary>
        public static bool CanSerialize(Type type)
        {
            if (type == typeof(void)) return true;
            if (type.IsByRef) type = type.GetElementType()!;
            if (type.IsPrimitive || type.IsEnum) return true;
            if (type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) ||
                type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid) ||
                type == typeof(object) || type == typeof(Type)) return true;
            if (typeof(MarshalByRefObject).IsAssignableFrom(type)) return true;
            if (typeof(Delegate).IsAssignableFrom(type)) return true;
            if (type.IsArray) return CanSerialize(type.GetElementType()!);
            if (type.IsInterface) return true;   // the runtime value decides
            if (type.IsGenericParameter) return true;
            return type.IsSerializable || typeof(ISerializable).IsAssignableFrom(type);
        }
    }
}
