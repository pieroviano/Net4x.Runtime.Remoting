using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>
    /// Reads a graph written by <see cref="RemotingBinaryWriter"/>. Object ids are assigned in exactly
    /// the same order the writer assigned them, which is what lets back-references resolve.
    /// </summary>
    internal sealed class RemotingBinaryReader
    {
        private readonly BinaryReader _r;
        private readonly SerializationContext _ctx;

        private readonly List<object?> _objects = new();
        private readonly HashSet<int> _pending = new();
        private readonly List<Type> _types = new();
        private readonly List<object> _deserializationCallbacks = new();

        public RemotingBinaryReader(Stream stream, SerializationContext ctx)
        {
            _r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            _ctx = ctx;
        }

        public object? ReadGraph()
        {
            var magic = _r.ReadUInt32();
            if (magic != StreamHeader.Magic)
                throw new SerializationException("Not a remoting payload: bad magic number.");
            var version = _r.ReadByte();
            if (version != StreamHeader.Version)
                throw new SerializationException(
                    $"Unsupported remoting payload version {version}; this build understands version {StreamHeader.Version}.");

            var result = ReadValue();

            // IDeserializationCallback fires only once the whole graph is built, so handlers can rely
            // on every reference being populated.
            foreach (var o in _deserializationCallbacks)
                ((IDeserializationCallback)o).OnDeserialization(this);

            return result;
        }

        public object? ReadValue()
        {
            var tag = _r.ReadByte();
            switch (tag)
            {
                case Tag.Null: return null;
                case Tag.Boolean: return _r.ReadBoolean();
                case Tag.Byte: return _r.ReadByte();
                case Tag.SByte: return _r.ReadSByte();
                case Tag.Char: return _r.ReadChar();
                case Tag.Int16: return _r.ReadInt16();
                case Tag.UInt16: return _r.ReadUInt16();
                case Tag.Int32: return _r.ReadInt32();
                case Tag.UInt32: return _r.ReadUInt32();
                case Tag.Int64: return _r.ReadInt64();
                case Tag.UInt64: return _r.ReadUInt64();
                case Tag.Single: return _r.ReadSingle();
                case Tag.Double: return _r.ReadDouble();
                case Tag.Decimal: return _r.ReadDecimal();
                case Tag.DateTime: return DateTime.FromBinary(_r.ReadInt64());
                case Tag.TimeSpan: return TimeSpan.FromTicks(_r.ReadInt64());
                case Tag.Guid: return new Guid(_r.ReadBytes(16));
                case Tag.DateTimeOffset:
                    {
                        var dt = DateTime.FromBinary(_r.ReadInt64());
                        var off = TimeSpan.FromTicks(_r.ReadInt64());
                        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), off);
                    }

                case Tag.BackReference: return Resolve(ReadVarInt());

                case Tag.String:
                    {
                        var slot = Reserve();
                        var s = _r.ReadString();
                        return Fill(slot, s);
                    }

                case Tag.ByteArray:
                    {
                        var slot = Reserve();
                        var len = ReadVarInt();
                        return Fill(slot, _r.ReadBytes(len));
                    }

                case Tag.Enum:
                    {
                        var type = ReadTypeRef();
                        var raw = ReadValue()!;
                        return Enum.ToObject(type, raw);
                    }

                case Tag.Type:
                    {
                        var slot = Reserve();
                        var name = _r.ReadString();
                        var t = _ctx.ResolveType(name);
                        return Fill(slot, t);
                    }

                case Tag.ObjRef: return ReadObjRef();
                case Tag.Delegate: return ReadDelegate();
                case Tag.Array: return ReadArray();
                case Tag.Object: return ReadComplex();
                case Tag.SerializableObject: return ReadSerializable();

                default:
                    throw new SerializationException($"Unknown remoting payload tag 0x{tag:X2}.");
            }
        }

        // ---------------------------------------------------------------- composites

        private object ReadObjRef()
        {
            var slot = Reserve();
            var objRef = ReadObjRefBody();

            var requestedType = ResolveObjRefType(objRef);
            var result = _ctx.Marshaller.UnmarshalFromObjRef(objRef, requestedType);
            return Fill(slot, result)!;
        }

        private ObjRef ReadObjRefBody()
        {
            var uri = _r.ReadString();
            var processId = _r.ReadString();
            var typeName = _r.ReadString();
            var count = ReadVarInt();
            var ifaces = new string[count];
            for (var i = 0; i < count; i++) ifaces[i] = _r.ReadString();

            var typeInfo = new RemotingTypeInfo(typeName, ifaces);
            return new ObjRef(uri, typeInfo, new ChannelInfo(Array.Empty<object>())) { ProcessId = processId };
        }

        /// <summary>
        /// Picks the contract type a proxy should be shaped for: the server type when this side can
        /// load it, otherwise the first interface it can load.
        /// </summary>
        private Type ResolveObjRefType(ObjRef objRef)
        {
            var info = (RemotingTypeInfo)objRef.TypeInfo!;

            // The concrete server type is preferred, but only when it can actually be proxied. A sealed
            // or non-public implementation is common and perfectly legitimate — the sender's business,
            // not ours — so fall through to one of its interfaces rather than failing the call.
            var serverType = TypeNameHelper.ResolveType(info.TypeName, throwOnError: false);
            if (serverType != null && Emit.ProxyFactory.CanProxy(serverType)) return serverType;

            foreach (var name in info.InterfaceNames)
            {
                var candidate = TypeNameHelper.ResolveType(name, throwOnError: false);
                if (candidate == null || candidate == typeof(IDisposable)) continue;
                if (Emit.ProxyFactory.CanProxy(candidate)) return candidate;
            }

            if (serverType != null)
                throw new RemotingException(
                    $"Received a reference to remote type '{serverType.FullName}', which cannot be proxied " +
                    "(it is sealed, or not public), and none of its interfaces can be either. Expose the " +
                    "contract as a public interface.");

            throw new RemotingException(
                $"Received a reference to remote type '{info.TypeName}', but neither that type nor any of its " +
                "interfaces can be loaded in this process. Share the contract assembly with both sides.");
        }

        private object ReadDelegate()
        {
            var slot = Reserve();
            // Delegate types are blocked from the general type-resolution path as a gadget-chain
            // defence; here the shape is known and controlled, so they are permitted explicitly.
            var delegateType = ReadTypeRef(allowDelegate: true);
            var form = _r.ReadByte();

            if (form == DelegateForm.Static)
            {
                var declaring = ReadTypeRef();
                var methodName = _r.ReadString();
                var parameterCount = ReadVarInt();
                var parameterTypes = new Type[parameterCount];
                for (var i = 0; i < parameterCount; i++)
                    parameterTypes[i] = _ctx.ResolveType(_r.ReadString());

                var method = declaring.GetMethod(
                    methodName,
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null, types: parameterTypes, modifiers: null)
                    ?? throw new SerializationException(
                        $"Cannot rebuild the static delegate '{declaring.FullName}.{methodName}': no matching " +
                        "static method exists on this side. Both processes must be able to load the type.");

                var staticDelegate = Delegate.CreateDelegate(delegateType, method, throwOnBindFailure: false)
                    ?? throw new SerializationException(
                        $"Cannot bind '{declaring.FullName}.{methodName}' to delegate type '{delegateType.FullName}'.");

                return Fill(slot, staticDelegate)!;
            }

            var name = _r.ReadString();
            var objRef = ReadObjRefBody();

            var targetType = ResolveObjRefType(objRef);
            var target = _ctx.Marshaller.UnmarshalFromObjRef(objRef, targetType);

            var del = Delegate.CreateDelegate(delegateType, target, name, ignoreCase: false, throwOnBindFailure: false)
                ?? throw new SerializationException(
                    $"Cannot rebuild delegate '{delegateType.FullName}': method '{name}' was not found on " +
                    $"'{target.GetType().FullName}'.");

            return Fill(slot, del)!;
        }

        private object ReadArray()
        {
            var slot = Reserve();
            var elementType = ReadTypeRef();
            var rank = _r.ReadByte();

            var lengths = new int[rank];
            var lowers = new int[rank];
            for (var d = 0; d < rank; d++)
            {
                lengths[d] = ReadVarInt();
                lowers[d] = ReadVarInt();
            }

            var allZeroLower = true;
            foreach (var lo in lowers) if (lo != 0) { allZeroLower = false; break; }

            var array = allZeroLower
                ? Array.CreateInstance(elementType, lengths)
                : Array.CreateInstance(elementType, lengths, lowers);

            // Registered before the elements are read, so an element that points back at the array
            // (a self-referencing graph) resolves instead of recursing.
            Fill(slot, array);

            if (rank == 1)
            {
                for (var i = 0; i < lengths[0]; i++)
                    array.SetValue(ReadValue(), i + lowers[0]);
                return array;
            }

            var indices = new int[rank];
            var total = array.LongLength;
            for (long n = 0; n < total; n++)
            {
                for (var d = 0; d < rank; d++) indices[d] = lowers[d] + IndexAt(n, lengths, d);
                array.SetValue(ReadValue(), indices);
            }
            return array;
        }

        private static int IndexAt(long n, int[] lengths, int dim)
        {
            long stride = 1;
            for (var d = dim + 1; d < lengths.Length; d++) stride *= lengths[d];
            return (int)(n / stride % lengths[dim]);
        }

        private object ReadComplex()
        {
            var slot = Reserve();
            var type = ReadTypeRef();
            var count = ReadVarInt();

            var instance = ObjectFactory.CreateUninitialized(type);
            Fill(slot, instance);

            FieldCache.Invoke(FieldCache.GetOnDeserializing(type), instance, _ctx.StreamingContext);

            var fields = FieldCache.GetFields(type);
            var byName = new Dictionary<string, SerializableField>(fields.Length, StringComparer.Ordinal);
            foreach (var f in fields) byName[f.WireName] = f;

            for (var i = 0; i < count; i++)
            {
                var name = _r.ReadString();
                var value = ReadValue();
                // A field the receiver does not know about is dropped rather than fatal: that is what
                // makes it safe to add a field on one side ahead of the other.
                if (byName.TryGetValue(name, out var field))
                    field.Field.SetValue(instance, CoerceForField(value, field.Field.FieldType));
            }

            FieldCache.Invoke(FieldCache.GetOnDeserialized(type), instance, _ctx.StreamingContext);
            if (instance is IDeserializationCallback) _deserializationCallbacks.Add(instance);

            if (instance is IObjectReference objectRef)
            {
                var real = objectRef.GetRealObject(_ctx.StreamingContext);
                Fill(slot, real);
                return real;
            }

            return instance;
        }

        private object ReadSerializable()
        {
            var slot = Reserve();
            var type = ReadTypeRef();
            var fullTypeName = _r.ReadString();
            var assemblyName = _r.ReadString();
            var count = ReadVarInt();

            var info = new SerializationInfo(type, new FormatterConverter());
            info.FullTypeName = fullTypeName;
            info.AssemblyName = assemblyName;

            for (var i = 0; i < count; i++)
            {
                var name = _r.ReadString();
                var memberTypeName = _r.ReadString();
                var value = ReadValue();
                var memberType = TypeNameHelper.ResolveType(memberTypeName, throwOnError: false) ?? typeof(object);
                info.AddValue(name, value, memberType);
            }

            object instance;

            // Surrogate first, mirroring the writer.
            var surrogate = _ctx.SurrogateSelector?.GetSurrogate(type, _ctx.StreamingContext, out _);
            if (surrogate != null)
            {
                instance = ObjectFactory.CreateUninitialized(type);
                var replaced = surrogate.SetObjectData(instance, info, _ctx.StreamingContext, _ctx.SurrogateSelector);
                if (replaced != null) instance = replaced;
            }
            else
            {
                var ctor = ObjectFactory.GetSerializationConstructor(type)
                    ?? throw new SerializationException(
                        $"Type '{type.FullName}' implements ISerializable but has no " +
                        "(SerializationInfo, StreamingContext) constructor, so it cannot be deserialized.");
                try
                {
                    instance = ctor.Invoke(new object[] { info, _ctx.StreamingContext });
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    throw new SerializationException(
                        $"The serialization constructor of '{type.FullName}' threw: {tie.InnerException.Message}",
                        tie.InnerException);
                }
            }

            Fill(slot, instance);

            FieldCache.Invoke(FieldCache.GetOnDeserialized(type), instance, _ctx.StreamingContext);
            if (instance is IDeserializationCallback) _deserializationCallbacks.Add(instance);

            if (instance is IObjectReference objectRef)
            {
                var real = objectRef.GetRealObject(_ctx.StreamingContext);
                Fill(slot, real);
                return real;
            }

            return instance;
        }

        /// <summary>
        /// Narrows a boxed value to the field's declared type. The wire carries the value's runtime
        /// type, which for numeric fields can differ from the declared one after a version change.
        /// </summary>
        private static object? CoerceForField(object? value, Type fieldType)
        {
            if (value == null) return null;
            var vt = value.GetType();
            if (fieldType.IsAssignableFrom(vt)) return value;

            var target = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
            if (target.IsEnum && (vt.IsPrimitive || vt == typeof(string)))
                return vt == typeof(string) ? Enum.Parse(target, (string)value) : Enum.ToObject(target, value);
            if (value is IConvertible && typeof(IConvertible).IsAssignableFrom(target))
            {
                try { return Convert.ChangeType(value, target); }
                catch (InvalidCastException) { /* fall through to the throw below */ }
                catch (OverflowException) { }
                catch (FormatException) { }
            }
            return value;
        }

        // ---------------------------------------------------------------- format primitives

        private int Reserve()
        {
            var id = _objects.Count;
            _objects.Add(null);
            _pending.Add(id);
            return id;
        }

        private object? Fill(int slot, object? value)
        {
            _objects[slot] = value;
            _pending.Remove(slot);
            return value;
        }

        private object? Resolve(int id)
        {
            if (id < 0 || id >= _objects.Count)
                throw new SerializationException($"Corrupt payload: back-reference to unknown object id {id}.");

            if (_pending.Contains(id))
                throw new SerializationException(
                    "This object graph contains a cycle that passes through a type constructed from its " +
                    "serialized state (ISerializable or a surrogate). Such an object cannot be referenced " +
                    "before it is fully constructed. Break the cycle, or make the type use ordinary " +
                    "[Serializable] field serialization.");

            return _objects[id];
        }

        private Type ReadTypeRef(bool allowDelegate = false)
        {
            var v = ReadVarInt();
            if (v != 0) return _types[v - 1];
            var name = _r.ReadString();
            var type = _ctx.ResolveType(name, allowDelegate);
            _types.Add(type);
            return type;
        }

        private int ReadVarInt()
        {
            var shift = 0;
            uint result = 0;
            while (true)
            {
                var b = _r.ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 35) throw new SerializationException("Corrupt payload: malformed varint.");
            }
            return unchecked((int)result);
        }
    }
}
