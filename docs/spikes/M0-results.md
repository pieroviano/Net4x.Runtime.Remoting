# M0 spike results — measured platform behaviour

Every constraint the libraries are built on is written down here as a **measurement**, not an
assumption. Re-run the measurements rather than trusting this file if a target framework changes.

Last measured **2026-07-30** on **.NET 8.0.28**, Windows 11 (10.0.26200), SDK 10.0.301.

Method: a console program referencing the Release binaries, reflecting over the running framework.
Each section below shows the program's actual output.

---

## Spike 0.1 — type names the platform already owns

Redefining a type the framework already declares produces `CS0433` ("the type exists in both …") in
*consumer* code, not in this repository, so it cannot be caught by building the libraries alone.

```
System.AppDomain                                         EXISTS in System.Private.CoreLib
System.AppDomainSetup                                    EXISTS in System.Private.CoreLib
System.AppDomainUnloadedException                        EXISTS in System.Private.CoreLib
System.AppDomainInitializer                              absent
System.CrossAppDomainDelegate                            absent
System.Runtime.Remoting.ObjectHandle                     EXISTS in System.Private.CoreLib
System.Runtime.Remoting.RemotingException                absent
System.Runtime.Remoting.ObjRef                           absent
System.MarshalByRefObject                                EXISTS in System.Private.CoreLib
System.ContextBoundObject                                EXISTS in System.Private.CoreLib
System.Runtime.Remoting.Proxies.RealProxy                absent
System.Runtime.Remoting.Messaging.CallContext            absent
```

**Consequences.**

* `AppDomain`, `AppDomainSetup`, `AppDomainUnloadedException` and `ObjectHandle` must never be
  declared here. `AppDomainSetup` is why the settings type is named `AppDomainSetup2`: the platform's
  has a read-only `ApplicationBase` and no public constructor, so it cannot be reused either.
* `CrossAppDomainDelegate` and `AppDomainInitializer` are absent and are declared here.
* Everything else under `System.Runtime.Remoting.*` is free, including `ObjRef`, `RemotingException`
  and `CallContext`.
* `MarshalByRefObject` and `ContextBoundObject` exist but are hollow — see 0.3 and 0.4.

## Spike 0.2 — a proxy can only intercept an overridable member

Emitting an override of a non-virtual method and creating the type:

```
CreateTypeInfo threw TypeLoadException: Method 'NotVirtual' on type 'Sub' from assembly 'M0Probe,
Version=0.0.0.0, Culture=neutral, PublicKeyToken=null' must be virtual to implement a method on an
interface or super type.
```

**Consequences.** A non-overridable member cannot even be given a throwing guard: the failure lands
at `CreateTypeInfo()`, not at the `DefineMethodOverride` call, and a `new` member is never reached
through a base-typed reference. `ProxyFactory` therefore rejects the contract at creation time and
names every offender.

`IsVirtual` alone is **not** the test. C# compiles an implicit interface implementation as
`virtual final`, which cannot be overridden either — hence `ProxyFactory.IsOverridable`, which is
`IsVirtual && !IsFinal`. Interface slots are separately re-implemented, so an interface-typed call is
intercepted even when the class member is sealed.

## Spike 0.3 — no hook for construction-time activation

`ContextBoundObject` exists, but `System.Runtime.Remoting.Proxies.RealProxy` and the surrounding
activation machinery do not. On .NET Framework the CLR routed `new Foo()` through remoting's
activation services when `Foo` was registered with `RegisterActivatedClientType`. Nothing off .NET
Framework provides that interception point.

**Consequence.** Client-activated objects are the one API with no drop-in equivalent. Call sites
change from `new Session(userId)` to `RemotingActivator.CreateInstance<Session>(userId)`.

## Spike 0.4 — MarshalByRefObject lifetime members throw

```
InitializeLifetimeService: threw PlatformNotSupportedException
GetLifetimeService       : threw PlatformNotSupportedException
override calling base    : threw PlatformNotSupportedException
```

The third line is the one that matters: an override that calls `base.InitializeLifetimeService()`
throws too, so a class following the classic pattern cannot simply be left alone.

**Consequence.** `LifetimeServices.GetLease` calls the object's override itself and catches
`PlatformNotSupportedException`, falling back to the configured defaults. A class that returns its own
lease is honoured; one that defers to base still works.

## Types that cannot cross a process boundary

```
AssemblyName.GetObjectData: threw PlatformNotSupportedException
Assembly is [Serializable]: False
AssemblyName is [Serializable]: False
```

**Consequence.** Assembly identities are marshalled as `string` full names and rebuilt on the far
side. This is why `IDomainController.LoadAssembly` returns `string` and `ChildAppDomain.LoadAssembly`
reconstructs the `AssemblyName`. `Assembly`, `AppDomainSetup` and evidence cannot cross either, which
is what the `ChildAppDomain` replacements in [deviations.md](../deviations.md) exist for.

## Spike 0.5 — Reflection.Emit and ArrayPool are not in netstandard2.0

On .NET 8 everything needed is in the platform:

```
AssemblyBuilder : System.Private.CoreLib
ILGenerator     : System.Private.CoreLib
ArrayPool<byte> : System.Private.CoreLib
AssemblyBuilder.Save present: False
```

On **netstandard2.0** they are not part of the reference set, and `AssemblyBuilder`, `TypeBuilder`,
`ILGenerator`, `OpCodes` and `ArrayPool<T>` each need an explicit `PackageReference`
(`System.Reflection.Emit`, `System.Reflection.Emit.ILGeneration`, `System.Buffers`). These are wired
into `Net4x.Runtime.Remoting.csproj` under a `'$(TargetFramework)' == 'netstandard2.0'` condition;
the netstandard2.0 leg of the build failing to compile is what verifies it.

`AssemblyBuilder.Save` is absent on .NET 8 — a dynamic assembly cannot be persisted. (.NET 9 adds
`PersistedAssemblyBuilder`.) This is why the `ExecuteAssembly` tests need a real fixture project
rather than an assembly emitted at test time.

## Observations added since the original spikes

### ILGenerator normalises short-form opcodes

`ILGenerator.Emit(OpCode, int)` writes a four-byte operand, which would be wrong for `ldarg`
(`InlineVar`, two bytes). It is not: the emitted body for a two-argument proxy method is

```
18 8D 07 00 00 01 0A 06 16 03 8C 08 00 00 01 A2 06 17 04 8C 08 00 00 01 A2 …
```

`18` is `ldc.i4.2` and `03`/`04` are `ldarg.1`/`ldarg.2` — the short forms. `ILGenerator` picks them,
so `Emit(OpCodes.Ldarg, i + 1)` is safe and the bodies contain no stray padding.

### The recursive reader is bounded by the stack

Deserializing nested single-element arrays overflowed the stack at 50 000 levels from a 250 KB
payload — a process kill that no handler can catch. 1 000 levels completed normally. This is what
`RemotingConfiguration.MaxGraphDepth` (default 128) exists to bound; see
[deviations.md](../deviations.md).
