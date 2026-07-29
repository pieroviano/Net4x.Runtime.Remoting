using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Serialization;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>
    /// Creates instances without running constructors, which graph deserialization requires.
    /// </summary>
    /// <remarks>
    /// Spike 0.5: <c>RuntimeHelpers.GetUninitializedObject</c> is not part of netstandard2.0, so that
    /// build uses <c>FormatterServices.GetUninitializedObject</c> (obsolete on net8 but functional).
    /// The net8 build binds the modern API directly.
    /// </remarks>
    internal static class ObjectFactory
    {
        public static object CreateUninitialized(Type type)
        {
#if NET8_0_OR_GREATER
            return System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
#else
            return FormatterServices.GetUninitializedObject(type);
#endif
        }

        private static readonly ConcurrentDictionary<Type, ConstructorInfo?> SerializationCtors = new();

        /// <summary>The <c>(SerializationInfo, StreamingContext)</c> constructor, if the type has one.</summary>
        public static ConstructorInfo? GetSerializationConstructor(Type type)
            => SerializationCtors.GetOrAdd(type, static t => t.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: new[] { typeof(SerializationInfo), typeof(StreamingContext) },
                modifiers: null));
    }

    /// <summary>
    /// Reference-identity comparer. <c>ReferenceEqualityComparer</c> is net5+, and the writer's object
    /// table must key on identity — value equality would collapse distinct-but-equal objects into one
    /// wire reference and silently change the graph the receiver rebuilds.
    /// </summary>
    internal sealed class ReferenceComparer : System.Collections.Generic.IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new();
        private ReferenceComparer() { }
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
