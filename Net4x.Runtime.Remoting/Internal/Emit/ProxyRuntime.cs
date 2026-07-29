using System;
using System.Collections.Concurrent;
using System.Reflection;

namespace Net4x.Runtime.Remoting.Internal.Emit
{
    /// <summary>
    /// Helpers called directly from emitted proxy bodies. Keeping this in C# rather than IL keeps the
    /// emitter small and debuggable.
    /// </summary>
    /// <remarks>Public because emitted code in a dynamic assembly must be able to reach it.</remarks>
    public static class ProxyRuntime
    {
        private readonly struct Key : IEquatable<Key>
        {
            public readonly MethodInfo Definition;
            public readonly Type[] Arguments;

            public Key(MethodInfo definition, Type[] arguments)
            {
                Definition = definition;
                Arguments = arguments;
            }

            public bool Equals(Key other)
            {
                if (!ReferenceEquals(Definition, other.Definition)) return false;
                if (Arguments.Length != other.Arguments.Length) return false;
                for (var i = 0; i < Arguments.Length; i++)
                    if (Arguments[i] != other.Arguments[i]) return false;
                return true;
            }

            public override bool Equals(object? obj) => obj is Key k && Equals(k);

            public override int GetHashCode()
            {
                var h = Definition.GetHashCode();
                foreach (var a in Arguments) h = unchecked(h * 31 + a.GetHashCode());
                return h;
            }
        }

        private static readonly ConcurrentDictionary<Key, MethodBase> Closed = new();

        /// <summary>
        /// Closes a generic method definition over the type arguments the caller actually used.
        /// </summary>
        /// <remarks>
        /// A proxy's method table holds open definitions, captured when the type was emitted. Without
        /// this the server would receive <c>Echo&lt;T&gt;</c> with an unbound <c>T</c> whose parameter
        /// types have no resolvable names, and the call would fail on the far side rather than here.
        /// </remarks>
        public static MethodBase CloseGenericMethod(MethodBase definition, Type[] typeArguments)
            => Closed.GetOrAdd(new Key((MethodInfo)definition, typeArguments),
                               static k => k.Definition.MakeGenericMethod(k.Arguments));
    }
}
