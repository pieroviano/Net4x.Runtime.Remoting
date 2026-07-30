# Deviations from .NET Framework remoting

Every place these libraries behave differently from `System.Runtime.Remoting` on .NET Framework, and
why. Referenced from the source at each point it matters.

Three kinds appear here:

* **Forced** — the platform does not offer what .NET Framework offered. Measured in
  [spikes/M0-results.md](spikes/M0-results.md).
* **Deliberate** — we could have matched the old behaviour and chose not to, because the old
  behaviour was unsafe or worse.
* **Not implemented** — in scope, not built yet. Listed in [STATUS.md](STATUS.md) rather than here.

---

## Object model and API shape

### `AppDomain` members that cannot cross a process boundary — *forced*

A child domain is a separate process, so anything whose signature involves a non-marshallable type
needs a replacement. `Assembly`, `AppDomainSetup`, `AssemblyName` and evidence all fall in that class
(0.1 and "types that cannot cross" in the spike results).

| Classic | Here | Why |
|---|---|---|
| `AppDomain.CreateDomain(name)` | `AppDomain.CurrentDomain.CreateChildDomain(name)` | C# has no static extension methods |
| `AppDomain.Unload(domain)` | `domain.Unload()` | same |
| `AppDomainSetup` | `AppDomainSetup2` | the platform's own `AppDomainSetup` exists, with a read-only `ApplicationBase` and no public constructor |
| `Load(...)` returning `Assembly` | `LoadAssembly(...)` returning `AssemblyName` | `Assembly` cannot be marshalled |
| `GetAssemblies()` returning `Assembly[]` | `GetLoadedAssemblies()` returning `AssemblyName[]` | same |
| `AssemblyResolve` returning `Assembly` | `AssemblyResolve` returning a path or bytes | same; the child does the loading |
| `UnhandledException` carrying an `Exception` | carries formatted text | an arbitrary exception type may not be loadable in the parent |
| — | `domain.Release(instance)` | new: a domain holds every worker it hands back, and needs a way to be told it can stop |

Classic properties with no meaning off .NET Framework — `ShadowCopyFiles`, `LoaderOptimization`,
evidence, permission sets — are deliberately **not** declared. A settable property that silently does
nothing is a latent bug; a compile error is a prompt to think about what the code actually needed.

### Client-activated objects need an explicit call — *forced*

`new Foo()` cannot be intercepted (spike 0.3). Registered client-activated types are constructed with
`RemotingActivator.CreateInstance<Foo>(args)` instead.

`CreateInstanceAt` is a separate name rather than an overload: with both present,
`CreateInstance<Cart>("owner")` binds to the url-taking overload and silently treats a constructor
argument as an endpoint address.

`IActivationService.Activate` returns `object`, not `ObjRef`. `ObjRef` implements `IObjectReference`,
so the deserializer has already replaced it with a proxy by the time the caller sees it — a declared
return type of `ObjRef` could never be satisfied.

### A contract must be overridable — *forced*

A generated proxy is a subclass, and only `virtual` non-`final` members can be intercepted (spike
0.2). .NET Framework's transparent proxies had no such limit: the CLR intercepted everything.

`ProxyFactory` rejects a contract whose public members cannot be overridden, naming each one, unless
the type opts out with `[RemotingProxyOptions(NonVirtualMembers = NonVirtualMemberHandling.RunLocally)]`.
Interface slots are re-implemented regardless, so an interface-typed reference is always intercepted.

### `ObjRef.URI` holds the full url — *deliberate*

.NET Framework put the path-only object uri in `URI` and left channel resolution to `ChannelInfo`.
Here `URI` is the whole `tcp://host:port/objectUri`, which removes a class of channel-resolution
ambiguity. `ChannelInfo` still carries the channel urls for API compatibility.

### Envoy sinks are pass-through — *not implemented*

`IEnvoyInfo` and `GetEnvoyChainForProxy` exist and round-trip, but no envoy sink is invoked. Custom
sink chains generally are unimplemented: only the terminal formatter/transport sink exists.

