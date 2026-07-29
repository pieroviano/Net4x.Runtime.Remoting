namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>Wire tags for the remoting payload format. See docs/wire-protocol.md.</summary>
    internal static class Tag
    {
        public const byte Null = 0x00;

        // primitives
        public const byte Boolean = 0x01;
        public const byte Byte = 0x02;
        public const byte SByte = 0x03;
        public const byte Char = 0x04;
        public const byte Int16 = 0x05;
        public const byte UInt16 = 0x06;
        public const byte Int32 = 0x07;
        public const byte UInt32 = 0x08;
        public const byte Int64 = 0x09;
        public const byte UInt64 = 0x0A;
        public const byte Single = 0x0B;
        public const byte Double = 0x0C;
        public const byte Decimal = 0x0D;
        public const byte DateTime = 0x0E;
        public const byte TimeSpan = 0x0F;
        public const byte Guid = 0x10;
        public const byte String = 0x11;
        public const byte DateTimeOffset = 0x12;
        public const byte ByteArray = 0x13;   // fast path, very common in payloads

        // composites
        public const byte BackReference = 0x20;
        public const byte Object = 0x21;      // field-based [Serializable]
        public const byte SerializableObject = 0x22;  // ISerializable
        public const byte Array = 0x23;
        public const byte ObjRef = 0x24;      // MarshalByRefObject -> remote reference
        public const byte Enum = 0x25;
        public const byte Type = 0x26;
        public const byte Delegate = 0x27;
    }

    /// <summary>Which shape a <see cref="Tag.Delegate"/> record takes.</summary>
    internal static class DelegateForm
    {
        /// <summary>Bound to a MarshalByRefObject; calls travel back to that object.</summary>
        public const byte Instance = 0;

        /// <summary>No target; rebuilt from its method identity and run on the receiving side.</summary>
        public const byte Static = 1;
    }

    /// <summary>Magic + version at the head of every payload.</summary>
    internal static class StreamHeader
    {
        public const uint Magic = 0x5352524E; // 'NRRS' little-endian
        public const byte Version = 1;
    }
}
