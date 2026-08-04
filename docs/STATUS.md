# Implementation status

Last verified 2026-08-04, from a clean build (all `bin`/`obj` deleted first). 0 errors, 0 warnings.
Everything that is not `netstandard2.0` multi-targets **net8.0 and net10.0**, and every row below was run
against both.

| Suite | Result |
|---|---|
| `Net4x.Runtime.Remoting.Tests` | **144 passed / 0 failed**, per framework |
| `Net4x.AppDomain.Tests` | **49 passed / 0 failed**, per framework (each spawns real child processes) |
| Cross-process remoting sample | **17 checks passed / 0 failed**, per framework |
| AppDomain replacement sample | **24 checks passed / 0 failed**, per framework |

Three packages build and pack from a clean tree: `Net4x.Runtime.Remoting`, `Net4x.AppDomain`,
`Net4x.AppDomain.Host`.

### Packaging note

`Net4x.AppDomain.Host` is its own package because NuGet never copies a `tools/` folder into a consumer's
output directory, and a bare executable in `lib/` arrives without the `runtimeconfig.json` that
`dotnet exec` needs. The host package therefore carries `build/*.targets` which copy the complete host
into the consumer's output at `tools/<tfm>/`, where `HostLocator` looks — every framework the host was
built for, not one, because the launcher has to pick the build matching the consumer's runtime. **A consumer needs both
`Net4x.AppDomain` and `Net4x.AppDomain.Host`**; with only the former, compilation succeeds and the first
`CreateChildDomain` throws with the list of paths searched. Verified by building a throwaway consumer
project against the local feed and inspecting its output directory.

Packing the host required `BuildOutputTargetFolder=tools` plus
`TargetsForTfmSpecificContentInPackage`. `IncludeBuildOutput=false` suppresses TFM-specific content
processing entirely, and a static `<None Include="$(OutputPath)**\*"/>` is globbed before the build
produces anything — either one yields NU5017 on a clean tree.

---

## Cross-process communication — verified

This was the primary acceptance criterion. `samples/run-cross-process-sample.ps1` starts
`Sample.Server.exe` and `Sample.Client.exe` as **two separate OS processes** talking over a real TCP
socket, and asserts each behaviour. Latest run:

```
  PASS  simple call returns a value
  PASS  decimal survives the wire
  PASS  DateTime survives with its Kind
  PASS  private field round-trips
  PASS  call executed in the server process        <- proves it is not an in-process shortcut
  PASS  out parameter comes back
  PASS  ref parameter comes back
  PASS  generic method (string)
  PASS  generic method (int)
  PASS  server exception propagates with type and message
  PASS  subscribe returned an id
  PASS  server called back into the client during Subscribe
  PASS  server pushed a later callback
  PASS  callback carried the pushed payload
  PASS  client-activated object keeps per-client state
  PASS  client-activated constructor argument was honoured
  PASS  each activation is a distinct instance

ALL CHECKS PASSED
```

The `call executed in the server process` check compares `Environment.ProcessId` across the boundary, so
it fails if the call were ever served locally.

**The client registers no receiver channel at all** — only `TcpClientChannel`. Server-to-client callbacks
still work because the connection is symmetric and multiplexed: the reverse call travels back down the
connection the client opened. See "Callback routing" below.

Run them yourself:

```powershell
pwsh -File samples/run-cross-process-sample.ps1
pwsh -File samples/run-appdomain-sample.ps1
```

---

## What works today

| Area | State |
|---|---|
| WKO / SAO — `Singleton` and `SingleCall` | done, verified in-process and cross-process |
| Client-activated objects (CAO) | done, via `RemotingActivator.CreateInstance<T>` |
| Server → client callbacks | done, cross-process verified, no client listening port needed |
| `ref` / `out` parameters | done |
| Generic methods | done |
| Overload resolution by full signature | done |
| Properties and indexers | done |
| Exception marshalling (type, message, custom data) | done |
| `[Serializable]` graph serialization, private fields, `[NonSerialized]` | done |
| `ISerializable`, surrogates, `IObjectReference`, `IDeserializationCallback`, `[On*]` callbacks | done |
| Cycles and shared references | done |
| Arrays: SZ, jagged, multi-dimensional, non-zero lower bound | done |
| `TypeFilterLevel.Low` default + gadget deny list | done |
| TCP channel: framed, duplex, multiplexed, pooled | done |
| TLS on the TCP channel (`TcpChannelSecurity`) | done |
| IPC channel over named pipes (`IpcChannel`) | done |
| Custom sink chains (`IClientSinkProvider` / `IServerSinkProvider`) | done, message level — see deviations |
| `.config` `<system.runtime.remoting>` parsing | done |
| Leases, sponsors, `ClientSponsor`, lease reaper | done |
| `CallContext` logical/thread data | done, flow across the wire verified |
| One-way calls (`[OneWay]`) | done |

