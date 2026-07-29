using System;
using System.Reflection;

namespace Net4x.AppDomains.Internal
{
    /// <summary>
    /// Parent-side resolver a child calls back into.
    /// </summary>
    /// <remarks>
    /// A <see cref="MarshalByRefObject"/>, so it travels to the child as a reference. The parent has no
    /// receiver channel, so the reference carries no dialable url and the child binds it to the
    /// connection the call arrived on.
    /// </remarks>
    internal sealed class ParentAssemblyResolver : MarshalByRefObject, IParentAssemblyResolver
    {
        private readonly ChildAppDomain _domain;

        public ParentAssemblyResolver(ChildAppDomain domain) => _domain = domain;

        public AssemblyResolveResponse? Resolve(AssemblyResolveRequest request)
            => _domain.RaiseAssemblyResolve(request);
    }

    /// <summary>Parent-side event sink a child calls back into.</summary>
    internal sealed class ParentEventSink : MarshalByRefObject, IParentEventSink
    {
        private readonly ChildAppDomain _domain;

        public ParentEventSink(ChildAppDomain domain) => _domain = domain;

        public void OnUnhandledException(string exceptionText, bool isTerminating)
            => _domain.RaiseUnhandledException(exceptionText, isTerminating);

        public void OnAssemblyLoad(string assemblyFullName)
            => _domain.RaiseAssemblyLoad(assemblyFullName);
    }
}
