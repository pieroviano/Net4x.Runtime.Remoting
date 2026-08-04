# CLAUDE.md

Guidance for working in this repository.

## What this is

Two libraries that restore .NET Framework-only capabilities on .NET Standard 2.0 / .NET 8+:

* **Net4x.Runtime.Remoting** — a `System.Runtime.Remoting` compatibility layer. Keeps the public API,
  replaces the transport (framed duplex TCP) and the serializer (a `[Serializable]`-aware binary
  formatter), and substitutes `Reflection.Emit` proxies for the CLR's transparent proxies.
* **Net4x.AppDomain** — classic `AppDomain` isolation where each domain is a separate OS process,
  communicating over the remoting layer.

```
Net4x.Runtime.Remoting/        netstandard2.0;net8.0;net10.0   packable   RootNamespace = System.Runtime.Remoting
Net4x.AppDomain/               netstandard2.0;net8.0;net10.0   packable   RootNamespace = System
Net4x.AppDomain.Host/          net8.0;net10.0 exe              ships in tools/<tfm> of Net4x.AppDomain.Host
Net4x.Runtime.Remoting.Tests/  net8.0;net10.0 xunit            144 tests per framework
Net4x.AppDomain.Tests/         net8.0;net10.0 xunit            49 tests per framework, each spawns real child processes
samples/                       net8.0;net10.0                  Sample.Contracts / Sample.Server / Sample.Client / Sample.AppDomain
docs/                          STATUS.md, spikes/M0-results.md
```

Everything that is not netstandard2.0 multi-targets **net8.0 and net10.0**, and every verification step
below runs once per framework. Keep it that way when adding a project: a child domain runs the host build
matching its parent's framework, so dropping a framework from the host silently stops testing it.

## Build and verify

```powershell
dotnet build Net4x.Runtime.Remoting.slnx -c Debug
dotnet test  Net4x.Runtime.Remoting.Tests\Net4x.Runtime.Remoting.Tests.csproj
dotnet test  Net4x.AppDomain.Tests\Net4x.AppDomain.Tests.csproj
pwsh -File   samples\run-cross-process-sample.ps1        # exit code 0 = all checks passed
pwsh -File   samples\run-appdomain-sample.ps1            # exit code 0 = all checks passed
```

Run all five before claiming a change works, and let each one run every framework — the test projects
multi-target, and both sample scripts loop over net8.0 and net10.0 by default (`-Framework net8.0` runs
one). A domain test only exercises the host build for its own framework, so testing net10.0 alone leaves
the net8.0 host untested while still shipping it.

The unit tests alone will not catch a broken cross-process path: the samples and the domain tests are the
ones that start real processes, and the cross-process sample is the only thing that puts the contract in
a third assembly — which is what catches an over-strict change to type or method resolution.

## Non-obvious constraints

These caused real bugs during development. Verify before assuming otherwise.

### The domain host must be at least as new as its parent

A child process cannot load an assembly built for a newer runtime than its own, and the symptom names
nothing useful: the assembly loads at metadata level and `Assembly.GetType` returns `null`, so you get
`Type 'X' was not found in assembly 'Y'` for a type that is obviously in it. This is what happens if the
host staged under `tools/<tfm>` is a stale build for an older framework than the parent.

So: the host multi-targets, `HostLocator` picks the `tools/<tfm>` build matching the running runtime
(exact, then closest older, then newer), and `DomainController` resolves types with `throwOnError: true`
so the real load failure is named. Every project that stages the host copies it from
`bin/$(Configuration)/$(TargetFramework)` into `tools/$(TargetFramework)` — never a fixed moniker.

### MSBuild global properties leak into the staged host build

`Net4x.AppDomain.Tests` and `Sample.AppDomain` build the host through an `<MSBuild>` task. An inner build
of a multi-targeted project passes its own `TargetFramework` down as a *global* property, and the task
inherits it — which restricts the host's `Restore` to that one framework and leaves a single-framework
`project.assets.json` that fails every other inner build with `NETSDK1005`. `RemoveProperties="TargetFramework"`
on those tasks is what prevents it; the staging targets are also conditioned on `'$(TargetFramework)' != ''`
so they run per-framework rather than in the outer build, where the property is empty.

### Type names the platform already owns

`System.AppDomain`, `System.AppDomainSetup`, `System.AppDomainUnloadedException` and
`System.Runtime.Remoting.ObjectHandle` **exist** on the target frameworks and must never be redefined —
doing so produces `CS0433` in consumer code. `CrossAppDomainDelegate` and `AppDomainInitializer` are
absent on both and are declared here. Everything else under `System.Runtime.Remoting.*` is free.
Measured results: `docs/spikes/M0-results.md`.

### A proxy can only intercept overridable members

`IsVirtual` alone is **not** the test — an implicit interface implementation is compiled `virtual final`
and cannot be overridden either. Use `ProxyFactory.IsOverridable` (virtual && !final).

