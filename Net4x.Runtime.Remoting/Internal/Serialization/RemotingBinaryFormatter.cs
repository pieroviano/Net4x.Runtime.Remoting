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

        public object? Deserialize(Stream stream)
        {
            var reader = new RemotingBinaryReader(stream, CreateContext());
            return reader.ReadGraph();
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
