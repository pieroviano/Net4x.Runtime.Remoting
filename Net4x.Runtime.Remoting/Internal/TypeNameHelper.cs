using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Net4x.Runtime.Remoting.Internal
{
    /// <summary>
    /// Type-name formatting and resolution shared by the serializer, the message layer and
    /// <see cref="System.Runtime.Remoting.RemotingTypeInfo"/>.
    /// </summary>
    /// <remarks>
    /// Names are written WITHOUT version, culture or public key token. Remoting peers are recompiled
    /// together (decision D2), and version-qualified names are the single most common cause of
    /// "type not found" failures when two sides ship on slightly different builds.
    /// </remarks>
    internal static class TypeNameHelper
    {
        private static readonly ConcurrentDictionary<Type, string> NameCache = new();
        private static readonly ConcurrentDictionary<string, Type> TypeCache = new(StringComparer.Ordinal);

        /// <summary>"Namespace.Type, AssemblyName" — no version/culture/token.</summary>
        public static string GetAssemblyQualifiedName(Type type)
            => NameCache.GetOrAdd(type, static t =>
            {
                var sb = new StringBuilder();
                AppendType(sb, t);
                return sb.ToString();
            });

        /// <summary>Appends the full name plus assembly: <c>Namespace.Type[], Assembly</c>.</summary>
        private static void AppendType(StringBuilder sb, Type t)
        {
            AppendTypeName(sb, t);
            sb.Append(", ").Append(t.Assembly.GetName().Name);
        }

        /// <summary>
        /// Appends the type name only. The assembly qualifier belongs after any array, byref or pointer
        /// suffix — writing it before would produce "System.Int32, mscorlib[]", which resolves back to
        /// the element type instead of the array.
        /// </summary>
        private static void AppendTypeName(StringBuilder sb, Type t)
        {
            if (t.IsArray)
            {
                AppendTypeName(sb, t.GetElementType()!);
                var rank = t.GetArrayRank();
                sb.Append('[').Append(rank > 1 ? new string(',', rank - 1) : string.Empty).Append(']');
                return;
            }

            if (t.IsByRef)
            {
                AppendTypeName(sb, t.GetElementType()!);
                sb.Append('&');
                return;
            }

            if (t.IsPointer)
            {
                AppendTypeName(sb, t.GetElementType()!);
                sb.Append('*');
                return;
            }

            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                sb.Append(t.GetGenericTypeDefinition().FullName);
                sb.Append('[');
                var args = t.GetGenericArguments();
                for (var i = 0; i < args.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append('[');
                    AppendType(sb, args[i]);   // generic arguments carry their own assembly qualifier
                    sb.Append(']');
                }
                sb.Append(']');
                return;
            }

            sb.Append(t.FullName);
        }

        /// <summary>
        /// Resolves a name produced by <see cref="GetAssemblyQualifiedName"/>. Tries the named assembly
        /// first, then every already-loaded assembly, because a recompiled peer may have moved a type
        /// between assemblies.
        /// </summary>
        public static Type? ResolveType(string name, bool throwOnError)
            => ResolveType(name, throwOnError, allowAssemblyLoad: true);

        /// <param name="allowAssemblyLoad">
        /// False for names that arrive on an incoming message, so a caller cannot pick which assembly
        /// the server loads. Resolution then only considers assemblies already present.
        /// </param>
        public static Type? ResolveType(string name, bool throwOnError, bool allowAssemblyLoad)
        {
            if (string.IsNullOrEmpty(name))
                return throwOnError ? throw new ArgumentException("Empty type name.", nameof(name)) : null;

            // Only hits are cached. A miss is not a stable answer: the assembly search below walks a
            // snapshot of what is loaded, and assemblies load on demand — so caching a failure would
            // pin the first attempt's answer forever and the type would stay unresolvable even after
            // its assembly arrived.
            if (TypeCache.TryGetValue(name, out var cached)) return cached;

            var resolved = Search(name, allowAssemblyLoad);
            if (resolved != null) TypeCache[name] = resolved;

            if (resolved == null && throwOnError)
                throw new System.Runtime.Remoting.RemotingException(
                    $"Unable to resolve type '{name}'. The assembly declaring it is not loaded on this side of the call.");

            return resolved;
        }

        private static Type? Search(string name, bool allowAssemblyLoad)
        {
            Type? t = null;
            if (allowAssemblyLoad)
            {
                t = Type.GetType(name, throwOnError: false, ignoreCase: false);
                if (t != null) return t;
            }

            // Strip the assembly qualifier and search loaded assemblies by full name.
            var comma = FindTopLevelComma(name);
            var typeOnly = comma < 0 ? name : name.Substring(0, comma).Trim();

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    t = asm.GetType(typeOnly, throwOnError: false, ignoreCase: false);
                    if (t != null) return t;
                }
                catch (ReflectionTypeLoadException) { /* skip unloadable assemblies */ }
            }
            return null;
        }

        /// <summary>Index of the comma separating the type name from the assembly name, ignoring generics.</summary>
        private static int FindTopLevelComma(string s)
        {
            var depth = 0;
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c == '[') depth++;
                else if (c == ']') depth--;
                else if (c == ',' && depth == 0) return i;
            }
            return -1;
        }

        /// <summary>
        /// Compares two names tolerantly: exact match, or matching type portion when only one side
        /// carries an assembly qualifier.
        /// </summary>
        public static bool NamesMatch(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            var ca = FindTopLevelComma(a);
            var cb = FindTopLevelComma(b);
            var ta = ca < 0 ? a : a.Substring(0, ca);
            var tb = cb < 0 ? b : b.Substring(0, cb);
            return string.Equals(ta.Trim(), tb.Trim(), StringComparison.Ordinal);
        }
    }
}
