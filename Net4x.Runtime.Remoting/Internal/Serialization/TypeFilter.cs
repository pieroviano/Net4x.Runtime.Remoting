using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;

namespace Net4x.Runtime.Remoting.Internal.Serialization
{
    /// <summary>
    /// Decides whether a type named on the wire may be reconstructed.
    /// </summary>
    internal static class TypeFilter
    {
        /// <summary>
        /// Types that are never deserialized, at any filter level. These are the well-known gadget
        /// chain entry points: each one turns "deserialize this data" into "run this code".
        /// </summary>
        /// <remarks>
        /// This is a deliberate deviation from .NET Framework's <see cref="TypeFilterLevel.Full"/>,
        /// which had no deny list at all. Documented in docs/deviations.md.
        /// </remarks>
        private static readonly HashSet<string> DenyList = new(StringComparer.Ordinal)
        {
            "System.Windows.Data.ObjectDataProvider",
            "System.Windows.ResourceDictionary",
            "System.Windows.Forms.AxHost+State",
            "System.Diagnostics.Process",
            "System.Diagnostics.ProcessStartInfo",
            "System.Management.Automation.PSObject",
            "System.Configuration.Install.AssemblyInstaller",
            "System.Activities.Presentation.WorkflowDesigner",
            "System.Resources.ResourceSet",
            "System.Data.DataSet",           // typed-dataset gadget; allow explicitly if genuinely needed
            "System.Data.DataTable",         // the same family: each is an entry point on its own
            "System.Data.DataView",
            "System.Data.DataViewManager",
            "System.Security.Principal.WindowsIdentity",
            "System.Security.Principal.WindowsPrincipal",
            "System.CodeDom.Compiler.TempFileCollection",
            "System.IO.FileSystemInfo",
            "System.Runtime.Remoting.ObjRef+Gadget",
        };

        private static readonly HashSet<Type> DenyBaseTypes = new()
        {
            typeof(Assembly),
            typeof(Module),
            typeof(MemberInfo),
        };

        private static readonly ConcurrentDictionary<Type, bool> LowLevelCache = new();

        public static void Validate(Type type, TypeFilterLevel level, bool allowDelegate = false)
        {
            if (IsDenied(type, allowDelegate))
                throw new System.Runtime.Serialization.SerializationException(
                    $"Type '{type.FullName}' is blocked from remoting deserialization because it is a known " +
                    "code-execution vector. This block applies at every TypeFilterLevel.");

            if (level == TypeFilterLevel.Full) return;

            if (!IsAllowedAtLowLevel(type))
                throw new System.Runtime.Serialization.SerializationException(
                    $"Type '{type.FullName}' is not permitted at TypeFilterLevel.Low. Either register its " +
                    "assembly with RemotingConfiguration.AllowAssembly, or set typeFilterLevel=\"Full\" on the " +
                    "channel's formatter provider if both ends of this channel are trusted.");
        }

        private static bool IsDenied(Type type, bool allowDelegate)
        {
            // The base chain, not just this type's own name. The list names the type that makes a
            // gadget work, and a subclass is the same gadget with a different name. Matching FullName
            // alone also made the FileSystemInfo entry inert: it is abstract, so no type that could
            // ever be constructed carried that exact name, while FileInfo and DirectoryInfo — the two
            // a payload would actually use — went straight through.
            for (var current = type; current != null; current = current.BaseType)
                if (current.FullName is { } name && DenyList.Contains(name)) return true;

            foreach (var b in DenyBaseTypes)
                if (b.IsAssignableFrom(type)) return true;
            // Delegates reached through an object graph are a gadget-chain step and stay denied. The
            // dedicated delegate record passes allowDelegate, because there the receiver is the one that
            // decides whether to invoke.
            if (!allowDelegate && typeof(Delegate).IsAssignableFrom(type)) return true;
            return false;
        }

        private static bool IsAllowedAtLowLevel(Type type)
            => LowLevelCache.GetOrAdd(type, static t =>
            {
                if (t.IsArray) return IsAllowedAtLowLevel(t.GetElementType()!);
                if (t.IsEnum) return true;
                if (t.IsPrimitive) return true;
                if (t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) ||
                    t == typeof(DateTimeOffset) || t == typeof(TimeSpan) || t == typeof(Guid) ||
                    t == typeof(object) || t == typeof(Uri) || t == typeof(Version)) return true;

                if (t.IsGenericType)
                {
                    foreach (var arg in t.GetGenericArguments())
                        if (!IsAllowedAtLowLevel(arg)) return false;
                }

                // Our own types (messages, ObjRef, call context) must always round-trip.
                if (t.Assembly == typeof(TypeFilter).Assembly) return true;

                // Exceptions are needed for fault marshalling; the deny list still applies above.
                if (typeof(Exception).IsAssignableFrom(t)) return true;

                // BCL collections and other System.* types that carry data rather than behaviour.
                var asmName = t.Assembly.GetName().Name;
                if (asmName != null &&
                    (asmName == "System.Private.CoreLib" || asmName == "mscorlib" ||
                     asmName == "System.Runtime" || asmName == "System.Collections" ||
                     asmName == "netstandard" || asmName == "System"))
                    return true;

                return RemotingConfiguration.IsAssemblyAllowed(t.Assembly);
            });

        internal static void ClearCache() => LowLevelCache.Clear();
    }
}
