using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Remoting;
using System.Threading;
using Net4x.AppDomains.Internal;

namespace System
{
    /// <summary>
    /// A child application domain backed by a separate operating-system process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Carries the classic <c>AppDomain</c> member set wherever a signature can survive a process
    /// boundary. Six members cannot — <see cref="Assembly"/>, <see cref="AppDomainSetup"/> and evidence
    /// are not marshallable — and their replacements are listed in docs/deviations.md.
    /// </para>
    /// <para>
    /// Isolation is stronger than a .NET Framework application domain ever provided: a child that
    /// stack-overflows, corrupts native memory, or calls <c>Environment.FailFast</c> cannot bring the
    /// parent down. The cost is a process start, tens of milliseconds rather than one, so domains are
    /// meant to be reused rather than created per unit of work.
    /// </para>
    /// </remarks>
    public sealed class ChildAppDomain : IDisposable
    {
        private static int _nextId;

        private readonly DomainProcess _process;
        private readonly IDomainController _controller;
        private readonly AppDomainSetup2 _setup;
        private readonly ParentAssemblyResolver _resolver;
        private readonly ParentEventSink _eventSink;
        private int _unloaded;

        internal ChildAppDomain(string friendlyName, AppDomainSetup2 setup, DomainProcess process, IDomainController controller)
        {
            FriendlyName = friendlyName;
            _setup = setup;
            _process = process;
            _controller = controller;
            Id = Interlocked.Increment(ref _nextId);

            _process.OutputReceived += (line, isError) => OutputReceived?.Invoke(this, new DomainOutputEventArgs(line, isError));
            _process.Exited += OnProcessExited;

            _resolver = new ParentAssemblyResolver(this);
            _eventSink = new ParentEventSink(this);
            _controller.SetAssemblyResolver(_resolver);
            _controller.SetEventSink(_eventSink);
        }

        // ---------------------------------------------------------------- classic surface

        /// <summary>The name given at creation.</summary>
        public string FriendlyName { get; }

        /// <summary>Sequential within this parent process.</summary>
        public int Id { get; }

        /// <summary>Assembly probing root for the domain.</summary>
        public string BaseDirectory => _setup.ApplicationBase ?? AppContext.BaseDirectory;

        /// <summary>Always false: a child domain is never the default one.</summary>
        public bool IsDefaultAppDomain() => false;

        /// <summary>The settings this domain was created with.</summary>
        public AppDomainSetup2 Setup => _setup;

        /// <summary>The child's operating-system process id.</summary>
        public int ProcessId => _process.ProcessId;

        /// <summary>False once the domain has been unloaded or its process has died.</summary>
        public bool IsAlive => Volatile.Read(ref _unloaded) == 0 && !_process.HasExited;

        public object CreateInstanceAndUnwrap(string assemblyName, string typeName)
            => CreateInstanceAndUnwrap(assemblyName, typeName, null);

        /// <remarks>
        /// The domain keeps a reference to whatever it creates — the call that made it has returned,
        /// and nothing else in the child necessarily refers to it, so without that a worker could be
        /// collected mid-session. Nothing reclaims it automatically either: a lease is only created
        /// when something asks for one, so an object nobody asks about is never reaped. A long-lived
        /// domain that creates a worker per unit of work must call <see cref="Release"/>.
        /// </remarks>
        public object CreateInstanceAndUnwrap(string assemblyName, string typeName, object?[]? args)
        {
            EnsureAlive();
            AllowRepliesFrom(assemblyName);
            return GuardedInstance(() => _controller.CreateInstance(assemblyName, typeName, args), typeName);
        }

        /// <summary>
        /// Permits types from the worker's assembly to be deserialized in this process.
        /// </summary>
        /// <remarks>
        /// A worker's return values and its DTOs almost always ship together, and the parent would
        /// otherwise reject them at <see cref="Runtime.Remoting.Channels.TypeFilterLevel.Low"/> the
        /// first time a method returned one. Types from other assemblies still need an explicit
        /// <c>RemotingConfiguration.AllowAssembly</c> — which is exactly what the resulting error says.
        /// </remarks>
        private static void AllowRepliesFrom(string assemblyName)
        {
            try
            {
                var assembly = Reflection.Assembly.Load(new AssemblyName(assemblyName));
                RemotingConfiguration.AllowAssembly(assembly);
            }
            catch (Exception)
            {
                // The parent need not be able to load the worker's assembly at all; that is the child's
                // job. Nothing to allow in that case.
            }
        }

        public object CreateInstanceFromAndUnwrap(string assemblyFile, string typeName)
            => CreateInstanceFromAndUnwrap(assemblyFile, typeName, null);

        public object CreateInstanceFromAndUnwrap(string assemblyFile, string typeName, object?[]? args)
        {
            EnsureAlive();
            return GuardedInstance(() => _controller.CreateInstanceFrom(assemblyFile, typeName, args), typeName);
        }

