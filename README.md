# Net4x.Runtime.Remoting

Bringing two .NET Framework-only capabilities to **.NET Standard 2.0**, **.NET 8** and **.NET 10**:

| Package | Replaces | What it gives you |
|---|---|---|
| **Net4x.Runtime.Remoting** | `System.Runtime.Remoting` | Cross-process objects: `MarshalByRefObject`, `RemotingConfiguration`, `ChannelServices`, leases, callbacks — over a modern transport and serializer |
| **Net4x.AppDomain** | `AppDomain.CreateDomain` | Isolated application domains, each one a real OS process |
| **Net4x.AppDomain.Host** | — | The program that *is* a domain. Carries no API; it deploys the host executable into your output folder. Required at runtime alongside `Net4x.AppDomain` |

Both are drop-in in shape, not in name-for-name identity. .NET Core removed the *implementations* but kept
some of the *type names* — `System.AppDomain`, `AppDomainSetup` and `System.Runtime.Remoting.ObjectHandle`
still exist and throw at runtime — so a few call sites must change. Every one of them is listed below.

---

## 1. Remoting

`AppDomain.CreateDomain`, `RemotingConfiguration.RegisterWellKnownServiceType` and friends compile on
modern .NET today and throw `PlatformNotSupportedException` when you run them. These packages make them
work.

### Before (.NET Framework)

```csharp
ChannelServices.RegisterChannel(new TcpChannel(9000), false);
RemotingConfiguration.RegisterWellKnownServiceType(
    typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

// client
var orders = (IOrderService)Activator.GetObject(
    typeof(IOrderService), "tcp://server:9000/orders.rem");
```

### After

```csharp
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;

ChannelServices.RegisterChannel(new TcpServerChannel("app", 9000), ensureSecurity: false);
RemotingConfiguration.RegisterWellKnownServiceType(
    typeof(OrderService), "orders.rem", WellKnownObjectMode.Singleton);

// client
ChannelServices.RegisterChannel(new TcpClientChannel(), ensureSecurity: false);
var orders = (IOrderService)RemotingServices.Connect(
    typeof(IOrderService), "tcp://server:9000/orders.rem");
```

`RemotingConfiguration.Configure("app.config")` still reads a `<system.runtime.remoting>` section, so
config-driven deployments keep working unchanged.

### What carries over unchanged

Server-activated objects (`Singleton`, `SingleCall`), client-activated objects, server-to-client
callbacks and events, `ref`/`out`, generic methods, overload resolution, properties and indexers,
exception marshalling with the original type and data, lifetime leases and sponsors, `CallContext`,
one-way calls.

`[Serializable]` DTOs travel as-is: private fields, `[NonSerialized]`, `ISerializable`,
`IObjectReference`, `IDeserializationCallback`, `[On*]` callbacks, surrogates, cycles and shared
references are all honoured. `BinaryFormatter` is never used — it throws on .NET 9+.

---

## 2. Application domains

`AppDomain.CreateDomain` cannot be revived: the CLR simply has no second domain to create. So a domain
becomes a **process**, and the isolation is stronger than the original — a child that stack-overflows or
calls `Environment.FailFast` cannot take the parent down.

### Before (.NET Framework)

```csharp
var domain = AppDomain.CreateDomain("plugin");
var plugin = (IPlugin)domain.CreateInstanceAndUnwrap("Acme.Plugin", "Acme.Plugin.Entry");
plugin.Run();
AppDomain.Unload(domain);
```

### After

```csharp
using System;      // extensions live in System, so no new using is needed

var domain = AppDomain.CurrentDomain.CreateChildDomain("plugin");
var plugin = (IPlugin)domain.CreateInstanceAndUnwrap("Acme.Plugin", "Acme.Plugin.Entry");
plugin.Run();
domain.Unload();
```

Only the two statics change — C# has no static extension methods. `CreateInstanceAndUnwrap`,
`DoCallBack`, `SetData`/`GetData`, `FriendlyName`, `BaseDirectory` and `IsDefaultAppDomain()` keep their
names and signatures.

