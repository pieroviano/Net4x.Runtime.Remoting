using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Net4x.Runtime.Remoting.Internal;

namespace System.Runtime.Remoting
{
    /// <summary>Registration entry for a server-activated (well-known) type.</summary>
    public class WellKnownServiceTypeEntry
    {
        public WellKnownServiceTypeEntry(Type type, string objectUri, WellKnownObjectMode mode)
        {
            ObjectType = type ?? throw new ArgumentNullException(nameof(type));
            ObjectUri = objectUri ?? throw new ArgumentNullException(nameof(objectUri));
            Mode = mode;
            TypeName = type.FullName!;
            AssemblyName = type.Assembly.GetName().Name!;
        }

        public WellKnownServiceTypeEntry(string typeName, string assemblyName, string objectUri, WellKnownObjectMode mode)
        {
            TypeName = typeName;
            AssemblyName = assemblyName;
            ObjectUri = objectUri;
            Mode = mode;
            ObjectType = TypeNameHelper.ResolveType($"{typeName}, {assemblyName}", throwOnError: true)!;
        }

        public Type ObjectType { get; }
        public string ObjectUri { get; }
        public WellKnownObjectMode Mode { get; }
        public string TypeName { get; }
        public string AssemblyName { get; }
        public override string ToString() => $"{TypeName} @ {ObjectUri} ({Mode})";
    }

    /// <summary>Registration entry for a client-side well-known type.</summary>
    public class WellKnownClientTypeEntry
    {
        public WellKnownClientTypeEntry(Type type, string objectUrl)
        {
            ObjectType = type ?? throw new ArgumentNullException(nameof(type));
            ObjectUrl = objectUrl ?? throw new ArgumentNullException(nameof(objectUrl));
            TypeName = type.FullName!;
            AssemblyName = type.Assembly.GetName().Name!;
        }

        public Type ObjectType { get; }
        public string ObjectUrl { get; }
        public string TypeName { get; }
        public string AssemblyName { get; }
        public string? ApplicationUrl { get; set; }
        public override string ToString() => $"{TypeName} -> {ObjectUrl}";
    }

    /// <summary>Registration entry for a client-activated service type.</summary>
    public class ActivatedServiceTypeEntry
    {
        public ActivatedServiceTypeEntry(Type type)
        {
            ObjectType = type ?? throw new ArgumentNullException(nameof(type));
            TypeName = type.FullName!;
            AssemblyName = type.Assembly.GetName().Name!;
        }

        public Type ObjectType { get; }
        public string TypeName { get; }
        public string AssemblyName { get; }
    }

    /// <summary>Registration entry for a client-activated client type.</summary>
    public class ActivatedClientTypeEntry
    {
        public ActivatedClientTypeEntry(Type type, string appUrl)
        {
            ObjectType = type ?? throw new ArgumentNullException(nameof(type));
            ApplicationUrl = appUrl ?? throw new ArgumentNullException(nameof(appUrl));
            TypeName = type.FullName!;
            AssemblyName = type.Assembly.GetName().Name!;
        }

        public Type ObjectType { get; }
        public string ApplicationUrl { get; }
        public string TypeName { get; }
        public string AssemblyName { get; }
    }

    /// <summary>
    /// Registers the types a process publishes and the types it consumes remotely.
    /// </summary>
    public static class RemotingConfiguration
    {
        private static readonly ConcurrentDictionary<string, WellKnownServiceTypeEntry> WellKnownServices = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<Type, WellKnownClientTypeEntry> WellKnownClients = new();
        private static readonly ConcurrentDictionary<Type, ActivatedServiceTypeEntry> ActivatedServices = new();
        private static readonly ConcurrentDictionary<Type, ActivatedClientTypeEntry> ActivatedClients = new();
        private static readonly ConcurrentDictionary<Assembly, bool> AllowedAssemblies = new();