### Type names travel without version, culture or public key token — *deliberate*

Peers are expected to be recompiled together. Version-qualified names are the single most common
cause of "type not found" between two sides on slightly different builds.

---

## Transport

### The connection is symmetric and multiplexed — *deliberate improvement*

.NET Framework required a client that wanted callbacks to register its own receiver channel and be
externally addressable — a firewall problem and a NAT problem. Here one framed duplex connection
carries calls in both directions, correlated by id, so a server calls back into a client-supplied
`MarshalByRefObject` over the connection the client already opened.

A client with no receiver channel marshals objects under a bare uri with no scheme, so there is
nothing to dial. `ConnectionContext` publishes the connection a call arrived on, and a reference with
no dialable url binds its calls back to it. A reference that *does* carry a channel url is dialed
normally, so a third-party reference — A hands B a reference to C — is not misrouted through the A↔B
connection.

### One thread per in-flight call — *forced by the sink contract*

`IMessageSink.SyncProcessMessage` is synchronous, so a caller blocks a thread until the reply
arrives, and each incoming request is dispatched on a pool thread. A call graph that bounces between
processes therefore consumes a thread per hop. The thread pool injects new threads at roughly one per
500 ms once saturated, which shows up as calls that take seconds and then recover.

Deployments with deep callback chains should raise `ThreadPool.SetMinThreads`. Restructuring the
pipeline around `async` would mean abandoning the `IMessageSink` shape that makes this a compatibility
layer.

### TLS replaces `secure="true"` — *forced*

.NET Framework's tcp channel had `secure="true"`, which meant SSPI/Negotiate — Windows
authentication, not TLS. There is no portable equivalent, so encryption is deliberately different and
deliberately named differently: `TcpChannelSecurity`, a server certificate, and the ordinary
certificate validation every other .NET client does.

```csharp
server.Security = TcpChannelSecurity.ForServer(certificate);
client.Security = TcpChannelSecurity.ForClient("service.example.com");
```

A client that cannot chain the certificate — a self-signed one in a closed deployment — opts out with
`ForClientWithoutValidation()`, which is a named setting rather than a validation callback that
returns true, because the latter is the most common way TLS gets silently disabled.

The transport is stream-based, so this is genuinely a layer: an `SslStream` in front of the socket,
invisible above it. Plaintext remains the default, as it was.

### The ipc channel is a named pipe — *deliberate*

`IpcChannel` speaks the same framed protocol over `NamedPipeClientStream`/`NamedPipeServerStream`,
with urls of the form `ipc://portName/objectUri`. It is the better choice for same-machine work: no
port means nothing is reachable from off the machine, and nothing can collide with or be pre-empted by
another process binding the same port.

The pipe is created with default security — on Windows, the creating user and administrators.
Explicit ACLs are not wired up, because `PipeSecurity` lives in a separate package on both target
frameworks and taking a dependency to express the default would be a poor trade.

### Sink chains are message-level only — *deliberate*

.NET Framework had two chains: `IMessageSink` for messages, and `IClientChannelSink` for the raw bytes
underneath, joined by a formatter sink. Only the message chain exists here, via `IClientSinkProvider`
and `IServerSinkProvider`.

A byte-level chain would make the wire format a public contract, and this library reserves the right
to change it — the format is an implementation detail shared by two ends that are recompiled together.
What that costs is sinks that compress or encrypt the payload; encryption is covered above. What it
keeps is everything sinks are actually used for: logging, timing, retries, call-context propagation,
failure injection, and answering a call without going to the transport at all.

Providers are accepted where .NET Framework accepted them — the `sinkProvider` parameters on the
channel constructors, which previously took an argument and ignored it. Something that is not a
provider is now rejected at construction rather than silently dropped.

### Channel coverage — *partly out of scope*

TCP and IPC. `ref="http"` in a configuration file throws `PlatformNotSupportedException`: SOAP
serialization has no supported equivalent off .NET Framework, and the message names `tcp` and `ipc` as
the alternatives.

---

## Serialization and security