A non-overridable member cannot be guarded: `DefineMethodOverride` against a non-virtual method fails at
`CreateTypeInfo()` with `TypeLoadException`, and a `new` member is never reached through a base-typed
reference. So the factory rejects the contract at creation time and names every offender. Interface slots
are separately re-implemented, so interface-typed calls are always intercepted even when the class member
is sealed.

### Reflection.Emit is not in netstandard2.0

`AssemblyBuilder`, `TypeBuilder`, `ILGenerator`, `OpCodes` and `ArrayPool<T>` all need explicit
`PackageReference`s on that TFM. Already wired in `Net4x.Runtime.Remoting.csproj`.

### Types that cannot cross a process boundary

`Assembly`, `AppDomainSetup`, evidence, and — less obviously — **`AssemblyName`**, whose `GetObjectData`
throws `PlatformNotSupportedException` off .NET Framework. Marshal assembly identities as `string` full
names and rebuild them on the far side.

`MarshalByRefObject.InitializeLifetimeService` and `GetLifetimeService` throw
`PlatformNotSupportedException`, including when an override calls `base`. `LifetimeServices.GetLease`
calls the override itself and catches that.

### Emitted method bodies

Always `box` into `object[]` and `unbox.any` out. `unbox.any` behaves like `castclass` for reference
types, so it is the only form that is also correct for generic parameters. A generic method's table entry
is the **open definition**; close it at the call site with `ProxyRuntime.CloseGenericMethod`, or the
server receives an unbound `T` whose parameter types have no resolvable names.

### Type names in the wire format

The assembly qualifier goes **after** any array / byref / pointer suffix. `System.Int32, Asm[]` resolves
back to `int`, not `int[]` — this silently corrupted every array payload until it was fixed. See
`TypeNameHelper.AppendTypeName`.

### Callback routing

A peer with no receiver channel marshals objects under a bare uri with no scheme, so there is nothing to
dial. `ConnectionContext` publishes the connection a call arrived on, and such a reference binds its
calls back to it. A reference that *does* carry a channel url is dialed normally, so a third-party
reference is not misrouted. This is what lets clients receive callbacks with no listening port.

### Windows argument quoting

A path argument ending in `\` escapes its own closing quote and swallows everything after it. Use
`DomainProcess.Quote`, which doubles the trailing backslash run.

### stdout in the domain host is a protocol

`Net4x.AppDomain.Host` prints exactly one `READY <port> <uri>` line. Host diagnostics go to **stderr**;
a stray `Console.WriteLine` before the handshake breaks domain startup.

## Conventions

* **Comments explain *why*, never *what*.** Most comments here record a constraint that is not visible
  from the code — a platform limitation, or the reason an obvious alternative does not work. Match that.
* **Fail loudly at the earliest point.** The recurring theme: a silent wrong answer is worse than an
  exception. Proxy creation rejects un-interceptable contracts; the deserializer rejects cycles it cannot
  reconstruct; `HostLocator` reports every path it tried.
* **Error messages name the fix.** Include the offending type or member and what to do about it.
* Nullable reference types are enabled in the libraries, disabled in tests and samples.
* Tests disable xunit parallelisation — both libraries keep process-wide state (registered channels,
  identity tables).

## Build infrastructure caveat

`Directory.Nuget.Props` is **generated** by the `Net4x.NuGetUtility` tooling, which also rewrites the
`.csproj` files. It has twice stripped `ProjectReference` items that the build needs — if compilation
suddenly fails with "type or namespace does not exist", check whether a project reference vanished.

`Directory.Build.Props` carries a hand-written guard against the tooling emitting a malformed
`VersionPrefix` (it produced `..0`, which fails restore for every project). Do not remove it without
checking what the generated value is.

Because the tooling removes build-ordering `ProjectReference`s, `Net4x.AppDomain.Tests` builds the domain
host with an explicit `<MSBuild>` task rather than a reference.

## Documentation

* `README.md` — how to replace the .NET Framework-only features, with every required source change.
* `docs/STATUS.md` — current state, verified results, bugs found and fixed. Update after material work.
* `docs/spikes/M0-results.md` — measured platform behaviour. The source of truth for the constraints
  above; re-measure rather than assume, and record the measurement rather than the conclusion.
* `docs/deviations.md` — every place this behaves differently from .NET Framework remoting, and
  whether that was forced by the platform or chosen. Referenced from the source at each point it
  matters, so a new deviation needs an entry here as well as a comment.
* `docs/CODE-REVIEW.md` — findings from the last full review, with what was fixed and what was
  deliberately left.

The original `IMPLEMENTATION-PLAN.md` files each library was built from are not in the repository.
Their decisions live in `docs/STATUS.md` ("Design decisions made during implementation") and in
`docs/deviations.md`; do not cite the plans.