        public static string? ApplicationName { get; set; }
        public static string ApplicationId => ApplicationName ?? "Net4xRemoting";
        public static string ProcessId => RemotingIdentity.ProcessId;
        public static CustomErrorsModes CustomErrorsMode { get; set; } = CustomErrorsModes.RemoteOnly;

        /// <summary>
        /// How permissive deserialization is for this process. Defaults to
        /// <see cref="Channels.TypeFilterLevel.Low"/>, as on .NET Framework.
        /// </summary>
        /// <remarks>
        /// Also settable per channel from configuration. Raise this only when both ends of every
        /// endpoint in the process are trusted — it is process-wide, not per endpoint.
        /// </remarks>
        public static Channels.TypeFilterLevel TypeFilterLevel
        {
            get => Net4x.Runtime.Remoting.Internal.Dispatch.ServerDispatcher.DefaultFilterLevel;
            set => Net4x.Runtime.Remoting.Internal.Dispatch.ServerDispatcher.DefaultFilterLevel = value;
        }

        /// <summary>
        /// How deeply an object graph may nest before the serializer rejects it. Default 128.
        /// </summary>
        /// <remarks>
        /// Serialization is recursive on both sides, so this is a bound on stack depth. Without it a
        /// sender picks the depth, and roughly a quarter of a megabyte of nested arrays overflows the
        /// receiver's stack — which cannot be caught, so the process dies before any handler,
        /// <see cref="Channels.TypeFilterLevel"/> check or uri lookup runs. Raise this only for a
        /// genuinely deep graph, such as a long linked list serialized node by node; the failure names
        /// this property so the fix is obvious from the message.
        /// </remarks>
        public static int MaxGraphDepth
        {
            get => _maxGraphDepth;
            set => _maxGraphDepth = value > 0
                ? value
                : throw new ArgumentOutOfRangeException(nameof(value), value, "The maximum graph depth must be positive.");
        }

        private static int _maxGraphDepth = 128;

        /// <summary>
        /// The largest frame the transport will read or send, in bytes. Default 64 MB.
        /// </summary>
        /// <remarks>
        /// The outermost guard on the transport: it decides how much of a frame is read before anything
        /// else looks at it, so a corrupt or hostile length prefix cannot turn into an unbounded
        /// allocation. Raise it for an endpoint that genuinely moves large payloads, lower it for one
        /// that never does — a smaller limit is a smaller thing to absorb from an unauthenticated peer.
        /// </remarks>
        public static int MaxFrameLength
        {
            get => Net4x.Runtime.Remoting.Internal.Transport.FramedConnection.MaxFrameLength;
            set => Net4x.Runtime.Remoting.Internal.Transport.FramedConnection.MaxFrameLength = value > 0
                ? value
                : throw new ArgumentOutOfRangeException(nameof(value), value, "The maximum frame length must be positive.");
        }

        // ---------------------------------------------------------------- registration

        public static void RegisterWellKnownServiceType(Type type, string objectUri, WellKnownObjectMode mode)
            => RegisterWellKnownServiceType(new WellKnownServiceTypeEntry(type, objectUri, mode));

        public static void RegisterWellKnownServiceType(WellKnownServiceTypeEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (!WellKnownServices.TryAdd(entry.ObjectUri, entry))
                throw new RemotingException($"A well-known service type is already registered at '{entry.ObjectUri}'.");
            IdentityTable.RegisterType(entry.ObjectUri, entry.ObjectType, entry.Mode);
            AllowAssembly(entry.ObjectType.Assembly);
        }

        public static void RegisterWellKnownClientType(Type type, string objectUrl)
            => RegisterWellKnownClientType(new WellKnownClientTypeEntry(type, objectUrl));

        public static void RegisterWellKnownClientType(WellKnownClientTypeEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            WellKnownClients[entry.ObjectType] = entry;
            AllowAssembly(entry.ObjectType.Assembly);
        }

