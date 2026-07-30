# Code review — Net4x.Runtime.Remoting and Net4x.AppDomain

Reviewed 2026-07-30, Release build, all suites green (115 + 49 tests, both samples).

**Scope.** Every line of C# in the repository: both libraries, the domain host, the test projects and
the samples. Emphasis on the transport, the serializer, the dispatch path and the proxy emitter,
because that is where a wrong answer is silent rather than loud.

**Method.** Findings marked **verified** were reproduced by running code against the Release binaries
— see [Appendix: reproduction](#appendix-reproduction). Findings marked *by inspection* follow from
reading alone and are labelled as such. Two things I went looking for turned out not to be there, and
are recorded rather than listed as findings: `ProxyFactory.EmitMethod` does not emit `ldarg` with a
four-byte operand (`ILGenerator` normalises to short forms), and a nested generic argument in a wire
type name does not slip past the no-assembly-loading rule.

---

## Verdict

This is careful, unusually well-documented code, and the parts that are hard to get right are right:
cycle-aware serialization, interface-slot re-implementation, generic method closing, callback routing
over a connection that cannot be dialed. The comments record *why* rather than *what*, which is rare,
and the failure philosophy stated in `CLAUDE.md` — fail at the earliest point, name the fix in the
message — is carried through rather than aspirational.

The deserializer is the part I spent longest on, because it is the part an attacker reaches first, and
it holds up: depth, element counts, array rank and dimension products are all bounded against the
payload, the bounds apply on both sides where that makes sense, and the deny list walks base chains so
it cannot be evaded by subclassing. Two things stand out as deliberate and correct: the writer refuses
to produce a graph the reader would reject, and a non-seekable stream is buffered rather than quietly
losing its bound.

Nothing here is critical. The findings divide into two kinds: places where a guard's *reach* is
narrower than its intent — a bound that only applies to one of two entry points, an internal type
holding process-wide state that only one caller can reach — and places where a deliberate trade-off is
not visible from the code that depends on it. The largest single item is not a defect at all but a
question about who owns a domain's memory.

| # | Severity | Finding | Status |
|---|---|---|---|
| 1 | Medium | The static-delegate limit is enforced on read but not on write | verified |
| 2 | Medium | A domain's workers are owned by the caller, and nothing says so at the call site | by inspection |
| 3 | Medium | Every in-flight call blocks a thread-pool thread; nested callbacks can starve | by inspection |
| 4 | Medium | `MaxFrameLength` and `MaxGraphDepth` are process-wide, but the trust boundary is per channel | by inspection |
| 5 | Low | `SingleCall` objects are constructed but never disposed | by inspection |
| 6 | Low | The `Low` allow list is by assembly, and one entry no longer means what it did | verified |
| 7 | Low | `ReadCount` bounds each count separately, not the payload's total appetite | by inspection |
| 8 | Low | Unregistering the last channel closes pooled connections process-wide | by inspection |
| 9 | Low | Emitted proxy types are never unloaded | by inspection |
| 10 | Low | The proxy sweeper starts a timer that never stops | by inspection |
| 11 | — | Two documented results still have no runner in the verification list | verified |
| 12 | — | Test coverage gaps | by inspection |

---

## 1. The static-delegate limit is read-only (Medium)

`Internal/Serialization/RemotingBinaryReader.cs:209` refuses to reconstruct a delegate bound to a
static method below `TypeFilterLevel.Full`. That is the right rule and the right place — the general
object path denies delegates outright, and this record is the exception, so it has to carry its own
limit.

The writer has no matching check. `RemotingBinaryWriter.WriteDelegate` serializes a static delegate at
any level, which means a client at `Low` can send one and get a `SerializationException` back *from
the server*, after the payload has crossed the wire. Everywhere else in this serializer the two sides
agree: `MaxGraphDepth` is enforced by the writer precisely so a graph that could never be read fails
on the side that can still do something about it.

Verified: a static delegate round-trips at `Full`; at `Low` the same bytes are refused on read, and
nothing objects on write.

**Fix.** Mirror the check in `WriteDelegate`, with a message naming the level — the same shape as the
depth guard. Cheap, and it turns a confusing remote failure into a local one.

## 2. A domain's workers have an owner, and the call site does not say so (Medium)

*By inspection.* `Net4x.AppDomain.Host/DomainController.cs:93` keeps every `MarshalByRefObject` the
domain creates, keyed by uri; `ChildAppDomain.Release` removes one. Holding them is right — the call
that created a worker has returned, and nothing else in the child necessarily refers to it. Nothing
reclaims them automatically, because a lease is only created when something asks for one, so an object
nobody asks about is never tracked and never reaped.

That is a coherent design, and the XML documentation on `CreateInstanceAndUnwrap` now states it. What
it does not do is make the obligation *visible where it is incurred*. `CreateInstanceAndUnwrap` looks
exactly like `new`, returns something that looks exactly like an object, and the fact that the caller
has just taken on a lifetime obligation in another process is discoverable only by reading the remark.

A long-running host that creates a worker per unit of work will leak until it exhausts the child, and
the symptom — a domain slowly growing — points nowhere near the call that caused it.

**Worth considering.** Have the domain track high-water marks and surface them (`domain.LiveInstances`),
so the leak is at least observable from the parent. An `IDisposable` wrapper that calls `Release` would
make the obligation syntactic, at the cost of departing from the classic signature — worth weighing,
since the classic signature had a garbage collector behind it and this does not.

## 3. One thread per in-flight call (Medium)

*By inspection.* `SendRequest` blocks (`Internal/Transport/FramedConnection.cs:112`), and each incoming
request is dispatched onto a pool thread (`:272`). A server calling back into a client blocks another.
A call graph that bounces between processes costs a thread per hop, and the pool injects new threads at
roughly one per 500 ms once saturated — which presents as calls that inexplicably take seconds and then
recover.

The tests exercise 100 concurrent calls into one domain
(`Net4x.AppDomain.Tests/ChildAppDomainTests.cs:427`), which is reassuring but is a single hop.

Inherent to `IMessageSink.SyncProcessMessage` being synchronous, and fixing it means abandoning the
shape that makes this a compatibility layer. Documented in `docs/deviations.md` with the
`ThreadPool.SetMinThreads` guidance that follows. It stays on the list because it is a real
operational limit, not because it should be fixed here.

## 4. The bounds are process-wide; the trust boundary is not (Medium)

*By inspection.* `RemotingConfiguration.MaxFrameLength` (`Remoting/RemotingConfiguration.cs:149`) and
`MaxGraphDepth` are static, as is `TypeFilterLevel`. A process that both serves an untrusted network
endpoint and talks to its own child domains has one setting for both.

The library already knows these are different worlds — `AppDomainSetup2.TypeFilterLevel` defaults to
`Full` for a child domain precisely because it is inside the trust boundary, while a network endpoint
defaults to `Low`. But that per-domain setting is applied by *setting the child process's global*, so
within any single process the distinction collapses.

The consequence is concrete: raising `MaxFrameLength` because a child domain moves large payloads also
raises what an anonymous network peer may send. The knobs that exist to constrain untrusted input are
the ones a trusted-path requirement will push upward.

**Worth considering.** Carry the limits on the channel, defaulting from the process-wide values, so a
receiver channel bound to loopback for a child domain and one bound to `IPAddress.Any` can differ. That
is a larger change than it looks — `ServerDispatcher.CreateFormatter` has no channel context today —
which is why it is a Medium rather than a fix.

## 5. `SingleCall` objects are never disposed (Low)

*By inspection.* `Internal/IdentityTable.cs` constructs a fresh instance per call in `SingleCall` mode
and drops it when the call returns. If that type holds anything — a file handle, a database connection,
anything `IDisposable` — nothing disposes it; it waits for a finalizer that may not exist.

.NET Framework behaved the same way, so this is faithful rather than wrong. But `SingleCall` is exactly
the mode people reach for when an object holds per-call resources, and the failure is invisible until
handle counts climb.

**Worth considering.** Dispose the target after dispatch when the mode is `SingleCall` and the type is
`IDisposable`. It is a deviation, so it wants a `deviations.md` entry — but it is the deviation people
would expect.

## 6. One deny-list entry no longer means what it did (Low)

`Internal/Serialization/TypeFilter.cs:114` permits anything from `System.Private.CoreLib`, `mscorlib`,
`System.Runtime`, `System.Collections`, `netstandard` or `System` at `Low`. Verified:

```
Hashtable                System.Private.CoreLib         -> ALLOWED
SortedSet`1              System.Collections             -> ALLOWED
Comparer`1               System.Private.CoreLib         -> ALLOWED
ListDictionary           System.Collections.Specialized -> blocked
```

`docs/deviations.md` now explains why this stands: inverting it to a curated type list was measured and
rejected, because ordinary collections carry undocumented internals in their fields
(`NonRandomizedStringEqualityComparer+OrdinalComparer`, `GenericComparer<T>`, `SortedSet<T>+Node`,
`TreeSet<T>`) that change between runtime releases. What carries the weight is that the dangerous
*mechanisms* are denied — delegates, reflection types, and now static delegates below `Full`.

That reasoning is sound. The residue is that the deny list's entries are now doing two different jobs:
some name types that are dangerous in themselves (`TempFileCollection`, the `FileSystemInfo` family),
and some name types that were only ever dangerous *because* a delegate could be smuggled alongside
them. The second group is now belt-and-braces, and nothing in the file says which is which — so a
future reader cannot tell which entries could be retired and which are load-bearing.

**Fix.** Annotate the list. It is a comment, not a code change, but it is the difference between a
list someone maintains and a list someone is afraid to touch.

## 7. Each count is bounded; the total is not (Low)

*By inspection.* `RemotingBinaryReader.ReadCount` checks each declared count against the bytes
remaining, and `ReadArray` additionally checks the product of an array's dimensions. Both are correct
and both are per-declaration.

A payload can still declare *many* separately-plausible collections. With a 64 MB frame, a graph of
several thousand arrays each declaring a few hundred thousand elements passes every individual check
while asking for far more total allocation than the frame could justify — each check only knows about
the bytes left, not about what earlier declarations already committed to.

This is much weaker than the unbounded case: the frame length still caps the *work*, and each
allocation is proportional to something real. But the guard's shape suggests a total budget it does
not actually enforce.

**Fix.** Carry a running allocation budget on the context, decremented by each declaration and checked
against the frame size. A dozen lines, and it makes the bound mean what it appears to mean.

## 8. Unregistering the last channel disconnects everything (Low)

*By inspection.* `Channels/ChannelServices.cs:61` closes the whole outbound pool when the last channel
is unregistered. The reasoning holds — the pool is static and keyed by endpoint, so a connection cannot
be attributed to the channel being removed, and leaving them open means unregistering never
disconnects — but it is a process-wide side effect from a local action. Accepted and documented in
`deviations.md`; listed here because it will surprise someone eventually.

## 9. Emitted proxy types are never unloaded (Low)

*By inspection.* `Internal/Emit/ProxyFactory.cs:51` uses `AssemblyBuilderAccess.Run`, and the cache
pins each contract's proxy for the process lifetime — which is what makes the second call cheap.
Bounded by the number of distinct contracts, a deployment constant rather than a function of traffic.
Only a host loading plugins with new contracts indefinitely would care, and it would need a collectible
`AssemblyLoadContext` and an evictable cache together; changing one without the other achieves nothing.
Accepted and documented.

## 10. The proxy sweeper never stops (Low)

*By inspection.* `Internal/IdentityTable.cs:193` starts a one-minute timer on the first proxy creation
and never disposes it outside tests. For a process that creates one proxy and then idles, that is a
wakeup a minute, forever, to walk an almost-empty dictionary.

It mirrors `LeaseManager`, which does the same, so it is at least consistent. But two independent
always-on timers for housekeeping that could share one is the kind of thing that shows up in a power
profile and nowhere else.

**Fix.** Stop the timer when a sweep finds the table empty, and restart it on the next addition — the
`EnsureSweeper` call site already runs on every add.

## 11. Two documented results are still outside the verification list (verified)

`samples/run-appdomain-sample.ps1` now exists and passes, and `CLAUDE.md` and `STATUS.md` both list
five verification commands. Two results in `STATUS.md`'s headline table are still not covered by
anything a contributor is told to run:

* the **packaging note** claims a consumer needs both `Net4x.AppDomain` and `Net4x.AppDomain.Host`,
  "verified by building a throwaway consumer project against the local feed and inspecting its output
  directory". No such project is in the repository, so that claim rests on a manual step done once.
* the **"three packages build and pack from a clean tree"** line is true — I watched them build, now
  as `2.0.0` — but nothing checks the *contents*, which is where the packaging bugs actually were.

**Fix.** A consumer-smoke script: pack, restore a throwaway project against `Packages/`, run something
that starts a child domain. It is the only untested claim left that would break silently for
consumers rather than for contributors.

## 12. Test coverage gaps (—)

The previously-listed gaps are closed: configuration parsing, lease expiry and sponsors, `CallContext`
flow across the wire, and one-way calls now have 35 tests between them. What remains:

| Untested area | Why it matters |
|---|---|
| Packaged-consumer path | Finding 11. The only claim left that fails for consumers rather than contributors |
| Surrogates and `ISurrogateSelector` | A public extension point with no test; `SerializationContext` carries it through three layers |
| `TcpChannel(IDictionary, …)` construction | The configuration-file path builds channels this way; only the typed constructors are covered |
| Concurrent proxy creation for one contract | `ProxyFactory`'s `Lazy` exists specifically for this race, and nothing exercises it |
| `MaxFrameLength` enforcement on the wire | The property is tested; the transport's use of it is not |

---

## What is good

Worth recording, because it is the reason the findings above are small.

* **The comments earn their place.** Nearly every one records a constraint invisible from the code —
  why the assembly qualifier goes after the array suffix, why `unbox.any` and not `castclass`, why
  `AssemblyName` cannot cross the boundary, why depth is bounded on both sides. This is the standard
  `CLAUDE.md` asks for, met consistently.
* **Non-virtual member handling** (`ProxyFactory.Validate`, `CollectTargets`) is the strongest part of
  the library: recognising that `virtual final` is as un-interceptable as non-virtual, proving a
  throwing stub is impossible, re-implementing interface slots anyway, and producing an error that
  lists every offender *and* three ranked fixes.
* **The deserializer treats its input as hostile**, and the guards are placed where an attacker
  arrives rather than where it was convenient: bounds before allocation, the filter before
  construction, the depth counter around the recursion itself. The writer enforcing the same depth
  bound is the detail that shows the intent was correctness rather than defence-by-accident.
* **Failures are told apart on purpose.** `RemotingConnectionException` versus `RemotingException` is a
  small addition that lets a caller distinguish a dead peer from a refused call — and the domain layer
  uses it to avoid making every unrelated failure pay for death detection.
* **Cycle handling** is correct in both directions, including the subtle part: ids assigned before
  contents are written, arrays registered before elements are read, and an explicit rejection for the
  one case that cannot work — a cycle through an `ISerializable` constructor.
* **Callback routing** — binding a bare-uri reference to the connection it arrived on, while still
  dialing references that carry a channel url so third-party references are not misrouted — is a real
  improvement over .NET Framework, documented at both ends.
* **The tests spawn real processes**, and the adversarial ones send the payloads that used to work. The
  cross-process sample putting the contract in a *third* assembly is the only thing in the repository
  that catches an over-strict change to type or method resolution — and it earned its keep.
* **The documentation is honest and current.** `deviations.md` separates what the platform forced from
  what was chosen and now carries a "known limits, accepted" section with the reasoning;
  `spikes/M0-results.md` records measurements rather than conclusions.

## Suggested order of work

1. **Finding 1** — mirror the static-delegate check in the writer. Small, and it removes the one place
   where the two sides of the serializer disagree.
2. **Finding 7** — a running allocation budget, so the bound means what it looks like.
3. **Finding 11** — the consumer smoke test. The last claim that would break for consumers silently.
4. **Findings 2 and 4** — both are ownership questions rather than bugs: who owns a domain's workers,
   and whether limits belong to the process or the channel. Worth deciding before someone depends on
   the current answers.
5. **Findings 5 and 6** — a `SingleCall` disposal decision, and annotating the deny list.
6. **Findings 10, 12** — the sweeper's idle timer, then the remaining coverage.
7. Findings 3, 8, 9 are accepted positions; revisit only if a deployment makes one of them real.

---

## Appendix: reproduction

The verified findings were produced with a throwaway console project referencing the Release binaries
(`Net4x.Runtime.Remoting.dll` net8.0, `Net4x.AppDomain.dll` netstandard2.0) and reaching internals by
reflection.

**Finding 1** — `Formatter().SerializeToArray(new Action(SomeStaticMethod))` succeeds at any filter
level; deserializing those bytes at `TypeFilterLevel.Low` throws, at `Full` returns an `Action`. The
asymmetry is the finding.

**Finding 6** — invoke `TypeFilter.Validate(type, TypeFilterLevel.Low, allowDelegate)` by reflection
for `Hashtable`, `SortedSet<int>`, `Comparer<int>` and `ListDictionary`. To see why a curated list was
rejected, reflect over `FieldCache.GetFields` for `Dictionary<string,int>`, `HashSet<string>`,
`SortedSet<int>` and `SortedDictionary<string,int>` and print the runtime type of each non-null field
value.

**Finding 11** — `ls samples/*.ps1` against the five commands in `CLAUDE.md`, then read `STATUS.md`'s
packaging note and look for the consumer project it describes.

The platform measurements the library's constraints rest on — which type names the framework already
owns, what `DefineMethodOverride` does against a non-virtual method, which `MarshalByRefObject` members
throw — are in [spikes/M0-results.md](spikes/M0-results.md), measured on .NET 8.0.28.
