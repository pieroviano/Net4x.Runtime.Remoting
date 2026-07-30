using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>A serializable field plus the name it travels under.</summary>
    internal sealed class SerializableField
    {
        public FieldInfo Field { get; }
        public string WireName { get; }
        public bool Optional { get; }

        public SerializableField(FieldInfo field, string wireName)
        {
            Field = field;
            WireName = wireName;
            Optional = field.IsDefined(typeof(OptionalFieldAttribute), inherit: false);
        }
    }

    /// <summary>
    /// Computes and caches the serializable field set of a type, and the serialization callbacks it
    /// declares.
    /// </summary>
    internal static class FieldCache
    {
        private static readonly ConcurrentDictionary<Type, SerializableField[]> Fields = new();
        private static readonly ConcurrentDictionary<Type, MethodInfo[]> OnSerializing = new();
        private static readonly ConcurrentDictionary<Type, MethodInfo[]> OnSerialized = new();
        private static readonly ConcurrentDictionary<Type, MethodInfo[]> OnDeserializing = new();
        private static readonly ConcurrentDictionary<Type, MethodInfo[]> OnDeserialized = new();

        /// <summary>
        /// All instance fields from the type and its bases, excluding <c>[NonSerialized]</c> ones.
        /// </summary>
        /// <remarks>
        /// A field name can legitimately appear more than once in a hierarchy (a private field shadowed
        /// by a derived class). Those are disambiguated by prefixing the declaring type, otherwise one
        /// would silently overwrite the other on read.
        /// </remarks>
        public static SerializableField[] GetFields(Type type) => Fields.GetOrAdd(type, static t =>
        {
            var collected = new List<FieldInfo>();
            for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                                BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    // IsNotSerialized is precisely the [NonSerialized] flag, so one check covers both
                    // ways of asking. Compiler-generated backing fields are deliberately kept: they
                    // are where an auto-property's state actually lives.
                    if (f.IsNotSerialized) continue;
                    collected.Add(f);
                }
            }

            var nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in collected)
                nameCounts[f.Name] = nameCounts.TryGetValue(f.Name, out var c) ? c + 1 : 1;

            var result = new SerializableField[collected.Count];
            for (var i = 0; i < collected.Count; i++)
            {
                var f = collected[i];
                var name = nameCounts[f.Name] > 1 ? f.DeclaringType!.FullName + "+" + f.Name : f.Name;
                result[i] = new SerializableField(f, name);
            }
            return result;
        });

        public static MethodInfo[] GetOnSerializing(Type t) => OnSerializing.GetOrAdd(t, static x => Find(x, typeof(OnSerializingAttribute)));
        public static MethodInfo[] GetOnSerialized(Type t) => OnSerialized.GetOrAdd(t, static x => Find(x, typeof(OnSerializedAttribute)));
        public static MethodInfo[] GetOnDeserializing(Type t) => OnDeserializing.GetOrAdd(t, static x => Find(x, typeof(OnDeserializingAttribute)));
        public static MethodInfo[] GetOnDeserialized(Type t) => OnDeserialized.GetOrAdd(t, static x => Find(x, typeof(OnDeserializedAttribute)));

        /// <summary>
        /// Callback methods, ordered base class first — the order the BCL formatters use, and the order
        /// a base class's invariants must be established in.
        /// </summary>
        private static MethodInfo[] Find(Type type, Type attribute)
        {
            var byLevel = new List<List<MethodInfo>>();
            for (var cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                var level = new List<MethodInfo>();
                foreach (var m in cur.GetMethods(BindingFlags.Instance | BindingFlags.Public |
                                                 BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!m.IsDefined(attribute, inherit: false)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != typeof(StreamingContext)) continue;
                    level.Add(m);
                }
                if (level.Count > 0) byLevel.Add(level);
            }

            if (byLevel.Count == 0) return Array.Empty<MethodInfo>();
            byLevel.Reverse();
            var flat = new List<MethodInfo>();
            foreach (var level in byLevel) flat.AddRange(level);
            return flat.ToArray();
        }

        public static void Invoke(MethodInfo[] callbacks, object target, StreamingContext context)
        {
            if (callbacks.Length == 0) return;
            var args = new object[] { context };
            foreach (var m in callbacks) m.Invoke(target, args);
        }
    }
}