        public static void RegisterActivatedServiceType(Type type)
            => RegisterActivatedServiceType(new ActivatedServiceTypeEntry(type));

        public static void RegisterActivatedServiceType(ActivatedServiceTypeEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            ActivatedServices[entry.ObjectType] = entry;
            AllowAssembly(entry.ObjectType.Assembly);
            // The activation endpoint is an implementation detail of client activation; publishing it
            // is not something an application should have to remember to do.
            Activation.ActivationService.EnsurePublished();
        }

        public static void RegisterActivatedClientType(Type type, string appUrl)
            => RegisterActivatedClientType(new ActivatedClientTypeEntry(type, appUrl));

        public static void RegisterActivatedClientType(ActivatedClientTypeEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            ActivatedClients[entry.ObjectType] = entry;
            AllowAssembly(entry.ObjectType.Assembly);
        }

        // ---------------------------------------------------------------- queries

        public static WellKnownServiceTypeEntry[] GetRegisteredWellKnownServiceTypes() => WellKnownServices.Values.ToArray();
        public static WellKnownClientTypeEntry[] GetRegisteredWellKnownClientTypes() => WellKnownClients.Values.ToArray();
        public static ActivatedServiceTypeEntry[] GetRegisteredActivatedServiceTypes() => ActivatedServices.Values.ToArray();
        public static ActivatedClientTypeEntry[] GetRegisteredActivatedClientTypes() => ActivatedClients.Values.ToArray();

        public static bool IsWellKnownClientType(Type svrType) => WellKnownClients.ContainsKey(svrType);

        public static bool IsWellKnownClientType(string typeName, string assemblyName)
            => WellKnownClients.Values.Any(e =>
                string.Equals(e.TypeName, typeName, StringComparison.Ordinal) &&
                string.Equals(e.AssemblyName, assemblyName, StringComparison.Ordinal));

        public static bool IsRemotelyActivatedClientType(Type svrType) => ActivatedClients.ContainsKey(svrType);

        public static bool IsActivationAllowed(Type svrType) => ActivatedServices.ContainsKey(svrType);

        internal static WellKnownClientTypeEntry? GetWellKnownClientEntry(Type type)
            => WellKnownClients.TryGetValue(type, out var e) ? e : null;

        internal static ActivatedClientTypeEntry? GetActivatedClientEntry(Type type)
            => ActivatedClients.TryGetValue(type, out var e) ? e : null;

        // ---------------------------------------------------------------- deserialization allow list

        /// <summary>
        /// Permits types from <paramref name="assembly"/> to be deserialized at
        /// <see cref="Channels.TypeFilterLevel.Low"/>. Registering a type as a service or client type
        /// does this automatically for its assembly, which covers the common case without configuration.
        /// </summary>
        public static void AllowAssembly(Assembly assembly)
        {
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));
            if (AllowedAssemblies.TryAdd(assembly, true))
                Net4x.Runtime.Remoting.Internal.Serialization.TypeFilter.ClearCache();
        }

        /// <summary>Permits a single type's assembly. Convenience over <see cref="AllowAssembly"/>.</summary>
        public static void AllowType(Type type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            AllowAssembly(type.Assembly);
        }

        internal static bool IsAssemblyAllowed(Assembly assembly) => AllowedAssemblies.ContainsKey(assembly);

        // ---------------------------------------------------------------- file configuration

        public static void Configure(string? filename) => Configure(filename, ensureSecurity: false);

        public static void Configure(string? filename, bool ensureSecurity)
            => Net4x.Runtime.Remoting.Internal.Config.RemotingConfigFile.Apply(filename, ensureSecurity);

        internal static void ResetForTests()
        {
            WellKnownServices.Clear();
            WellKnownClients.Clear();
            ActivatedServices.Clear();
            ActivatedClients.Clear();
            AllowedAssemblies.Clear();
            Net4x.Runtime.Remoting.Internal.Serialization.TypeFilter.ClearCache();
        }
    }
}