        /// <summary>
        /// Permits types from <typeparamref name="T"/>'s assembly to be deserialized here. Same reason
        /// as <see cref="AllowRepliesFrom"/>, but exact rather than by name.
        /// </summary>
        private static void AllowRepliesFrom(Type contract) => RemotingConfiguration.AllowAssembly(contract.Assembly);

        /// <summary>Typed convenience: removes the cast every classic call site needed.</summary>
        public T CreateInstanceAndUnwrap<T>() where T : MarshalByRefObject
            => CreateInstanceAndUnwrap<T>(null);

        public T CreateInstanceAndUnwrap<T>(object?[]? args) where T : MarshalByRefObject
        {
            var type = typeof(T);
            AllowRepliesFrom(type);
            return (T)CreateInstanceAndUnwrap(type.Assembly.GetName().Name!, type.FullName!, args);
        }

        /// <summary>
        /// Releases an instance the domain created, so the domain can collect it.
        /// </summary>
        /// <remarks>
        /// A domain holds every worker it hands back: the call that created it has returned, and
        /// nothing else in the child necessarily refers to it. That is the right default — a worker
        /// disappearing mid-session would be far worse — but it means a domain that creates a worker
        /// per unit of work needs a way to say it is finished with one.
        /// </remarks>
        /// <returns>False if the domain no longer knows about it.</returns>
        public bool Release(MarshalByRefObject instance)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            EnsureAlive();

            var uri = Runtime.Remoting.RemotingServices.GetObjRefForProxy(instance)?.URI;
            if (uri == null)
                throw new ArgumentException(
                    "That object is not a reference to anything in this domain: it carries no remoting " +
                    "identity, so it was never created by CreateInstanceAndUnwrap.", nameof(instance));

            return (bool)Guarded(() => _controller.ReleaseInstance(uri))!;
        }

        /// <summary>Runs a callback inside the domain.</summary>
        /// <remarks>
        /// The delegate must be static, or an instance method on a <see cref="MarshalByRefObject"/>. A
        /// lambda capturing local state compiles to a closure with no identity the child can reach, and
        /// is rejected rather than silently running here.
        /// </remarks>
        public void DoCallBack(CrossAppDomainDelegate callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            EnsureAlive();
            Guarded(() => { _controller.Invoke(callback); return (object?)null; });
        }

        public void SetData(string name, object? data)
        {
            EnsureAlive();
            Guarded(() => { _controller.SetData(name, data); return (object?)null; });
        }

        public object? GetData(string name)
        {
            EnsureAlive();
            return Guarded(() => _controller.GetData(name));
        }

        public int ExecuteAssembly(string assemblyFile) => ExecuteAssembly(assemblyFile, null);

        public int ExecuteAssembly(string assemblyFile, string[]? args)
        {
            EnsureAlive();
            return (int)Guarded(() => (object)_controller.ExecuteAssembly(assemblyFile, args))!;
        }

        /// <summary>
        /// Loads an assembly into the domain and returns its identity.
        /// </summary>
        /// <remarks>Classic <c>Load</c> returns an <see cref="Assembly"/>, which cannot be marshalled.</remarks>
        public AssemblyName LoadAssembly(string assemblyName)
        {
            EnsureAlive();
            var fullName = (string)Guarded(() => _controller.LoadAssembly(assemblyName))!;
            return new AssemblyName(fullName);
        }

        /// <summary>
        /// The assemblies loaded in the domain.
        /// </summary>
        /// <remarks>Classic <c>GetAssemblies</c> returns <see cref="Assembly"/>[], not marshallable.</remarks>
        public AssemblyName[] GetLoadedAssemblies()
        {
            EnsureAlive();
            var names = (string[])Guarded(() => _controller.GetLoadedAssemblies())!;
            var result = new AssemblyName[names.Length];
            for (var i = 0; i < names.Length; i++) result[i] = new AssemblyName(names[i]);
            return result;
        }

        // ---------------------------------------------------------------- events

        /// <summary>
        /// Raised in this process when the child cannot resolve an assembly. Answer with a path or with
        /// bytes; return null to decline.
        /// </summary>
        public event DomainAssemblyResolveHandler? AssemblyResolve;

        /// <summary>Raised when an exception goes unhandled in the child.</summary>
        public event EventHandler<DomainUnhandledExceptionEventArgs>? UnhandledException;

        /// <summary>Raised when the child loads an assembly.</summary>
        public event EventHandler<DomainAssemblyLoadEventArgs>? AssemblyLoad;

        /// <summary>Raised for each line the child writes to stdout or stderr.</summary>
        public event EventHandler<DomainOutputEventArgs>? OutputReceived;

        /// <summary>Raised once, when the child process ends for any reason.</summary>
        public event EventHandler? DomainUnloaded;

