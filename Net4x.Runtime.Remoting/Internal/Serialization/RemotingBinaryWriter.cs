using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Proxies;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>
    /// Writes an object graph in the remoting payload format. Handles cycles, shared references,
    /// <c>[Serializable]</c> field walking, <see cref="ISerializable"/>, surrogates, and — most
    /// importantly — turns <see cref="MarshalByRefObject"/> instances into <see cref="ObjRef"/>s so
    /// they travel by reference rather than by value.
    /// </summary>
    internal sealed class RemotingBinaryWriter
    {
        private readonly BinaryWriter _w;
        private readonly SerializationContext _ctx;

        private readonly Dictionary<object, int> _objectIds = new(ReferenceComparer.Instance);
        private readonly Dictionary<Type, int> _typeIds = new();
        private int _nextObjectId;
        private int _depth;

        public RemotingBinaryWriter(Stream stream, SerializationContext ctx)
        {
            _w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            _ctx = ctx;
        }

        public void WriteGraph(object? graph)
        {
            _w.Write(StreamHeader.Magic);
            _w.Write(StreamHeader.Version);
            WriteValue(graph);
            _w.Flush();
        }

        // ---------------------------------------------------------------- values

        public void WriteValue(object? value)
        {
            // The same bound the reader enforces, applied here so a graph that could never be read
            // fails on the side that can still do something about it.
            if (++_depth > _ctx.MaxDepth)
                throw new SerializationException(
                    $"This object graph nests more than {_ctx.MaxDepth} levels deep, which the receiver " +
                    "will refuse. Flatten it, or raise RemotingConfiguration.MaxGraphDepth on both ends " +
                    "of the call.");
            try
            {
                WriteValueCore(value);
            }
            finally
            {
                _depth--;
            }
        }

        private void WriteValueCore(object? value)
        {
            if (value == null) { _w.Write(Tag.Null); return; }

            switch (value)
            {
                case bool v: _w.Write(Tag.Boolean); _w.Write(v); return;
                case byte v: _w.Write(Tag.Byte); _w.Write(v); return;
                case sbyte v: _w.Write(Tag.SByte); _w.Write(v); return;
                case char v: _w.Write(Tag.Char); _w.Write(v); return;
                case short v: _w.Write(Tag.Int16); _w.Write(v); return;
                case ushort v: _w.Write(Tag.UInt16); _w.Write(v); return;
                case int v: _w.Write(Tag.Int32); _w.Write(v); return;
                case uint v: _w.Write(Tag.UInt32); _w.Write(v); return;
                case long v: _w.Write(Tag.Int64); _w.Write(v); return;
                case ulong v: _w.Write(Tag.UInt64); _w.Write(v); return;
                case float v: _w.Write(Tag.Single); _w.Write(v); return;
                case double v: _w.Write(Tag.Double); _w.Write(v); return;
                case decimal v: _w.Write(Tag.Decimal); _w.Write(v); return;
                case DateTime v: _w.Write(Tag.DateTime); _w.Write(v.ToBinary()); return;
                case TimeSpan v: _w.Write(Tag.TimeSpan); _w.Write(v.Ticks); return;
                case Guid v: _w.Write(Tag.Guid); _w.Write(v.ToByteArray()); return;
                case DateTimeOffset v:
                    _w.Write(Tag.DateTimeOffset);
                    _w.Write(v.DateTime.ToBinary());
                    _w.Write(v.Offset.Ticks);
                    return;
            }

            // Strings are interned by reference like any other object so a repeated string costs an id.
            if (value is string s)
            {
                if (TryWriteBackReference(value)) return;
                RegisterObject(value);
                _w.Write(Tag.String);
                _w.Write(s);
                return;
            }

            if (value is byte[] bytes)
            {
                if (TryWriteBackReference(value)) return;
                RegisterObject(value);
                _w.Write(Tag.ByteArray);
                WriteVarInt(bytes.Length);
                _w.Write(bytes);
                return;
            }

            var type = value.GetType();

            if (type.IsEnum)
            {
                _w.Write(Tag.Enum);
                WriteTypeRef(type);
                WriteValue(Convert.ChangeType(value, Enum.GetUnderlyingType(type)));
                return;
            }

            if (value is Type t)
            {
                if (TryWriteBackReference(value)) return;
                RegisterObject(value);
                _w.Write(Tag.Type);
                _w.Write(TypeNameHelper.GetAssemblyQualifiedName(t));
                return;
            }

            // --- the rule that makes pass-by-reference work ---
            if (value is MarshalByRefObject mbr)
            {
                if (TryWriteBackReference(value)) return;
                RegisterObject(value);
                _w.Write(Tag.ObjRef);
                var objRef = value is IRemotingProxy proxy
                    ? proxy.ObjRef                      // already remote: pass the original reference on
                    : _ctx.Marshaller.MarshalToObjRef(mbr);
                WriteObjRefBody(objRef);
                return;
            }

            if (value is Delegate del)
            {
                if (TryWriteBackReference(value)) return;
                RegisterObject(value);
                WriteDelegate(del);
                return;
            }

            if (TryWriteBackReference(value)) return;

            if (value is Array arr)
            {
                RegisterObject(value);
                WriteArray(arr);
                return;
            }

            RegisterObject(value);
            WriteComplex(value, type);
        }

        // ---------------------------------------------------------------- composites

        private void WriteArray(Array arr)
        {
            _w.Write(Tag.Array);
            WriteTypeRef(arr.GetType().GetElementType()!);
            var rank = arr.Rank;
            _w.Write((byte)rank);

            if (rank == 1)
            {
                var len = arr.Length;
                var lower = arr.GetLowerBound(0);
                WriteVarInt(len);
                WriteVarInt(lower);
                for (var i = 0; i < len; i++) WriteValue(arr.GetValue(i + lower));
                return;
            }

            var lengths = new int[rank];
            var lowers = new int[rank];
            for (var d = 0; d < rank; d++)
            {
                lengths[d] = arr.GetLength(d);
                lowers[d] = arr.GetLowerBound(d);
                WriteVarInt(lengths[d]);
                WriteVarInt(lowers[d]);
            }

            var indices = new int[rank];
            var total = arr.LongLength;
            for (long n = 0; n < total; n++)
            {
                for (var d = 0; d < rank; d++) indices[d] = lowers[d] + IndexAt(n, lengths, d);
                WriteValue(arr.GetValue(indices));
            }
        }

        /// <summary>Row-major index of dimension <paramref name="dim"/> for flat position <paramref name="n"/>.</summary>
        private static int IndexAt(long n, int[] lengths, int dim)
        {
            long stride = 1;
            for (var d = dim + 1; d < lengths.Length; d++) stride *= lengths[d];
            return (int)(n / stride % lengths[dim]);
        }

        private void WriteDelegate(Delegate del)
        {
            _w.Write(Tag.Delegate);
            WriteTypeRef(del.GetType());

            var target = del.Target;

            // A static delegate carries no state, so it is rebuilt from its method identity alone and
            // runs ON THE RECEIVING SIDE. This is what AppDomain.DoCallBack needs: the whole point is to
            // execute the method in the other process.
            if (target == null)
            {
                var declaring = del.Method.DeclaringType
                    ?? throw new SerializationException(
                        $"Cannot remote the delegate '{del.Method.Name}': its method has no declaring type.");

                _w.Write(DelegateForm.Static);
                WriteTypeRef(declaring);
                _w.Write(del.Method.Name);
                WriteMethodParameterTypes(del.Method);
                return;
            }

            // An instance delegate has to call back into the object it is bound to, so that object needs
            // an identity the far side can reach. A plain object has none.
            if (target is not MarshalByRefObject mbrTarget)
                throw new SerializationException(
                    $"Cannot remote a delegate whose target is '{target.GetType().FullName}'. " +
                    "The target must derive from MarshalByRefObject so the far side can call back into it. " +
                    "A lambda that captures local state compiles to a closure object, which is why closures " +
                    "cannot be sent — use a static method, or an instance method on a MarshalByRefObject.");

            _w.Write(DelegateForm.Instance);
            _w.Write(del.Method.Name);
            var objRef = target is IRemotingProxy p ? p.ObjRef : _ctx.Marshaller.MarshalToObjRef(mbrTarget);
            WriteObjRefBody(objRef);
        }

        /// <summary>Parameter types, so the receiver can pick the right overload.</summary>
        private void WriteMethodParameterTypes(MethodInfo method)
        {
            var parameters = method.GetParameters();
            WriteVarInt(parameters.Length);
            foreach (var p in parameters)
                _w.Write(TypeNameHelper.GetAssemblyQualifiedName(
                    p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType));
        }

        private void WriteObjRefBody(ObjRef objRef)
        {
            _w.Write(objRef.URI ?? string.Empty);
            _w.Write(objRef.ProcessId);
            var typeInfo = objRef.TypeInfo as RemotingTypeInfo;
            _w.Write(typeInfo?.TypeName ?? string.Empty);
            var ifaces = typeInfo?.InterfaceNames;
            WriteVarInt(ifaces?.Count ?? 0);
            if (ifaces != null)
                foreach (var n in ifaces) _w.Write(n);
        }

        private void WriteComplex(object value, Type type)
        {
            // Surrogates first: they are the escape hatch for types that are not [Serializable].
            if (_ctx.SurrogateSelector != null)
            {
                var surrogate = _ctx.SurrogateSelector.GetSurrogate(type, _ctx.StreamingContext, out _);
                if (surrogate != null)
                {
                    var info = new SerializationInfo(type, new FormatterConverter());
                    surrogate.GetObjectData(value, info, _ctx.StreamingContext);
                    WriteSerializationInfo(type, info);
                    return;
                }
            }

            if (value is ISerializable serializable)
            {
                FieldCache.Invoke(FieldCache.GetOnSerializing(type), value, _ctx.StreamingContext);
                var info = new SerializationInfo(type, new FormatterConverter());
                serializable.GetObjectData(info, _ctx.StreamingContext);
                WriteSerializationInfo(type, info);
                FieldCache.Invoke(FieldCache.GetOnSerialized(type), value, _ctx.StreamingContext);
                return;
            }

            if (!IsSerializable(type))
                throw new SerializationException(
                    $"Type '{type.FullName}' cannot be sent across a remoting boundary: it is not marked " +
                    "[Serializable], does not implement ISerializable, is not a MarshalByRefObject, and no " +
                    "surrogate is registered for it.");

            FieldCache.Invoke(FieldCache.GetOnSerializing(type), value, _ctx.StreamingContext);

            var fields = FieldCache.GetFields(type);
            _w.Write(Tag.Object);
            WriteTypeRef(type);
            WriteVarInt(fields.Length);
            foreach (var f in fields)
            {
                _w.Write(f.WireName);
                WriteValue(f.Field.GetValue(value));
            }

            FieldCache.Invoke(FieldCache.GetOnSerialized(type), value, _ctx.StreamingContext);
        }

        private void WriteSerializationInfo(Type type, SerializationInfo info)
        {
            _w.Write(Tag.SerializableObject);
            // info.FullTypeName may have been reassigned by GetObjectData to redirect construction.
            WriteTypeRef(type);
            _w.Write(info.FullTypeName);
            _w.Write(info.AssemblyName);
            WriteVarInt(info.MemberCount);
            foreach (SerializationEntry entry in info)
            {
                _w.Write(entry.Name);
                _w.Write(TypeNameHelper.GetAssemblyQualifiedName(entry.ObjectType));
                WriteValue(entry.Value);
            }
        }

        private static bool IsSerializable(Type type)
            => type.IsSerializable || typeof(ISerializable).IsAssignableFrom(type);

        // ---------------------------------------------------------------- primitives of the format

        private bool TryWriteBackReference(object value)
        {
            if (!_objectIds.TryGetValue(value, out var id)) return false;
            _w.Write(Tag.BackReference);
            WriteVarInt(id);
            return true;
        }

        /// <summary>
        /// Assigns the id BEFORE the object's contents are written. This is what closes cycles: a field
        /// that points back at this object writes a back-reference instead of recursing forever.
        /// </summary>
        private void RegisterObject(object value) => _objectIds[value] = _nextObjectId++;

        private void WriteTypeRef(Type type)
        {
            if (_typeIds.TryGetValue(type, out var id))
            {
                WriteVarInt(id + 1);   // +1 so 0 can mean "new type follows"
                return;
            }
            id = _typeIds.Count;
            _typeIds[type] = id;
            WriteVarInt(0);
            _w.Write(TypeNameHelper.GetAssemblyQualifiedName(type));
        }

        private void WriteVarInt(int value)
        {
            var v = unchecked((uint)value);
            while (v >= 0x80) { _w.Write((byte)(v | 0x80)); v >>= 7; }
            _w.Write((byte)v);
        }
    }
}