---

## 3. The complete list of required source changes

Nothing else in your code needs to move.

### 3.1 Members on a class contract must be `virtual`

The CLR's transparent proxy intercepted *every* member. A generated proxy is a subclass, and a subclass
can only override virtual members — a non-virtual one would run **locally on the caller** and silently
return wrong results. Rather than allow that, proxy creation fails and names every offender.

```csharp
public class OrderService : MarshalByRefObject
{
    public virtual Order Get(int id) { ... }   // add 'virtual'
}
```

Two things to know: an implicit interface implementation is compiled as `virtual final`, which is just as
un-overridable — so it is reported too. And remoting an **interface** avoids the whole issue, because
interface slots are always intercepted. That is the recommended shape.

### 3.2 Client-activated objects need an explicit factory

`new Foo()` was routed through activation by the CLR. There is no hook for that off .NET Framework.

```csharp
var session = RemotingActivator.CreateInstance<Session>(userId);   // was: new Session(userId)
```

### 3.3 Domain creation and unload

```csharp
AppDomain.CurrentDomain.CreateChildDomain("worker")   // was: AppDomain.CreateDomain("worker")
domain.Unload()                                       // was: AppDomain.Unload(domain)
```

### 3.4 A few members could not keep their signature

`Assembly`, `AppDomainSetup` and evidence cannot cross a process boundary.

| Classic | Replacement |
|---|---|
| `AppDomainSetup` | `AppDomainSetup2` — same property names; the platform owns the original type on modern .NET |
| `domain.Load(name)` → `Assembly` | `domain.LoadAssembly(name)` → `AssemblyName` |
| `domain.GetAssemblies()` → `Assembly[]` | `domain.GetLoadedAssemblies()` → `AssemblyName[]` |
| `AssemblyResolve` returning `Assembly` | `AssemblyResolve` returning a path or raw bytes |
| `domain.SetupInformation` | `domain.Setup` |

Settings with no meaning off .NET Framework — `ShadowCopyFiles`, `LoaderOptimization`, evidence,
permission sets — are deliberately **not** declared. A property that silently does nothing is worse than
a compile error.

### 3.5 Suppress two obsoletion warnings

`MarshalByRefObject.InitializeLifetimeService` is `[Obsolete]` on modern .NET (SYSLIB0010), and
overriding it also raises CS0672. Both are harmless here — this library calls the override itself and
handles the `PlatformNotSupportedException` the base implementation throws.

```xml
<NoWarn>$(NoWarn);SYSLIB0010;CS0672</NoWarn>
```

---

## 4. What you gain over the originals

**Callbacks no longer need a reachable client.** Connections are symmetric and multiplexed, so a server
calling back into a client-supplied `MarshalByRefObject` sends the reverse call down the connection the
client already opened. No client listening port, and it works through NAT and firewalls. Classic remoting
required the client to register its own receiver channel and be externally addressable.

**Domain isolation is real.** A .NET Framework application domain shared a process, so a stack overflow
or a corrupt native heap killed everything. A child domain here is a separate process; the parent
observes `AppDomainUnloadedException` and carries on.

**Deserialization is filtered by default.** `TypeFilterLevel.Low` restricts reconstruction to safe-listed
types plus assemblies you allow explicitly, and a hard deny list blocks known gadget-chain entry points
at every level — including at `Full`, which .NET Framework did not do.

## 5. What you give up

* **No wire compatibility with unmodified .NET Framework peers.** Both ends must reference these
  packages. This was a deliberate trade: it is what allowed a clean protocol and a serializer that is not
  `BinaryFormatter`.
* **No AOT or full trimming.** Proxies are generated with `Reflection.Emit`.
* **No HTTP/SOAP channel, no `ContextBoundObject`, no context attributes.**
* **Domains cost more to start** — roughly 50–100 ms against about 1 ms. Pool and reuse them rather than
  creating one per unit of work.