## Not done yet

| Area | Notes |
|---|---|
| HTTP / SOAP channel | **out of scope, deliberately.** SOAP serialization has no supported equivalent off .NET Framework, and `ref="http"` throws naming `tcp` and `ipc` as the alternatives |
| Byte-level sink chains (`IClientChannelSink`) | out of scope: it would make the wire format a public contract. Message-level sinks cover what sinks are used for — see `docs/deviations.md` |
| Roslyn analyzers NRR001–NRR004 | not started. Only NRR002 is specified anywhere (a code comment in `RemotingActivator`); NRR001, NRR003 and NRR004 are named but never defined, so the rule set needs designing before it can be built |
| Parity harness (net472 vs net8) | not started. `net472` reference assemblies are present on the build machine, so it is buildable; it needs a shared contract assembly and a test body run twice, once against real `System.Runtime.Remoting` |
| Named-pipe ACLs | the pipe uses default security. `PipeSecurity` is a separate package on both TFMs |

---

## Design decisions made during implementation

### Callback routing

A client with no receiver channel marshals an object under a bare uri with no scheme, so the server has
nothing to dial. `ConnectionContext` publishes the connection a call arrived on for the duration of its
dispatch; `ObjRefMarshaller` binds such a reference to that connection, and `ConnectionBoundSink` sends
its calls back down it.

A reference that *does* carry a channel url is dialed normally — so a third-party reference (A hands B a
reference to C) is not mistakenly routed through the A↔B connection.

### `RemotingActivator.CreateInstanceAt` is not an overload

`CreateInstance<T>(params object[] args)` and `CreateInstance<T>(string url, params object[] args)`
cannot coexist: `CreateInstance<Cart>("owner")` binds to the url overload and silently treats a
constructor argument as an endpoint address. The sample hit this immediately. The url-taking form is
named `CreateInstanceAt`.

### `IActivationService.Activate` returns `object`, not `ObjRef`

`ObjRef` implements `IObjectReference`, so the deserializer has already replaced it with a proxy by the
time the client sees the return value. A declared return type of `ObjRef` can never be satisfied.

### Non-virtual member handling

Three layers, in order of preference:

1. **Reject at proxy-creation time**, naming every offender. A non-overridable member cannot be guarded:
   `DefineMethodOverride` against a non-virtual method fails at `CreateTypeInfo()` with
   `TypeLoadException` (spike 0.2), and a `new` member is never reached through a base-typed reference.
2. **Re-implement interface slots** even when the class implements them non-virtually, so calls through
   an interface-typed reference are always intercepted. This matters because C# compiles an implicit
   interface implementation as `virtual final` — `IsVirtual` alone is not a sufficient check.
3. **Emit a throwing guard** for members that *can* be overridden but cannot be remoted (unserializable
   signature). These fail with `InvalidOperationException` naming the offending type, rather than
   failing deep on the far side.

The sample caught a real instance of (1): `ShoppingCart.Owner` was a non-virtual auto-property.

---

## Bugs found and fixed during implementation

| Bug | Impact | Where |
|---|---|---|
| Array type names built as `System.Int32, Asm[]` — suffix after the assembly qualifier | `int[]` resolved back to `int`; every array-typed payload corrupted | `TypeNameHelper.AppendTypeName` |
| Proxy passed the **open** generic definition, losing type arguments | every generic method call failed server-side with an unresolvable signature | `ProxyFactory.EmitMethod` + `ProxyRuntime.CloseGenericMethod` |
| `IsVirtual` used as the interceptability test | sealed overrides and implicit interface implementations passed the check, then ran locally | `ProxyFactory.IsOverridable` |
| `CreateInstance<T>(string, …)` overload capture | constructor argument silently used as an endpoint url | `RemotingActivator` |
| `Activate` declared as returning `ObjRef` | `InvalidCastException` on every client activation | `IActivationService` |

---

---

## Net4x.AppDomain — process-backed application domains

All 49 tests start real child processes; none of them can pass in-process.

| Capability | State |
|---|---|
| `CreateChildDomain` / `Unload` / `Dispose`, idempotent | done |
| Domain runs in a separate process (asserted by comparing process ids) | done |
| Isolated static state per domain | done |
| `CreateInstanceAndUnwrap`, typed and classic signatures, ctor arguments | done |
| `[Serializable]` payloads across the boundary, private fields included | done |
| Exception marshalling from the child | done |
| **Crash isolation** — `Environment.FailFast` in a child leaves the parent healthy | done |
| `DoCallBack` with a static delegate; closures rejected with an explanation | done |
| `SetData` / `GetData`, plus `InitialData` seeded before startup | done |
| Assembly probing from `ApplicationBase` / `PrivateBinPath`, parent fallback resolver | done |
| `LoadAssembly`, `GetLoadedAssemblies` | done |
| `ExecuteAssembly` — entry point runs in the child, arguments and exit code round-trip | done |
| Orphan prevention: child watches the parent and exits with it | done |
| Forwarded events: `UnhandledException`, `AssemblyLoad`, `OutputReceived` | done |
| 8 concurrent domains; 100 concurrent calls multiplexed into one domain | done |

