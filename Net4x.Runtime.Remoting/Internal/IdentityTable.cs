using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.Remoting;
using System.Threading;

namespace Net4x.Runtime.Remoting.Internal
{
    /// <summary>A published server-side object, or the recipe for creating one per call.</summary>
    internal sealed class ServerIdentity
    {
        public string ObjectUri { get; }
        public Type ObjectType { get; }
        public WellKnownObjectMode Mode { get; }

        private volatile MarshalByRefObject? _singleton;
        private readonly object _singletonLock = new();

        /// <summary>Set when the object was published directly rather than registered as a type.</summary>
        private readonly MarshalByRefObject? _explicitInstance;

        public ServerIdentity(string objectUri, Type objectType, WellKnownObjectMode mode)
        {
            ObjectUri = objectUri;
            ObjectType = objectType;
            Mode = mode;
        }

        public ServerIdentity(string objectUri, MarshalByRefObject instance)
        {
            ObjectUri = objectUri;
            ObjectType = instance.GetType();
            Mode = WellKnownObjectMode.Singleton;
            _explicitInstance = instance;
            _singleton = instance;
        }

        /// <summary>The instance a call should target, honouring the activation mode.</summary>
        public MarshalByRefObject GetTarget()
        {
            if (_explicitInstance != null) return _explicitInstance;

            if (Mode == WellKnownObjectMode.SingleCall)
                return Create();

            if (_singleton != null) return _singleton;
            lock (_singletonLock)
            {
                return _singleton ??= Create();
            }
        }

        /// <summary>The live singleton if one exists, without creating it. Used by lease management.</summary>
        public MarshalByRefObject? PeekInstance => _explicitInstance ?? _singleton;

        private MarshalByRefObject Create()
        {
            try
            {
                return (MarshalByRefObject)Activator.CreateInstance(ObjectType)!;
            }
            catch (MissingMethodException ex)
            {
                throw new RemotingException(
                    $"Type '{ObjectType.FullName}' cannot be activated remotely because it has no public parameterless constructor.", ex);
            }
        }
    }

    /// <summary>
    /// Process-wide registry of published objects (server side) and live proxies (client side).
    /// </summary>
    internal static class IdentityTable
    {
        private static readonly ConcurrentDictionary<string, ServerIdentity> Server =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// objectUri of every MBR that has been marshalled out of this process, so the same instance
        /// always marshals to the same uri instead of leaking a new identity per call.
        /// </summary>
        private static readonly ConditionalWeakTable<MarshalByRefObject, string> MarshalledUris = new();

        /// <summary>
        /// Client-side proxy cache. Reference identity of a remote object is observable — applications
        /// use ReferenceEquals and dictionary keys on remote references — so the same url must always
        /// yield the same proxy instance for as long as the caller holds one.
        /// </summary>
        private static readonly ConcurrentDictionary<string, WeakReference> Proxies =
            new(StringComparer.OrdinalIgnoreCase);

        // ---------------- server side ----------------

        public static void RegisterType(string objectUri, Type type, WellKnownObjectMode mode)
        {
            var identity = new ServerIdentity(objectUri, type, mode);
            if (!Server.TryAdd(objectUri, identity))
                throw new RemotingException($"An object is already registered at uri '{objectUri}'.");
        }

        /// <summary>Publishes a specific instance, returning the uri it was published under.</summary>
        public static string PublishInstance(MarshalByRefObject obj, string? requestedUri)
        {
            if (requestedUri == null && MarshalledUris.TryGetValue(obj, out var existing))
                return existing;

            var uri = requestedUri ?? RemotingIdentity.NewObjectUri(obj.GetType());

            var identity = new ServerIdentity(uri, obj);
            if (!Server.TryAdd(uri, identity))
            {
                if (requestedUri != null && Server.TryGetValue(uri, out var current) &&
                    ReferenceEquals(current.PeekInstance, obj))
                    return uri;   // idempotent re-marshal of the same object at the same uri
                throw new RemotingException($"An object is already registered at uri '{uri}'.");
            }

#if NET8_0_OR_GREATER
            MarshalledUris.AddOrUpdate(obj, uri);
#else
            MarshalledUris.Remove(obj);
            MarshalledUris.Add(obj, uri);
#endif
            return uri;
        }

        public static bool TryGetIdentity(string objectUri, out ServerIdentity identity)
            => Server.TryGetValue(objectUri, out identity!);

        /// <summary>Resolves a uri to a live instance without activating a SingleCall object.</summary>
        public static bool TryGetServerObject(string objectUri, out MarshalByRefObject? obj)
        {
            if (Server.TryGetValue(objectUri, out var identity))
            {
                obj = identity.PeekInstance;
                return obj != null;
            }
            obj = null;
            return false;
        }

        public static bool Revoke(string objectUri) => Server.TryRemove(objectUri, out _);

        public static bool RevokeInstance(MarshalByRefObject obj)
        {
            if (!MarshalledUris.TryGetValue(obj, out var uri)) return false;
            MarshalledUris.Remove(obj);
            return Server.TryRemove(uri, out _);
        }

        public static string? GetMarshalledUri(MarshalByRefObject obj)
            => MarshalledUris.TryGetValue(obj, out var uri) ? uri : null;

        public static IEnumerable<ServerIdentity> AllIdentities => Server.Values;

        // ---------------- client side ----------------

        public static object GetOrAddProxy(string url, Func<object> factory)
        {
            while (true)
            {
                if (Proxies.TryGetValue(url, out var weak))
                {
                    var alive = weak.Target;
                    if (alive != null) return alive;
                    // Collected: drop the dead entry and fall through to recreate.
                    Proxies.TryRemove(url, out _);
                }

                var created = factory();
                if (Proxies.TryAdd(url, new WeakReference(created)))
                {
                    EnsureSweeper();
                    return created;
                }
                // Lost a race; loop and take the winner's instance.
            }
        }

        private static readonly TimeSpan SweepPeriod = TimeSpan.FromMinutes(1);
        private static Timer? _sweeper;
        private static readonly object SweeperLock = new();

        /// <summary>
        /// Starts the sweeper on first use.
        /// </summary>
        /// <remarks>
        /// On a timer rather than counted against additions: a process that creates a burst of proxies
        /// and then settles down would otherwise hold whatever was dead at the last burst for as long
        /// as it ran, which is precisely the shape of a client that connects, works, and idles.
        /// </remarks>
        private static void EnsureSweeper()
        {
            if (_sweeper != null) return;
            lock (SweeperLock)
                _sweeper ??= new Timer(static _ => SweepCollectedProxies(), null, SweepPeriod, SweepPeriod);
        }

        /// <summary>
        /// Drops entries whose proxy has been collected.
        /// </summary>
        /// <remarks>
        /// A dead entry is otherwise only noticed when the same url is asked for again, so a process
        /// that talks to many short-lived urls accumulates them forever. Removal compares the entry it
        /// read rather than removing by key: a url that has just been re-proxied holds a live entry, and
        /// dropping that one would hand the caller a second proxy for a reference it already holds —
        /// remote reference identity is observable.
        /// </remarks>
        internal static void SweepCollectedProxies()
        {
            var entries = (ICollection<KeyValuePair<string, WeakReference>>)Proxies;
            foreach (var entry in Proxies)
                if (entry.Value.Target == null)
                    entries.Remove(entry);
        }

        internal static void ResetForTests()
        {
            Server.Clear();
            Proxies.Clear();
            lock (SweeperLock)
            {
                _sweeper?.Dispose();
                _sweeper = null;
            }
        }
    }
}
