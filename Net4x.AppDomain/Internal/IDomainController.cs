using System;
using System.Reflection;

namespace Net4x.AppDomains.Internal
{
    /// <summary>
    /// The one well-known object a child domain publishes. Everything else is reached through
    /// references it hands back.
    /// </summary>
    /// <remarks>
    /// Public because the host is a separate assembly that implements it. Not part of the supported
    /// surface — applications use <see cref="ChildAppDomain"/>.
    /// </remarks>
    public interface IDomainController
    {
        string FriendlyName { get; }
        int ProcessId { get; }

        /// <summary>
        /// Creates an instance inside the domain. Returns a proxy for a
        /// <see cref="MarshalByRefObject"/>, or a copy for a <c>[Serializable]</c> type — the same
        /// distinction classic <c>CreateInstanceAndUnwrap</c> made.
        /// </summary>
        object CreateInstance(string assemblyName, string typeName, object?[]? args);

        object CreateInstanceFrom(string assemblyFile, string typeName, object?[]? args);

        /// <summary>
        /// Drops the domain's reference to an instance it created, and unpublishes it.
        /// </summary>
        /// <remarks>
        /// The domain has to hold a created worker — the call that produced it is long gone, and
        /// nothing else in that process necessarily refers to it. Without this a domain that creates a
        /// worker per unit of work accumulates every one of them for as long as it lives.
        /// </remarks>
        bool ReleaseInstance(string objectUri);

        /// <summary>Runs a callback inside the domain. Backs <c>DoCallBack</c>.</summary>
        void Invoke(CrossAppDomainDelegate callback);

        int ExecuteAssembly(string assemblyFile, string[]? args);

        /// <summary>Loads an assembly and returns its full name.</summary>
        /// <remarks>
        /// A string rather than <see cref="AssemblyName"/>: that type implements
        /// <c>ISerializable</c>, but its <c>GetObjectData</c> throws
        /// <see cref="PlatformNotSupportedException"/> off .NET Framework, so it cannot cross the wire.
        /// <see cref="ChildAppDomain"/> rebuilds the <see cref="AssemblyName"/> on the parent side.
        /// </remarks>
        string LoadAssembly(string assemblyName);

        string[] GetLoadedAssemblies();

        void SetData(string name, object? data);
        object? GetData(string name);

        /// <summary>
        /// Registers the parent's resolver so unresolved assembly loads in the child can ask the parent
        /// for bytes or a path before failing.
        /// </summary>
        void SetAssemblyResolver(IParentAssemblyResolver resolver);

        /// <summary>Registers the parent's event sink for unhandled exceptions and assembly loads.</summary>
        void SetEventSink(IParentEventSink sink);

        /// <summary>Asks the domain to exit cleanly.</summary>
        void Shutdown();

        /// <summary>Cheap liveness check that does not activate anything.</summary>
        bool Ping();
    }

    /// <summary>Implemented by the parent so a child can ask it to resolve an assembly.</summary>
    public interface IParentAssemblyResolver
    {
        AssemblyResolveResponse? Resolve(AssemblyResolveRequest request);
    }

    /// <summary>Implemented by the parent so a child can raise events in it.</summary>
    public interface IParentEventSink
    {
        void OnUnhandledException(string exceptionText, bool isTerminating);

        /// <summary>The assembly's full name. See <see cref="IDomainController.LoadAssembly"/> for why.</summary>
        void OnAssemblyLoad(string assemblyFullName);
    }
}