### Testing the forwarded events and `ExecuteAssembly`

The three events reach the parent by two different routes, and the tests separate them:
`OutputReceived` rides the child's redirected stdio, while `UnhandledException` and `AssemblyLoad` are
remoting calls *back* into a parent that registers no receiver channel — so those two also stand as
coverage for callback routing over the connection the parent opened.

`AssemblyLoad` is made deterministic by subscribing before the first activation: the child has not
loaded the test assembly until something in it is constructed. The `UnhandledException` test throws on
a background thread after a short delay, so the originating call's reply reaches the parent before the
process dies — an unhandled exception terminates a .NET Core process, and the event has to arrive from
inside the dying one.

`ExecuteAssembly` needs a real assembly with a real entry point, which the test assembly cannot supply:
`Reflection.Emit` cannot persist an assembly on .NET Core, and the test assembly's own entry point belongs
to the VSTest runner. `Net4x.AppDomain.Tests.Runnable` is therefore a separate one-file exe, staged
into the test output directory by `Net4x.AppDomain.Tests.csproj` the same explicit `<MSBuild>` way as
the domain host, and for the same reason — a `ProjectReference` would not survive the next NuGet
tooling rewrite. It prints its own process id, so the test can prove the entry point ran in the child
rather than in the caller, and returns the exit code named by its first argument, so arguments and
return value are both observable from the parent.

Each of these tests was checked against a mutation: disabling the two `Install*Forwarding` calls in the
host fails the three event tests, and short-circuiting `DomainProcess.Record` fails both
output-dependent ones.

### Changes this required in the remoting layer

| Change | Why |
|---|---|
| `TcpServerChannel.BindAddress` | A domain must bind loopback only; the channel bound `IPAddress.Any` |
| Static delegates in the serializer | `DoCallBack`'s canonical use is a static method; only MBR-targeted delegates were supported |
| Delegate types allowed on the dedicated delegate path | The gadget-chain deny list blocked every delegate, including legitimate ones |
| `ProxyFactory.CanProxy` + fallback to interfaces | A sealed or non-public server type now resolves to one of its interfaces instead of failing the call |
| `RemotingConfiguration.TypeFilterLevel` made public | Domains need to set the level; it was internal |

### Additional bugs found and fixed

| Bug | Impact |
|---|---|
| Trailing `\` in a quoted path argument escaped the closing quote | The child's probe path was garbage, so no worker assembly could be loaded |
| `AssemblyName` marshalled directly | `GetObjectData` throws `PlatformNotSupportedException` off .NET Framework — assembly identities now travel as strings |
| Parent rejected worker replies at `TypeFilterLevel.Low` | `CreateInstanceAndUnwrap` now allows the worker assembly's types in the parent |
| `HostLocator` and every staging target hard-coded `tools/net8.0` | Moving the tests to net10.0 left them launching the net8.0 host, which cannot load a net10.0 assembly. `Assembly.GetType` returned `null`, so all 24 activation tests failed with "type not found in assembly" for types that were plainly there. The host now multi-targets, `HostLocator` picks the `tools/<tfm>` build matching the running runtime, and `DomainController` resolves with `throwOnError: true` so the real load failure is named |
| `<MSBuild>` staging tasks inherited `TargetFramework` as a global property | An inner build restricted the host's `Restore` to one framework; the resulting single-framework `project.assets.json` then failed every other inner build with NETSDK1005. Fixed with `RemoveProperties="TargetFramework"` |

### Known gaps

* Named-pipe transport (would remove the loopback port and give an ACL-backed boundary) — the strongest
  candidate for the next iteration.
* `net472` host, domain pooling, per-domain resource governance.

---

## Verification commands

```powershell
dotnet build Net4x.Runtime.Remoting.slnx -c Release                            # everything, both TFMs
dotnet test  Net4x.Runtime.Remoting.Tests/Net4x.Runtime.Remoting.Tests.csproj  # 144 tests
dotnet test  Net4x.AppDomain.Tests/Net4x.AppDomain.Tests.csproj                # 49 tests, real processes
pwsh -File   samples/run-cross-process-sample.ps1                              # 17 cross-process checks
pwsh -File   samples/run-appdomain-sample.ps1                                  # 24 domain checks
```

All five, every time, and each one runs both frameworks: the test projects multi-target, and the sample
scripts loop over net8.0 and net10.0 unless given `-Framework`. A domain test only exercises the host
build for its own framework, so running one framework leaves the other's host untested. The unit tests alone cannot catch a broken cross-process path, and the
cross-process sample is the only thing that puts the contract in a third assembly — which is what
catches an over-strict change to type or method resolution.