        internal AssemblyResolveResponse? RaiseAssemblyResolve(AssemblyResolveRequest request)
        {
            var handler = AssemblyResolve;
            if (handler == null) return null;

            foreach (DomainAssemblyResolveHandler single in handler.GetInvocationList())
            {
                // One handler declining, or throwing, must not stop the others from being asked.
                try
                {
                    var response = single(this, request);
                    if (response != null) return response;
                }
                catch (Exception)
                {
                    // Deliberately swallowed: a resolver that throws is treated as declining.
                }
            }
            return null;
        }

        internal void RaiseUnhandledException(string exceptionText, bool isTerminating)
            => UnhandledException?.Invoke(this, new DomainUnhandledExceptionEventArgs(exceptionText, isTerminating));

        internal void RaiseAssemblyLoad(string assemblyFullName)
            => AssemblyLoad?.Invoke(this, new DomainAssemblyLoadEventArgs(new AssemblyName(assemblyFullName)));

        // ---------------------------------------------------------------- lifetime

        private void OnProcessExited()
        {
            if (Interlocked.Exchange(ref _unloaded, 1) != 0) return;
            DomainRegistry.Remove(this);
            DomainUnloaded?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Asks the domain to exit, then kills it if it does not. Replaces the static
        /// <c>AppDomain.Unload(domain)</c>, which cannot be an extension method.
        /// </summary>
        public void Unload()
        {
            if (Interlocked.Exchange(ref _unloaded, 1) != 0) return;
            DomainRegistry.Remove(this);

            try
            {
                _controller.Shutdown();
            }
            catch (Exception)
            {
                // The connection dropping as the child exits is the expected case, not a failure.
            }

            _process.WaitForExitOrKill(_setup.UnloadTimeout);
            _process.Dispose();
            DomainUnloaded?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() => Unload();

        private void EnsureAlive()
        {
            if (Volatile.Read(ref _unloaded) != 0)
                throw new AppDomainUnloadedException(
                    $"Application domain '{FriendlyName}' has been unloaded.");

            if (_process.HasExited)
            {
                OnProcessExited();
                throw new AppDomainUnloadedException(
                    $"Application domain '{FriendlyName}' is no longer running: its process exited unexpectedly.");
            }
        }

        /// <summary>
        /// Turns a dead-connection failure into <see cref="AppDomainUnloadedException"/>, which is what
        /// callers of the classic API already handle. A child that crashes mid-call must not surface as
        /// an unrelated socket error.
        /// </summary>
        private object? Guarded(Func<object?> call)
        {
            try
            {
                return call();
            }
            catch (RemotingConnectionException)
            {
                // Only a connection failure is worth waiting on. A dispatch failure — "no object is
                // published at …" — arrives as a plain RemotingException and proves the domain is
                // alive, so it rethrows immediately rather than paying the grace period below.
                //
                // Deciding inside the handler rather than in a filter, because the answer needs that
                // short wait: the socket breaks before the process is observably gone.
                if (!_process.HasExitedWithin(DeathGrace)) throw;

                OnProcessExited();
                throw new AppDomainUnloadedException(
                    $"Application domain '{FriendlyName}' terminated while the call was in progress " +
                    $"(process {_process.ProcessId}).");
            }
        }

        /// <summary>How long to wait for a suspected death to become observable. See <see cref="Guarded"/>.</summary>
        private static readonly TimeSpan DeathGrace = TimeSpan.FromSeconds(1);

        /// <summary>
        /// <see cref="Guarded"/> for the construction calls, whose classic signature promises an object.
        /// A null answer means the child built nothing yet reported success; saying so here beats handing
        /// back a null the caller will dereference somewhere else entirely.
        /// </summary>
        private object GuardedInstance(Func<object?> call, string typeName)
            => Guarded(call) ?? throw new RemotingException(
                $"Application domain '{FriendlyName}' returned no instance when constructing '{typeName}'.");

        public override string ToString() => $"ChildAppDomain({FriendlyName}, pid {_process.ProcessId})";
    }

    /// <summary>A line written by a child domain.</summary>
    public sealed class DomainOutputEventArgs : EventArgs
    {
        public DomainOutputEventArgs(string line, bool isError)
        {
            Line = line;
            IsError = isError;
        }

        public string Line { get; }
        public bool IsError { get; }
    }

    /// <summary>An exception that went unhandled in a child domain.</summary>
    public sealed class DomainUnhandledExceptionEventArgs : EventArgs
    {
        public DomainUnhandledExceptionEventArgs(string exceptionText, bool isTerminating)
        {
            ExceptionText = exceptionText;
            IsTerminating = isTerminating;
        }

        /// <summary>
        /// The child's formatted exception. Text rather than an <see cref="Exception"/>: an arbitrary
        /// exception type may not be loadable in the parent.
        /// </summary>
        public string ExceptionText { get; }

        public bool IsTerminating { get; }
    }

    /// <summary>An assembly loaded in a child domain.</summary>
    public sealed class DomainAssemblyLoadEventArgs : EventArgs
    {
        public DomainAssemblyLoadEventArgs(AssemblyName loadedAssembly) => LoadedAssembly = loadedAssembly;

        public AssemblyName LoadedAssembly { get; }
    }
}