The serializer replaces `BinaryFormatter`, which throws on .NET 9+ and was never a supported option
here. It is `[Serializable]`-aware and handles cycles, shared references, `ISerializable`, surrogates,
`IObjectReference`, `IDeserializationCallback` and the `[On*]` callbacks.

### A static delegate is only rebuilt at `Full` — *deliberate*

Delegates are refused on the general object path. The dedicated delegate record is the exception, and
it carries its own limit: a *static* delegate is reconstructed from a method identity the **sender**
chose, and anything that invokes it while the graph is still being built — a collection's comparer,
most obviously — calls whatever they picked. Below `TypeFilterLevel.Full` that record is refused.

`AppDomain.DoCallBack`'s whole purpose is running a static method in the other process, and a child
domain runs at `Full`, so it is unaffected. A network endpoint at the default `Low` cannot be made to
hold a delegate of the caller's choosing.

An instance delegate is unaffected at any level: it targets a `MarshalByRefObject`, so invoking it is
a remote call back to the sender rather than local execution.

### There is a deny list at every filter level — *deliberate*

.NET Framework's `TypeFilterLevel.Full` had no deny list at all. Here a set of known gadget-chain
entry points — types whose deserialization turns into code execution — is refused at **both** `Low`
and `Full`.

The check walks the base chain, not just the type's own name: the list names the type that makes a
gadget work, and a subclass is the same gadget. Matching by name alone also made the
`System.IO.FileSystemInfo` entry inert, because it is abstract — only its subclasses can be
constructed, and they carry different names.

Delegates are refused on the general object path, since a delegate reached through a graph is a
classic gadget step. The dedicated delegate record permits them: there the shape is known and the
receiver decides whether to invoke.

### Graph depth and declared sizes are bounded — *deliberate*

The sender does not get to choose how much work the receiver does.

| Bound | Default | Why |
|---|---|---|
| `RemotingConfiguration.MaxGraphDepth` | 128 | reading is recursive, so depth is stack depth; 50 000 nested arrays in 250 KB overflowed the stack, which cannot be caught and takes the process with it |
| `RemotingConfiguration.MaxFrameLength` | 64 MB | the outermost guard: how much of a frame is read before anything else looks at it. Checked when sending too, so an oversized message fails at the sender with its size rather than at the peer as a protocol error |
| declared element and member counts | bytes remaining in the payload | every element costs at least one byte, so a larger count cannot be honest; 10 bytes could otherwise claim 100 000 000 elements and allocate for all of them |
| array rank | 32, the CLR's own limit | a corrupt rank byte otherwise reached `Array.CreateInstance` and surfaced a `TypeLoadException` |

Those counts are measured against the bytes remaining, which only a seekable stream can report. A
stream that cannot is buffered before reading rather than silently losing the bound — the unbounded
case is exactly the one the bound exists for.

The writer enforces the depth bound too, so a graph that could never be read fails on the side that
can still do something about it. Both failures name the property to raise.

.NET Framework had neither bound. Raise `MaxGraphDepth` on **both ends** for a genuinely deep graph,
such as a long linked list serialized node by node.

### A received call reaches only the public instance surface — *deliberate*

A message names a method and a parameter type list, and nothing downstream re-checks that the member
belonged to the published contract. Three restrictions follow:

* Resolution considers **public instance** members only. Searching non-public or static ones let a
  caller invoke a server type's private helpers, which .NET Framework remoting did not do.
* The **contract type** a call names must be public. `ProxyFactory` refuses to proxy anything else, so
  a call naming a non-public type did not come from a proxy — and an internal interface the server
  type happens to implement is not something a client could legitimately have called.
* The **interface fallback** — which is what keeps an explicit implementation reachable, since that is
  private on the class — only walks public interfaces, for the same reason.

Explicit implementations of public interfaces remain reachable, which is the case that matters.

### The transport distinguishes a dead peer from a refused call — *addition*

`RemotingConnectionException` derives from `RemotingException` and is what the transport throws when
the connection itself fails. A call that reached the far side and was refused — "no object is
published at …" — arrives as a plain `RemotingException`.

