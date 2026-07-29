using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting;
using System.Threading;
using Net4x.AppDomains.Internal;

namespace Net4x.AppDomains.Host
{
    /// <summary>
    /// The domain's public face. Every parent call lands here.
    /// </summary>
    internal sealed class DomainController : MarshalByRefObject, IDomainController
    {
        private readonly HostAssemblyResolver _resolver;
        private readonly ConcurrentDictionary<string, object?> _data = new(StringComparer.Ordinal);
        private readonly ManualResetEventSlim _shutdown;

        /// <summary>
        /// Instances the domain has created. They would otherwise be reachable only through remoting's
        /// weak proxy table, and a garbage collection could take a live worker away mid-session.
        /// </summary>
        private readonly List<object> _instances = new();

        public DomainController(string friendlyName, HostAssemblyResolver resolver, ManualResetEventSlim shutdown)
        {
            FriendlyName = friendlyName;
            _resolver = resolver;
            _shutdown = shutdown;
        }

        public string FriendlyName { get; }

        public int ProcessId => Environment.ProcessId;

        public IParentEventSink? EventSink { get; private set; }

        public bool Ping() => true;

        // ---------------------------------------------------------------- activation

        public object CreateInstance(string assemblyName, string typeName, object?[]? args)
        {
            var assembly = Assembly.Load(new AssemblyName(assemblyName));
            return Instantiate(assembly, typeName, args);
        }

        public object CreateInstanceFrom(string assemblyFile, string typeName, object?[]? args)
        {
            var assembly = _resolver.LoadFromFile(assemblyFile);
            return Instantiate(assembly, typeName, args);
        }

        private object Instantiate(Assembly assembly, string typeName, object?[]? args)
        {
            var type = assembly.GetType(typeName, throwOnError: false)
                ?? throw new TypeLoadException(
                    $"Type '{typeName}' was not found in assembly '{assembly.GetName().Name}' " +
                    $"inside domain '{FriendlyName}'.");

            // Application types must be deserializable on the way back to the parent.
            RemotingConfiguration.AllowAssembly(assembly);

            object instance;
            try
            {
                instance = Activator.CreateInstance(type, args ?? Array.Empty<object?>())
                    ?? throw new MissingMethodException(
                        $"Activator returned no instance for '{typeName}' in domain '{FriendlyName}'.");
            }
            catch (MissingMethodException ex)
            {
                throw new MissingMethodException(
                    $"No constructor of '{typeName}' matches the {args?.Length ?? 0} argument(s) supplied " +
                    $"to CreateInstance in domain '{FriendlyName}'.", ex);
            }

            // A MarshalByRefObject goes back as a proxy and must be kept alive here; a [Serializable]
            // type goes back as a copy, exactly as classic CreateInstanceAndUnwrap behaved.
            if (instance is MarshalByRefObject)
                lock (_instances) _instances.Add(instance);

            return instance;
        }

        // ---------------------------------------------------------------- callbacks and data

        public void Invoke(CrossAppDomainDelegate callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            callback();
        }

        public int ExecuteAssembly(string assemblyFile, string[]? args)
        {
            var assembly = _resolver.LoadFromFile(assemblyFile);
            var entryPoint = assembly.EntryPoint
                ?? throw new MissingMethodException(
                    $"Assembly '{assemblyFile}' has no entry point, so it cannot be executed in domain '{FriendlyName}'.");

            RemotingConfiguration.AllowAssembly(assembly);

            var parameters = entryPoint.GetParameters();
            var invokeArgs = parameters.Length == 0
                ? Array.Empty<object?>()
                : new object?[] { args ?? Array.Empty<string>() };

            var result = entryPoint.Invoke(null, invokeArgs);
            return result is int exitCode ? exitCode : 0;
        }

        public string LoadAssembly(string assemblyName)
        {
            var assembly = Assembly.Load(new AssemblyName(assemblyName));
            RemotingConfiguration.AllowAssembly(assembly);
            return assembly.FullName!;
        }

        public string[] GetLoadedAssemblies()
            => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.FullName!).ToArray();

        public void SetData(string name, object? data) => _data[name] = data;

        public object? GetData(string name) => _data.TryGetValue(name, out var value) ? value : null;

        // ---------------------------------------------------------------- parent wiring

        public void SetAssemblyResolver(IParentAssemblyResolver resolver) => _resolver.ParentResolver = resolver;

        public void SetEventSink(IParentEventSink sink) => EventSink = sink;

        public void Shutdown() => _shutdown.Set();
    }
}