* **A domain is not a security boundary.** Domains talk over loopback TCP with unguessable capability
  URIs, bound to `127.0.0.1`. That is hardening; another process running as the same user can still reach
  one. Do not use domains to isolate code you do not trust.

---

## 6. Installing

**Remoting only:**

```xml
<PackageReference Include="Net4x.Runtime.Remoting" Version="1.0.0" />
```

**Application domains — both packages are required:**

```xml
<PackageReference Include="Net4x.AppDomain" Version="1.0.0" />
<PackageReference Include="Net4x.AppDomain.Host" Version="1.0.0" />
```

`Net4x.AppDomain` is the API you compile against. `Net4x.AppDomain.Host` contains no API at all — it
delivers the host program, one process of which is started per domain. It has to be a separate package
because NuGet never copies a `tools/` folder into your output directory, and a bare executable in `lib/`
would arrive without the `runtimeconfig.json` that `dotnet exec` needs to start it. The host package
carries build targets that place the complete host at `tools/net8.0/` and `tools/net10.0/` **in your
output folder**, which is where the launcher looks.

Both builds are deployed and the launcher picks the one matching the runtime your application is on:
exact match, then the closest older build, then a newer one. A host older than its parent cannot load the
parent's assemblies at all, and the failure surfaces as a type-not-found for a type that is plainly there
— so if you hand-deploy the host, deploy the build for your own framework.

Reference `Net4x.AppDomain` alone and it compiles fine, then throws on the first `CreateChildDomain` with
a message listing every path it searched.

If your application is self-contained or single-file and the `dotnet` muxer cannot be located, point
`AppDomainSetup2.HostExecutable` at a host executable directly.

## 7. Repository layout

```
Net4x.Runtime.Remoting/        the remoting compatibility layer         (package)
Net4x.AppDomain/               process-backed application domains       (package)
Net4x.AppDomain.Host/          the program that IS a child domain       (package, no API)
Net4x.Runtime.Remoting.Tests/  144 tests, run against net8.0 and net10.0
Net4x.AppDomain.Tests/         49 tests, each spawning real processes, both frameworks
samples/Sample.Client|Server/  two-process remoting client and server
samples/Sample.AppDomain/      the AppDomain replacement, end to end
docs/                          status, spike results, plans
```

### Samples

**`samples/Sample.AppDomain`** — a single console application covering everything the classic
`AppDomain` was used for: running a plugin in an isolated domain, per-domain static state, `DoCallBack`,
`SetData`/`GetData`, domain inspection, and a plugin that hard-crashes its process while the host
application carries on. Each step prints PASS/FAIL and the exit code is the failure count.

```powershell
dotnet run --project samples\Sample.AppDomain -c Release
```

**`samples/Sample.Server` + `Sample.Client`** — two processes talking over remoting, including
server-to-client callbacks and client-activated objects.

```powershell
pwsh -File samples\run-cross-process-sample.ps1
```

### Verifying

```powershell
dotnet build Net4x.Runtime.Remoting.slnx -c Release
dotnet test  Net4x.Runtime.Remoting.Tests\Net4x.Runtime.Remoting.Tests.csproj    # 144, per framework
dotnet test  Net4x.AppDomain.Tests\Net4x.AppDomain.Tests.csproj                  # 49, per framework
pwsh -File   samples\run-appdomain-sample.ps1                                    # 24 checks, per framework
pwsh -File   samples\run-cross-process-sample.ps1                                # 17 checks, per framework
```

Each of these runs once per target framework — the test projects multi-target net8.0 and net10.0, and both
sample scripts loop over the two (`-Framework net8.0` runs a single one). That matters for the domain
tests in particular: a child domain runs the host build for its parent's framework, so testing one
framework leaves the other's host untested.

Every one of these starts real child processes and compares `Environment.ProcessId` across the boundary,
so they fail if anything is ever quietly served in-process.

See [docs/STATUS.md](docs/STATUS.md) for current state and known gaps.