Existing `catch (RemotingException)` code is unaffected. The distinction is what lets
`Net4x.AppDomain` wait to confirm a suspected child death without making every unrelated failure pay
for it.

### Type names on an incoming message resolve only against loaded assemblies — *deliberate*

`Type.GetType` loads assemblies by name, so resolving a wire-supplied name would let a caller pick
which assembly the server loads, and run its module initializer, before dispatch. Names on an
incoming message are resolved against already-loaded assemblies only. Nothing legitimate is lost: for
the server to hold an object satisfying a contract, the contract's assembly is loaded by definition.

The deny list applies to these names; the `TypeFilterLevel` allow list deliberately does not, because
a signature type is looked up rather than constructed, and applying it would reject an ordinary
contract whose assembly happens not to be registered. Values still pass the configured level when the
serializer reconstructs them.

This holds for nested generic arguments too, which was worth checking because the runtime parses
those names itself: resolving `List<Newtonsoft.Json.Formatting>` with the flag off, against a
`Newtonsoft.Json.dll` sitting unloaded next to the program, resolved to null and loaded nothing.

### Filter level defaults

| Context | Default | Why |
|---|---|---|
| a network endpoint | `Low` | matches .NET Framework |
| `AppDomainSetup2.TypeFilterLevel` | `Full` | a child domain is spawned by the parent and runs as the same user, so it is inside the trust boundary; arbitrary application types are expected to flow both ways |

`TypeFilterLevel` is process-wide, not per endpoint. Raise it only when both ends of every endpoint in
the process are trusted.

---

## Lifetime

Leases, sponsors and `ClientSponsor` work as they did. Two differences:

* `InitializeLifetimeService` is called by us and its `PlatformNotSupportedException` tolerated
  (spike 0.4), so a class that returns its own lease is honoured and one that defers to base still
  works.
* A lease is created only when something asks for one. A published object with no lease is never
  reaped — which is why a child domain's workers persist until the domain is unloaded or
  `domain.Release(...)` is called. **A long-lived domain that creates a worker per unit of work must
  release them**; nothing else will.

---

## Known limits, accepted

Not defects to be fixed later — positions taken, with the reason.

### The `Low` allow list is by assembly, not by type

At `TypeFilterLevel.Low` anything from `System.Private.CoreLib`, `mscorlib`, `System.Runtime`,
`System.Collections`, `netstandard` or `System` is permitted. Inverting that to an allow list of
specific types was measured and rejected: ordinary collections carry undocumented internals in their
fields — `Dictionary<string,int>` holds a `NonRandomizedStringEqualityComparer+OrdinalComparer`,
`SortedSet<int>` a `GenericComparer<T>` and a `SortedSet<T>+Node`, `SortedDictionary<,>` a
`TreeSet<T>` — so a curated list would have to enumerate implementation details that change with every
runtime release, and would break on upgrade.

What carries the weight instead is that the *dangerous shapes* are denied at every level: delegates on
the general path, `Assembly`/`Module`/`MemberInfo` by base type, the named gadget entry points by base
chain, and static delegates below `Full`. A corelib type is only a gadget when something invokes it,
and those denials remove the mechanisms that do.

`RemotingConfiguration.AllowAssembly` remains the way to widen this; there is no way to narrow it
short of the inversion above.

### One thread per in-flight call

Covered under [Transport](#transport). Inherent to `IMessageSink` being synchronous.

### Unregistering the last channel closes pooled connections

The outbound pool is static and keyed by endpoint, so a connection cannot be attributed to the channel
being removed. Closing them when nothing is registered is the price of "unregistering actually
disconnects". An application that unregisters and immediately re-registers pays a reconnect per
endpoint.

### Emitted proxy types are never unloaded

`ProxyFactory` uses `AssemblyBuilderAccess.Run` and caches each contract's proxy for the process
lifetime, which is what makes a second call cheap. Bounded by the number of distinct contracts — a
deployment constant, not a function of traffic. A host that loads plugins with new contracts
indefinitely would want a collectible `AssemblyLoadContext` and an evictable cache; nothing else
would notice.
