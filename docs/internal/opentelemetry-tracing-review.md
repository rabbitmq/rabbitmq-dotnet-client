# OpenTelemetry Tracing: Implementation Review

This document records a full review of the client's OpenTelemetry tracing implementation, carried out for issue #1967 before #1923 locks the public tracing API for 7.3.0. Every claim below that is marked *verified* was settled by driving the real SDK pipeline against a live broker, not by reading code.

Read this before changing anything under `RabbitMQActivitySource`, `RabbitMQ.Client.OpenTelemetry`, or the `Activity.Current` call sites in `SessionBase` / `Connection`.

## Status

The findings were split into three groups, because they carry very different risk:

| Group | Content | Status |
|---|---|---|
| A | Behavioral defects: ambient-span pollution, failures never recorded, untagged `tcp connection attempt`, the null-`Headers` extractor path, a wrong comment | **Fixed.** Sections below are marked `FIXED` individually. |
| B | Semantic-convention conformance. Each one changes emitted span names or attributes, and several broke existing test assertions. | **Fixed in #1980.** Sections below are marked `FIXED` individually. |
| C | Public API: per-provider tracing configuration. Must land before #1923. | **Split into two PRs, both for 7.3.0.** The validation and documentation land first; the per-connection ownership model follows once its API shape is settled. See below. |

Group A was separated out precisely because none of it changes a conforming attribute value or span name, so it can ship without a downstream consumer having to re-key anything. Groups B and C build on this branch as stacked PRs.

### One observable change did come with Group A: publish-span duration

Moving the `using` out of the inner `try` was necessary to record failures at all, but it also put the `finally` inside the activity's scope - and the `finally` is where the publisher confirmation is awaited. The span therefore now covers the full publish-and-confirm round trip rather than just handing frames to the socket.

**Measured**, 300 warm iterations with publisher confirmations and tracking enabled:

| | span p50 | span p95 | span/wall p50 ratio |
|---|---|---|---|
| `main` | 37us | 117us | 0.047 |
| Group A | 372us | 728us | 0.960 |

The span went from ~5% of the wall-clock publish call to ~96% of it - about a 10x increase in reported duration. Nothing became slower: wall-clock publish time was the same order in both runs (p50 776us on `main`, 388us on Group A), and that gap is run-to-run noise between two separate probe processes, not a speedup.

End-to-end is the more useful semantic, and it is what a consumer would expect a `publish` span to cover when confirmations are enabled. But it is a visible change and belongs in the 7.3.0 release notes: publish-latency dashboards keyed on this span will jump by roughly an order of magnitude on upgrade.

An earlier version of this document described this as only "the span now starts before flow control, so its duration includes any flow-control blocking." That understated it considerably - the earlier start is the minor half, the confirmation await is the dominant one.

## The three activity sources

| Source | Spans | Created in |
|---|---|---|
| `RabbitMQ.Client.Connection` | `connection attempt`, `tcp connection attempt` | `ConnectionFactory`, `AutorecoveringConnection`, `IEndpointResolverExtensions` |
| `RabbitMQ.Client.Publisher` | `publish` | `Channel.BasicPublish.cs` |
| `RabbitMQ.Client.Subscriber` | `fetch`, `deliver` | `Channel.cs` (`BasicGetAsync`), `AsyncConsumerDispatcher` |

`ConnectionSourceName` is the only tracing member still in `PublicAPI.Unshipped.txt`. Everything else - `TracingOptions`, `ContextInjector`, `ContextExtractor`, `UseRoutingKeyAsOperationName`, and all of `RabbitMQTracingOptions` - shipped in 7.2.0 (2025-11-06), so they have been public across 7.2.0, 7.2.1 and 7.2.2.

## Guard pattern: the shape that matters

Each activity factory tests `HasListeners()` on **its own** source before creating anything, then tests `IsAllDataRequested` before setting tags. That part is correct and consistent.

The subtle part is `SetNetworkTags`. It has *no* listener check of its own:

```csharp
// projects/RabbitMQ.Client/Impl/RabbitMQActivitySource.cs
internal static void SetNetworkTags(this Activity? activity, IFrameHandler frameHandler)
{
    if (activity?.IsAllDataRequested ?? false)
    {
```

In 7.2.1 that check was `PublisherHasListeners && activity != null && activity.IsAllDataRequested`. It was moved out to the call site in `Connection.WriteAsync` deliberately: connection spans are created when the `Publisher` source may have no listeners at all, so a publisher gate inside the helper would have silently dropped network tags from every connection span. The three connection-side callers (`ConnectionFactory.cs:572`, `AutorecoveringConnection.cs:98`, `AutorecoveringConnection.Recovery.cs:263`) therefore call it directly on a known-owned activity, and only `Connection.WriteAsync` retains a `PublisherHasListeners` test.

That is why `TestCreateConnectionRegisterAnActivity` passes while subscribing to `RabbitMQ.Client.Connection` alone. It is working by design, not by luck. Do not "restore" the publisher gate inside `SetNetworkTags`.

Group A kept that shape. The publisher gate now lives in `SetNetworkTagsOnAmbientPublisherActivity`, a separate wrapper for the one ambient caller, so `SetNetworkTags` itself stays usable by the connection sites on a known-owned activity.

Group A also made `OpenTcpConnection` take its `AmqpTcpEndpoint` and set the server tags itself. It was the only activity factory returning a bare activity and relying on its call site to tag it, which made it the one place a new caller could silently produce an untagged span. Covered by `TestTcpConnectionActivityHasServerTags_GH1967`.

## Defect: ambient-span pollution (`Activity.Current`) - FIXED

There are exactly three `Activity.Current` reads in the client:

```
projects/RabbitMQ.Client/Impl/SessionBase.cs:133   PopulateMessageEnvelopeSize(Activity.Current, bytes.Size)
projects/RabbitMQ.Client/Impl/SessionBase.cs:160   PopulateMessageEnvelopeSize(Activity.Current, bytes.Size)
projects/RabbitMQ.Client/Impl/Connection.cs:558    Activity.Current.SetNetworkTags(_frameHandler)
```

None of them checks whether the ambient activity belongs to this library. The intent is to decorate the `publish` span, which *is* `Activity.Current` at the moment its frames are transmitted. But `SessionBase.TransmitAsync` is on the path of **every** AMQP method, not just `basic.publish`.

**Verified.** With the `Publisher` source listened and an application-owned `ActivitySource("MyApp")` span current, each of `QueueDeclarePassiveAsync`, `ExchangeDeclareAsync`, `BasicQosAsync`, `QueueBindAsync`, `BasicGetAsync`, and `BasicAckAsync` wrote ten tags onto the caller's span:

```
messaging.message.envelope.size
network.type
server.address, server.port
network.peer.address, network.peer.port
client.address, client.port
network.local.address, network.local.port
```

The same mechanism puts `messaging.message.envelope.size` on the client's own `connection attempt` span, since that span is current while the handshake frames go out - a messaging attribute on a connection span.

With no listener on the `Publisher` source the caller's span stays clean, so the blast radius is exactly "applications that enable publisher tracing", which is to say all of them.

This is **pre-existing**, not a regression from the connection-tracing work. `v7.2.1` already had `Activity.Current.SetNetworkTags(_frameHandler)` unconditionally in `Connection.WriteAsync` and both `Activity.Current` reads in `SessionBase`.

The fix has to distinguish "this is my span" from "this is the caller's span". Passing the owned activity down from `Channel.BasicPublish.cs` is the direct route; checking `activity.Source` against the client's sources is the cheaper one.

**Fixed** by the cheaper route: `RabbitMQActivitySource.IsPublisherActivity` tests `ReferenceEquals(activity.Source, s_publisherSource)`, and the two ambient call sites now go through `SetNetworkTagsOnAmbientPublisherActivity` / `PopulateMessageEnvelopeSizeOnAmbientPublisherActivity`, which read `Activity.Current` internally so the cheap `HasListeners()` test guards the `AsyncLocal` read.

The check is against the **publisher source specifically**, not "any activity from this library". That distinction is load-bearing: the connection spans are ours too, but they are not publish operations, so gating on the library as a whole would leave `connection attempt` still carrying `messaging.message.envelope.size` from the handshake frames. Connection spans keep getting their network tags from the direct `SetNetworkTags` calls described above.

Regression coverage: `TestAmqpOperationsDoNotTagAnUnrelatedAmbientActivity_GH1967` (asserts 11 absent tags on an app-owned span, then asserts the library's own `publish` span still gets them - this is an ownership check, not a blanket removal) and `TestConnectionActivityHasNoMessagingEnvelopeSize_GH1967`.

## Defect: failed operations never record an error - FIXED

Activity **disposal** is correct everywhere - every creation site uses `using`, including the error paths through `BasicPublishCoreAsync`.

Activity **status** is not. No publisher or subscriber span ever records an error, because the `catch` blocks sit outside the activity's `using` scope:

- `AsyncConsumerDispatcher.cs` - `using (Activity? activity = ...Deliver(...))` closes at line 39; the `catch (Exception e)` that reports to `CallbackExceptionAsync` is at line 59.
- `Channel.BasicPublish.cs` - `using Activity? sendActivity` at line 107 is scoped to the inner `try`; the `catch (Exception ex)` at line 126 cannot see it.

**Verified.** A mandatory publish to an exchange with no matching queue raises `PublishReturnException` to the caller, and its span ends `status=Unset`, `StatusDescription=null`, zero events. A consumer `ReceivedAsync` handler that throws `InvalidOperationException` is reported through `CallbackExceptionAsync`, and its `deliver` span ends `status=Unset` with zero events.

The connection spans get this right - `IEndpointResolverExtensions.cs:40-95` calls both `AddException` and `SetStatus(ActivityStatusCode.Error)` - so the inconsistency is internal to one implementation.

Related: `error.type` is **Stable** in the RabbitMQ semantic convention and is Conditionally Required "if and only if the messaging operation has failed". The client sets it nowhere.

**Fixed** via a single `SetActivityError(this Activity?, Exception)` helper that sets all three of the exception event, `SetStatus(Error)`, and `error.type`. All three are needed: a tracing backend reads an unset status as success, so a span carrying only an exception event still counts as a successful operation in error-rate queries. The helper also replaced the five hand-rolled `AddException` + `SetStatus` pairs on the connection spans, so publisher, subscriber and connection spans now report failures uniformly.

This set is not just defensible, it is what the spec prescribes. `docs/general/recording-errors.md` is the governing document, and `messaging-spans.md` defers to it ("Span status SHOULD follow the Recording Errors document"). Verbatim from `recording-errors.md`:

> [Span Status Code] MUST be left unset if the instrumented operation has ended without any errors.
>
> When the operation ends with an error, instrumentation:
>
> - SHOULD set the span status code to `Error`
> - SHOULD set the `error.type` attribute
> - SHOULD set the span status description when it has additional information about the error [...] When the operation fails with an exception, the span status description SHOULD be set to the exception message.

`SetActivityError` does exactly those three, including passing `exception.Message` as the status description. The MUST-leave-unset clause is also why the helper is only ever called from failure paths, and why nothing sets a status on success.

Two subtleties found while fixing this:

- **The publish failure surfaces from the `finally`, not the `try`.** `PublishReturnException` for an unroutable mandatory publish comes out of `MaybeEndPublisherConfirmationTrackingAsync` via `MaybeWaitForConfirmationAsync`, which runs in the `finally` because the confirmation is only awaited once the send has been issued. Moving the `using` out of the inner try and adding a `catch` is therefore *not* sufficient on its own - the confirmation await needs its own try/catch. This was the primary verified case, so a fix without it would have looked complete and covered nothing.
- **A handled exception still marks the span `Error`.** When `MaybeHandleExceptionWithEnabledPublisherConfirmations` returns `true`, `SetActivityError` has already run. "Handled" there does not mean swallowed: the exception is routed onto the publisher confirmation task, and the `finally` awaits that task and re-raises the same instance to the caller. The publish did fail; it was reported through the confirmation channel instead of a throw from the send site. Revisit if that proves noisy in practice.

  There is spec text cutting against this, and it should be argued rather than ignored. `recording-errors.md` says "Errors that were retried or handled (allowing an operation to complete gracefully) SHOULD NOT be recorded on spans or metrics that describe this operation", and the deprecation of `exception.escaped` rests on the same reasoning ("It's no longer recommended to record exceptions that are handled and do not escape the scope of a span"). The argument for keeping the `Error` status is the parenthetical: the operation did *not* complete gracefully. A nacked or returned publish is a failed publish, and the caller learns about it through the confirmation task rather than through a throw from `BasicPublishAsync`. That is unlike the spec's own example, where `ResourceAlreadyExistsException` means the resource exists and `createIfNotExists` succeeded in its contract. The failure here is real and the reporting channel is the only thing that differs, so `error.type` on the span is the accurate signal. So this is arguably not the exemption case at all: the invariant is that every path which records `Error` is one the caller observes as a failure, and routing the exception through the confirmation task changes the channel, not the outcome. A conservative reading rather than a conformance defect, and worth revisiting only if it proves noisy.

### Caller-initiated cancellation is not an error

Contributed by @danielmarbach in #1982 and merged into the Group A branch. When the caller's own token is what cancelled the operation, the span rethrows without a status, exception event, or `error.type`. His argument was a comparison with ASP.NET Core's hosting layer, which treats every exception identically because it has no token to consult; this client does have the token, so it can make the distinction.

The specification independently supports this, from a source neither of us cited at the time. `exceptions-logs.md` assigns DEBUG severity to "exceptions that don't indicate an actual issue", and its worked example is exactly this case: "an exception indicating that a request was cancelled on the client side". An operation the caller cancelled on purpose is not a failure of the operation.

Note this is the *opposite* judgment from the handled-exception call above, and the two are consistent: cancellation means no failure occurred, while a nack means a failure occurred and was reported through a different channel.

The same exemption applies to the `deliver` span. A consumer whose `HandleBasicDeliverAsync` throws `OperationCanceledException` because the dispatcher's shutdown token fired is not a delivery failure, so `AsyncConsumerDispatcher`'s recording `catch` skips `SetActivityError` when the exception is an `OperationCanceledException` and the work's token is cancelled. Reaching that guard requires a custom `IAsyncBasicConsumer`: `AsyncEventingBasicConsumer`'s event wrapper swallows `OperationCanceledException` in `AsyncEventingWrapper.InternalInvoke` before it can propagate to the dispatcher, so the eventing consumer never trips it. Regression coverage: `TestShutdownCancellationIsNotRecordedOnTheDeliverActivity_GH1967`, which uses a custom consumer that parks each delivery on the token and closes the channel to fire it.

### The two catches recorded one failure twice

The first version of the fix, having established that both the inner `catch` and the `finally` need to record, then double-recorded on a common path. Publishing on a **closed connection** with confirmations and tracking both enabled produces `events=2`, the same `AlreadyClosedException` twice, because:

1. The send throws `AlreadyClosedException`; the inner `catch` records it.
2. `MaybeHandleException` calls `_publisherConfirmationTcs.SetException(ex)` and returns `true`, so the publish counts as handled and does *not* rethrow there.
3. The `finally` awaits that same TCS, which re-raises the identical exception instance (`TaskCompletionSource` rethrows through `ExceptionDispatchInfo`), and the `finally`'s `catch` records it again.

**Verified.** Closed-connection publish gives `events=2` with `AlreadyClosedException` twice; an unroutable mandatory publish correctly gives `events=1`, because there the exception originates in the confirmation await and the inner catch never sees it.

Both paths therefore have to stay, but the duplicate has to be suppressed. **Fixed** by tracking the exception the inner catch recorded and comparing by reference in the `finally`: `ReferenceEquals` is exactly right here because the TCS re-raises the same instance, so it suppresses the duplicate while still recording a genuinely different exception from the confirmation await.

The tests did not catch this, because `ActivityAssert.HasRecordedException` only inspected `Events.First()`. `HasRecordedException` now asserts `Assert.Single` over the `"exception"` events before checking the type, so all five failure tests assert the count, not just the first event.

### `SetActivityError` gated its three signals inconsistently

`AddException` and `SetStatus` were unconditional while `error.type` sat behind `IsAllDataRequested`. **Verified** with a listener sampling `PropagationData`: the span got the exception event and the `Error` status but no `error.type`. A `PropagationData` span (`IsAllDataRequested=false`, `Recorded=false`) is still delivered to `ActivityStopped` with those signals intact - sampling suppresses neither tags nor exception events - so the gate dropped `error.type` from a span the listener did receive.

`error.type` is Stable in the messaging convention and is what error-rate queries key off, so dropping it is the wrong signal to lose, and it is the cheap one: `AddException` allocates an `ActivityEvent` with a tag list, while `error.type` is one string already in hand. **Fixed** by making all three unconditional, gated only on `activity is null` - they now stay consistent across sampling levels, and the whole helper is skipped upstream (via `HasListeners` / `IsAllDataRequested` at the call sites) when nothing is recording.

Note that `error.type` is not the *only* Stable attribute in the messaging convention, as an earlier draft of this document and of the code comment claimed. The producer-span table in `messaging-spans.md` also marks `server.address` and `server.port` Stable, and the consumer tables add `network.peer.address` and `network.peer.port`. The conclusion is unchanged - `error.type` is Stable, is `Conditionally Required` "if and only if the messaging operation has failed", and was set nowhere before this work - but the "only Stable attribute" phrasing was wrong and is corrected here and in `RabbitMQActivitySource`.

Regression coverage: `TestPublishFailureIsRecordedOnTheSendActivity_GH1967` (mandatory publish to an exchange with no matching binding, which specifically exercises the `finally` path), `TestPublishFailureIsRecordedOnceWhenHandledByConfirmations_GH1967` (closed-connection publish, the duplicate-event path - requires *both* confirmations and tracking, or the exception is never handled and never resurfaces), and `TestConsumerFailureIsRecordedOnTheDeliverActivity_GH1967`. All go through `ActivityAssert.RecordsFailure`, which asserts all three signals plus the event count.

### Follow-ups found after the initial fix

Reviewing the Group A branch surfaced three more issues in the same failure-recording code, all fixed on this branch:

- **The hoisted `using` leaked the publisher-confirmation lock.** Moving `sendActivity` out of the inner `try` (above) put its creation between acquiring the confirmation lock and the inner `try`/`finally` that releases it. If starting the activity threw - a user `ActivityListener` `Sample`/`ActivityStarted` callback can, and .NET does not guard those - the release `finally` never ran, so with confirmations enabled `_confirmSemaphore` stayed at zero and the next publish on that channel deadlocked. Fixed by declaring `Activity? sendActivity = null` before the `try`, creating it as the first statement *inside* the `try`, and disposing it in a nested `finally` after the confirmation await, so the lock is always released and the span still outlives the await that records on it.
- **The `ReadOnlySequence<byte>` publish core received none of this.** `Channel.BasicPublish.cs` has two `BasicPublishCoreAsync` overloads - one for `ReadOnlyMemory<byte>`, one for `ReadOnlySequence<byte>` - and only the memory one was fixed, so a failed publish through the `ReadOnlySequence` overloads still traced as a success. Fixed by giving the `ReadOnlySequence` core the identical structure: leak-safe span creation, the `recordedSendError` dedup, the caller-cancellation exemption, and `SetActivityError` on both the send `catch` and the confirmation-await `catch`. Regression coverage: `TestReadOnlySequencePublishFailureIsRecordedOnTheSendActivity_GH1967`.
- **A failed connection attempt reported two different `error.type` values.** `ConnectionFactory.CreateConnectionAsync` had a separate `catch (OperationCanceledException)` that recorded the inner OCE's type, while the general `catch` recorded the `BrokerUnreachableException` wrapper the caller actually observes. Both surface to the caller as `BrokerUnreachableException`, so error-rate queries split one outcome across two `error.type` buckets. Fixed by dropping the separate OCE catch and letting the general catch handle it, so both non-cancellation paths record `BrokerUnreachableException`. The caller-cancellation filter still short-circuits genuine caller cancellations first.

A build break also lived here briefly: a rebase reintroduced the third `TransmitAsync` overload (the `ReadOnlyMemory<byte>` one) still calling the pre-rename `PopulateMessageEnvelopeSize(Activity.Current, ...)`, after the rename to `PopulateMessageEnvelopeSizeOnAmbientPublisherActivity(int)` had updated only the other two call sites and removed `using System.Diagnostics;`. Fixed to call the renamed helper.

## Defect: tracing configuration is process-global, last writer wins

`RabbitMQActivitySource.TracingOptions` is a public settable static holding a mutable object, and `AddRabbitMQInstrumentation` replaces it wholesale while also overwriting both propagation delegates:

```csharp
// projects/RabbitMQ.Client.OpenTelemetry/TraceProviderBuilderExtensions.cs
RabbitMQActivitySource.TracingOptions = options;
RabbitMQActivitySource.ContextExtractor = OpenTelemetryContextExtractor;
RabbitMQActivitySource.ContextInjector = OpenTelemetryContextInjector;
```

**Verified.** Two independent `TracerProvider`s, each calling `AddRabbitMQInstrumentation` with different options: after the second call the first provider's configuration is silently gone, and *both* exporters receive spans shaped by the second (named `publish` / `fetch`, with no routing key). Disposing the second provider restores nothing - `ContextInjector` stays pointed at the OpenTelemetry implementation and `TracingOptions` keeps its values for the life of the process.

This is not a memory-safety problem. 181,425 publishes with a concurrent writer swapping the options object produced zero exceptions, because reference assignment is atomic. The defect is the ownership model: per-provider configuration expressed as process-global mutable state.

The statics are also unvalidated, so `ContextInjector = null` makes every subsequent publish throw `NullReferenceException` from inside the client.

Because these members shipped in 7.2.0, removing them is a breaking change. Adding a per-provider path alongside them is not.

### Resolution: split into a prerequisite and the ownership model

Per-`TracerProvider` configuration turned out not to be achievable at all, which reframes the whole finding. One `ActivitySource` produces a single `Activity` shared by every listener, and one publish injects a single set of headers, so neither span shape nor propagated context can differ per provider. No amount of locking or reference counting changes that; the original framing ("per-provider configuration expressed as process-global state") asked for something the platform does not offer.

The work was therefore split in two, both parts targeted at 7.3.0. Landing first is the part that is unambiguously a defect, plus honest documentation of the part that is inherent:

- The three setters reject `null` with `ArgumentNullException`, so a mistake surfaces at the assignment rather than as a `NullReferenceException` thrown from inside the client on some later publish.
- All four members, and both `RabbitMQTracingOptions` properties, now document that the configuration is process-wide, that the last writer wins, and that disposal restores nothing. `TestTracingConfiguration.ConfigurationIsProcessWideAcrossTracerProviders` characterizes it so the documentation cannot drift from the behavior.
- The README gained the scope explanation, the span-name table, and both options.

@danielmarbach's review reframed the real fix as ownership: the configuration belongs to the connection that performs the operation. @paulomorgado independently asked for the same shape, "a process-wide static default, that could be overridden by each connection (or connection factory)". That is the right model and it follows in its own PR rather than being dropped. Two attempts at it were reverted out of this PR, and the reasons are worth recording, because they are not obvious and the next attempt will hit them again.

**Attempt one** made the configuration reference-counted to `TracerProvider` lifetime. Abandoned: it was machinery protecting a premise (per-provider scope) that does not hold.

**Attempt two** added `ConnectionFactory.TracingOptions`, captured per connection, with `RabbitMQTracingOptions` extended to carry the injector and extractor, and the statics kept as a live fallback. A max-effort review found this silently broken on its own documented path, confirmed against a live broker:

- **Whole-object fallback loses the other layer.** Resolution was `tracing ?? s_tracingOptions`, and a fresh `RabbitMQTracingOptions` pre-seeds the *client's* built-in delegates. So `cf.TracingOptions = new RabbitMQTracingOptions { UsePublisherAsParent = false }` - a span-shaping tweak, and exactly what the new docs told users to write - switched that connection off OpenTelemetry propagation. Messages went out with `traceparent` and no `baggage` header, `Propagators.DefaultTextMapPropagator` was never consulted so a B3 or Jaeger propagator was ignored, and the deliver path stopped resetting `Baggage.Current` per message. Spans still exported, so the wiring looked correct.
- **The same fallback made the two configuration points mutually exclusive.** Configuring a factory and then passing `configure` to the builder-only overload silently ignored the latter, because the factory's non-null instance won as a whole.
- **A factory-scoped call stopped configuring the process.** `AddRabbitMQInstrumentation(builder, factory, ...)` no longer installed the OpenTelemetry delegates globally, so any connection the caller does not own - a second factory, or one built inside MassTransit, EasyNetQ or Rebus - quietly fell back to the built-in propagation. That is the same behavior break that had already been rejected as unshippable in a minor release when considering repurposing the no-argument overload.

The fix for all three is **per-member** fallback: each member `null` meaning "inherit the layer below", rather than one nullable options object. Where those nullable members live is the open question, and it is a compatibility decision rather than a technical one.

`RabbitMQTracingOptions` shipped in 7.2.0 with non-nullable `bool` properties (`PublicAPI.Shipped.net8.0.txt` lines 870-875), so expressing "inherit" on that type means changing `bool` to `bool?`. Measured, that break is narrower than it sounds:

| Usage | Under `bool?` |
|---|---|
| `new RabbitMQTracingOptions { UseRoutingKeyAsOperationName = true }` | compiles |
| `options.UseRoutingKeyAsOperationName = flag;` | compiles |
| `bool x = options.UseRoutingKeyAsOperationName;` | `CS0266` |
| `if (options.UseRoutingKeyAsOperationName)` | `CS0266` |
| `options.UseRoutingKeyAsOperationName && y` | `CS0019` |

Writes are unaffected; only reads break at source level, and an options object is written far more often than read. Binary compatibility breaks regardless, because the getter's return type is part of its signature. Within the client only the span factories and the static shortcut read them, and `RabbitMQActivitySource.UseRoutingKeyAsOperationName` can stay `bool` by resolving `null` to the default, so that shipped member need not change.

Four candidate shapes were weighed. **Option 2 was chosen; see "What shipped" below, and note that the framing above is superseded** - the factory layer turned out not to be constrained by compatibility at all.

1. **`bool?` on `RabbitMQTracingOptions`.** One type, one mental model, one member list. Breaking, as above.
2. **A new options type for the per-connection layer**, leaving the shipped type as the process-wide default. Non-breaking, but two near-identical types forever, and two member lists to keep in step - the drift risk that already produced a finding against `Clone()`.
3. **Nullable delegates only.** The delegates are unshipped, so they can be `null`-means-inherit for free, while the two bools keep whole-object semantics. Non-breaking, and it fixes the severe defect (silent propagation loss). The residual wart is real, though: a factory that sets options only to add a custom injector silently reverts both span-shaping flags to `true`, even where the process-wide default had set them `false`.
4. **Four nullable properties directly on `ConnectionFactory`**, no options object at the connection layer at all. Non-breaking, per-member by construction, and consistent with how the factory already exposes every other knob as an individual property. Costs four more properties on an already-large type, and does not compose as neatly for capturing a snapshot.

Whichever is chosen, `IConnectionFactory` is the second decision: it declares every comparable per-connection knob, adding to a public interface breaks external implementers, and `ConnectionFactory` is `sealed`.

Two further constraints for that work:

- Deprecating the statics before their replacement exists would leave interface-typed consumers with a `CS0618` warning and nothing to migrate to, which is why nothing is marked `[Obsolete]` yet.
- Resolving the configuration through `Session.Connection` from the channel put an unguarded dereference on the deliver path, load-bearing only because three separate `HasListeners()` gates happen to precede it, and opened a window in the `Channel` constructor where the consumer dispatcher's `Task.Run` starts before `Session` is assigned. `CreateChannelOptions.ForConnection` already copies `ConnectionConfig` values into the channel options, so a readonly field set in the constructor removes the walk, both gates and the hazard.
- Resolve the options **once per operation**, into a local. The publish path resolved them twice - once for the span name and again for the injector - which breaks the "callers resolve once and read all options from the returned instance" rule that the resolver's own comment states, and lets a single span take its name from one configuration and its propagated context from another if the configuration changes in between. Passing the resolved instance into the header-population helper fixes the split read and removes a second `Session.Connection` walk per traced publish.

### What shipped (attempt three)

**The reference settles the API shape, and it is not a preference.** The OpenTelemetry .NET instrumentation guidance is explicit for library authors: use OpenTelemetry's `TextMapPropagator` "only when the built-in propagator cannot do the job, and only at the application root - never in libraries", and "libraries stay on `DistributedContextPropagator` regardless - bridging is an application-root concern", the named remedy being a small `DistributedContextPropagator` subclass wrapping the `TextMapPropagator`. The core client was already compliant: it has no OpenTelemetry package reference and propagates through `DistributedContextPropagator.Current`. What was *not* compliant was exposing `ContextInjector`/`ContextExtractor` as the public propagation extension point, because those exist precisely so an OpenTelemetry-shaped propagator can be substituted. **The shipped seam was the defect, not merely its fallback semantics.**

@danielmarbach also dismantled the premise the four options rested on: `v7.2.0`'s `ConnectionFactory` had no tracing members at all, so the per-connection layer is entirely unshipped and unconstrained by compatibility. The shipped type is a *defaults* type - complete, standalone, delegates pre-seeded - while the connection layer wants an *override* type: partial, `null` meaning inherit, not usable standalone. One type playing both roles is what created the pre-seeding that caused the propagation loss.

So: **`ConnectionTracingOptions`**, a new type for the connection layer, every member nullable. `bool? UseRoutingKeyAsOperationName`, `bool? UsePublisherAsParent`, and `DistributedContextPropagator? Propagator` - no delegates. `RabbitMQTracingOptions` is untouched as the process-wide defaults type, and its unshipped instance delegates become `internal` (they remain the storage the deprecated statics read and write). `RabbitMQ.Client.OpenTelemetry` ships `OpenTelemetryPropagator`, the bridge the guidance describes. Naming follows house style: `CreateChannelOptions` is already an override type in behavior and does not encode that in its name.

The statics are now `[Obsolete]` warnings, which the earlier constraint forbade only because no replacement existed. It does now.

Measured before committing to any of it, because each could have invalidated the design:

| Question | Answer |
|---|---|
| Is `DistributedContextPropagator` subclassable, and `Current` assignable, on **.NET Framework 4.8**? | Yes, at `DiagnosticSource` 9.0.4 and 10.0.0 both |
| Does a bridge reproduce today's OpenTelemetry behavior end to end? | Yes - header names, baggage value, consumer-side `Baggage.Current`, and publish/consume trace linkage all identical against a live broker |
| Does `ActivityContext` -> traceparent string -> `TryParse` lose anything? | No, including `tracestate` and the `Recorded` flag |
| Does `Propagator` need a `DiagnosticSource` bump? | No. `CreateW3CPropagator` is 10.x-only, but subclassing is not |
| Is `Propagators.DefaultTextMapPropagator.Fields` safe to read? | **No** - it is a no-op propagator returning `null` when only `OpenTelemetry.Api` is referenced, so the bridge guards it |

Two consequences worth knowing beyond this PR. `Baggage.Current` is OpenTelemetry state the client cannot reach, so the bridge sets it inside `ExtractTraceIdAndState` - a call the client already makes per delivery - and that is also where the header-less reset required by #1967 lives; a propagator supplied here must tolerate a null carrier. And `OpenTelemetry.Api` 1.15.3 depends on `System.Diagnostics.DiagnosticSource >= 10.0.0`, so installing `RabbitMQ.Client.OpenTelemetry` already lifts an application from 9.0.4 to 10.0.0, silently changing the client's emitted baggage header from `Correlation-Context=k=v` to `baggage=k = v` - a different header name *and* a different value encoding. Measured on `net8.0` and `net472`. That is independent of this PR and wants its own issue plus a release note.

Both carry-over findings are now structural rather than conventional: the span methods take an already-resolved `ResolvedTracingOptions`, so resolving twice per operation is no longer expressible, and `Channel.TracingOptions` is a readonly property assigned in the constructor from `CreateChannelOptions`, so the `Session.Connection` walk is gone. The resolution matrix is pinned by `TestTracingOptionsResolution`, verified by two mutations because the flags and the delegates fall back independently and one mutation does not reach both.

### The two halves have to be separable (second review round)

The first cut of the OpenTelemetry package put the whole fix in `AddRabbitMQInstrumentation(this TracerProviderBuilder, ConnectionFactory, ...)` and marked the builder-only overloads `[Obsolete]`. @danielmarbach pointed out that the new overload does not fit the generic-host pattern: the factory is registered with the container, so no factory instance exists at the point `WithTracing` configures the builder.

Checking the blast radius made this stronger than a taste question. `AddRabbitMQInstrumentation()` is the *entire* shipped surface of `RabbitMQ.Client.OpenTelemetry` - `PublicAPI.Shipped.txt` holds exactly that one entry - and it is the only call either README example made. So the branch was deprecating the one method anybody could be calling, pointing them at a replacement that structurally cannot be used in the pattern our own README documented as primary, and not updating the README.

The resolution splits the two concerns, which is what @paulomorgado had also asked for ("a process-wide static default, that could be overridden by each connection or connection factory"):

- `ConnectionFactory.UseOpenTelemetryTracing(...)` installs propagation on the owner. It needs no `TracerProvider`, so it can be called wherever the factory is built, including inside a DI registration.
- `AddRabbitMQInstrumentation()` and its `Action<RabbitMQTracingOptions>` overload are **not** deprecated. They subscribe the builder and set the process-wide *default*, documented as a default layer that a factory overrides rather than as a deprecated path.
- `AddRabbitMQInstrumentation(builder, factory, ...)` stays as the shortcut for when both objects are on hand, and now just delegates to `UseOpenTelemetryTracing`.
- Only the four `RabbitMQActivitySource` statics remain `[Obsolete]`: they are the unowned mutation surface #1981 reported, and the package writes them internally behind a suppression.

Repurposing `AddRabbitMQInstrumentation()` into a subscribe-only call, as the review sketch suggested, was rejected. It currently installs OpenTelemetry's `Baggage` propagation and honors `Propagators.DefaultTextMapPropagator`, and the client's built-in fallback (`DistributedContextPropagator.Current`) does neither. Silently dropping baggage propagation is a behavior break, not a bug fix, so it cannot ship in a minor release; a subscribe-only shape can be considered at the next major.

Also rejected: a DI-resolving overload. `OpenTelemetry.Api.ProviderBuilderExtensions` (netstandard2.0 and net8.0, depending only on `OpenTelemetry.Api` plus `Microsoft.Extensions.DependencyInjection.Abstractions`) exposes `AddInstrumentation<T>(Func<IServiceProvider, T>)`, so resolving the factory from the container inside the builder callback is feasible. It costs a new package dependency and assumes the application registered `ConnectionFactory` itself rather than a wrapper, a pool, or `IConnection`.

One trap was fixed while making the two paths consistent. Both now apply the OpenTelemetry delegates *before* invoking `configure`, so a caller can wrap or replace them; applied afterwards they would simply overwrite whatever `configure` had set. That was newly reachable on this branch, because before the delegates moved onto `RabbitMQTracingOptions` they could not be set through `configure` at all. Pinned by `TestProcessWideConfigureCanReplaceThePropagationDelegates`.

The README rewrite that went with this split has been reverted for now: it documented the
whole-object semantics as though they were intended, and it should be rewritten against whichever
of the four shapes above is chosen rather than against the shape that was found broken.

## Exception events are on a deprecation path

Raised by @tmasternak on #1978 and verified against the raw specification markdown, not the rendered site.

`docs/exceptions/exceptions-spans.md` is marked **Status: Deprecated**, directing readers to `exceptions-logs.md`. `exception.escaped` is deprecated outright. Both documents carry the same normative migration block for existing instrumentations that record exceptions as span events:

> - SHOULD introduce an environment variable `OTEL_SEMCONV_EXCEPTION_SIGNAL_OPT_IN` supporting the following values:
>   - `logs` - emit exceptions as logs only.
>   - `logs/dup` - emit both span events and logs, allowing for a phased rollout.
>   - The default behavior (in the absence of one of these values) is to continue emitting exceptions as span events (existing behavior).
> - SHOULD maintain (security patching at a minimum) their existing major version for at least six months after it starts emitting both sets of conventions.
> - MAY drop the environment variable in their next major version and emit exceptions as logs only.

Scope of the impact on this client: of the three signals `SetActivityError` sets, only `AddException` is affected. The `Error` status and `error.type` are prescribed by `recording-errors.md` and are unaffected. The deprecation is of the *recording API*, not of the ability to view events on spans - the SDK is expected to offer routing log-based events back onto spans.

Nothing in the .NET stack supports this yet, verified rather than assumed:

- On `System.Diagnostics.DiagnosticSource` 9.0.4, which this client references, none of `Activity.AddException`, `Activity.AddEvent` or `Activity.SetStatus` carries `[Obsolete]` or an experimental attribute. `RecordException` does not exist in .NET.
- `OTEL_SEMCONV_EXCEPTION_SIGNAL_OPT_IN` appears in no OpenTelemetry .NET assembly, including `OpenTelemetry.Api` 1.17.0, the current release.
- `OpenTelemetry.Instrumentation.AspNetCore` 1.17.0 still records exceptions via `Activity.AddException` behind its `RecordException` option.

So 7.3.0 keeps span events. `RabbitMQ.Client` 7.x is a stable major version and the guidance for those is to stay behaviorally compatible for now.

### Where the migration will actually be difficult

Two consequences, the second of which is a real defect in this client:

**No logging seam in the core.** `RabbitMQ.Client` has no `ILogger` dependency and logs through `EventSource`, which is not an OTel Logs API bridge. The core does, however, already have the right pattern: `RabbitMQActivitySource.ContextExtractor` and `ContextInjector` are settable static delegates the core calls and `AddRabbitMQInstrumentation` populates. An exception-recording delegate would follow that precedent, keeping the core free of a logging abstraction and letting the OpenTelemetry package decide between a span event and a `LogRecord`. That shape is easier to settle before `RabbitMQ.Client.OpenTelemetry` ships 1.0.0 (#1728) than after.

**The consumer callback exception is reported outside the `deliver` span's scope.** `exceptions-logs.md` states that "Exception events emitted by instrumentations that also record spans for the same operation MUST be associated with the corresponding span context." In `AsyncConsumerDispatcher`, the `deliver` activity's `using` scope closes at line 55, but `OnCallbackExceptionAsync` - the user-facing report of that same exception - fires at line 77, outside it. **Verified** with a probe reproducing that exact nesting: at the `OnCallbackExceptionAsync` call site, `Activity.Current` has reverted to the enclosing activity, and the `deliver` span is already stopped.

This costs nothing today, because the span event is added inside the scope at line 52 while the activity is still current. It becomes a MUST violation the moment exceptions are emitted as log records, because an application logging from its `CallbackException` handler would stamp the wrong `SpanId`, or none. The fix is to move the reporting `catch` inside the activity scope. Deliberately *not* done in the Group A PR: it is a scope change with no present-day symptom, so it belongs with the migration work and its own test.

Tracked in #1992.

## Semantic-convention gaps

Checked against the specification at `main`: `model/messaging/registry.yaml`, `docs/messaging/messaging-spans.md`, `docs/messaging/rabbitmq.md`, `docs/general/recording-errors.md`, `docs/exceptions/exceptions-spans.md`, `docs/exceptions/exceptions-logs.md`.

Stability context: every `messaging.*` attribute is **Development**, none is Stable. The Stable attributes appearing in the messaging span tables are all borrowed from other registries: `error.type`, `server.address`, `server.port`, and on the consumer tables `network.peer.address` and `network.peer.port`. So `messaging.*`-level changes are low-risk from the specification's own standpoint, and the client's attribute-name constants are `internal`.

### Span kind for `receive` - FIXED

`messaging-spans.md` maps operation types to span kinds:

| Operation type | Span kind |
|---|---|
| `create` | `PRODUCER` |
| `send` | `PRODUCER` if the send span's context is the creation context, otherwise `CLIENT` |
| `receive` | `CLIENT` |
| `process` | `CONSUMER` |
| `settle` | `CLIENT` |

`BasicGet` and `BasicGetEmpty` set `messaging.operation.type = receive` and were `ActivityKind.Consumer`; they are `ActivityKind.Client` as of #1980. `Deliver` (`process` -> `Consumer`) and `BasicPublish` (`send` -> `Producer`, and its context is what gets injected) are both correct.

### `messaging.rabbitmq.delivery_tag` was not a registry attribute - FIXED

The client emitted `messaging.rabbitmq.delivery_tag`; the registry defines `messaging.rabbitmq.message.delivery_tag`. Renamed in #1980 - the old name matched nothing, so nobody could have been reading it.

### `messaging.destination.name` did not follow the RabbitMQ convention - FIXED

`rabbitmq.md` note [1] specifies `{exchange}:{routing key}` on the producer side when both are present and non-empty, only the available one when just one is, and `amq.default` only when the default exchange is used *and* no routing key is provided. The consumer side is `{exchange}:{routing key}:{queue}`.

The client set the bare exchange name, or the literal `amq.default` whenever the exchange was empty regardless of routing key. #1980 computes both forms in `BuildDestinationName`, which takes an explicit producer/consumer role - inferring the side from whether a queue was supplied put `amq.default` on consumer spans, since a delivery legitimately has no queue to supply.

`BasicGetEmpty` was worse than non-conforming - it was wrong, hardcoding `amq.default` even though the queue was known. **Verified before the fix** with a named exchange `probe-ex`, routing key `warning`, queue `probe-q`:

```
span "publish warning"        kind=Producer  messaging.destination.name = probe-ex
                                             (convention: probe-ex:warning)
span "fetch warning"          kind=Consumer  messaging.destination.name = probe-ex
                                             (convention: probe-ex:warning:probe-q)
span "fetch (empty) probe-q"  kind=Consumer  messaging.destination.name = amq.default
                                             (the fetch never touched the default exchange)
error.type absent on all three.
```

Measured again after #1980, same exchange, key and queue:

```
span "publish probe-ex:warning"           kind=Producer  messaging.destination.name = probe-ex:warning
span "fetch probe-ex:warning:probe-q"     kind=Client    messaging.destination.name = probe-ex:warning:probe-q
span "fetch probe-q"                      kind=Client    messaging.destination.name = probe-q
                                                         messaging.rabbitmq.message.received = false
messaging.rabbitmq.delivery_tag absent everywhere; messaging.rabbitmq.message.delivery_tag carries it.
```

### Span names used the routing key, not `{destination}` - FIXED

The convention is `{messaging.operation.name} {destination}`, where `{destination}` prefers `messaging.destination.template`, then `messaging.destination.name`, then `server.address:server.port`. The client appended the routing key, which left the exchange out of span names entirely; #1980 appends the destination name. The spec does permit a system-specific span name format, but the permission belongs to the per-system convention: "Semantic conventions for individual messaging systems MAY specify different span name format and then MUST document it in semantic conventions for specific messaging technologies." `rabbitmq.md` specifies no alternative format, and an instrumentation library's own README is not where that permission can be exercised - so the old naming was a deviation from a SHOULD, not merely incomplete. The concrete defect was still the missing exchange. For server-named queues that also makes the span name high-cardinality, which the guidance on temporary and anonymous destinations warns against specifically.

### `fetch (empty)` was not a valid operation name - FIXED

`messaging.operation.name = "fetch (empty)"` encoded an outcome into the operation name. #1980 emits `fetch` with `messaging.rabbitmq.message.received = false` instead, and the outcome also remains legible from the destination, since an empty fetch names only the queue while a hit names all three parts.

**Three of the five attributes this client emits under `messaging.rabbitmq.` are its own, in a namespace the convention owns.** The v1.44.0 registry defines `messaging.rabbitmq.destination.routing_key` and `messaging.rabbitmq.message.delivery_tag` and nothing else under that prefix. `message.received`, `connection.is_reconnection` and `connection.automatic_recovery` are additions, so the convention assigns them no requirement level, no default and no sampling guidance, and a later upstream definition of any of those keys with different semantics or a different type would silently conflict with what this client already emits. `message.received` carries the most risk of the three, since it sits beside a real registry attribute under `messaging.rabbitmq.message.` and so reads as specified. Taking them upstream, or renaming them out of the convention's namespace, are the two ways to remove that exposure; neither has been done.

### Detecting an anonymous destination, and why the test is the `amq.gen-` prefix alone

A span name is an aggregation key, so a value that changes on every declaration gives a backend one operation per queue. The `{destination}` placeholder rule guards against that by allowing `messaging.destination.name` in a span name only when the destination is neither temporary nor anonymous. Before #1980 a fetch on a server-named queue produced `fetch amq.gen-TXm_2rj7...`.

What the detection covers, and what it misses, both follow from how the broker mints the name. `rabbit_guid:string/2` produces `<prefix>-<base64url(guid)>`, and `rabbit_amqqueue:derive_name_prefix/1` falls back to `amq.gen` only when `x-name-prefix` is absent, empty, or the wrong type. So the prefix test covers the default and leaves two holes, both needing a name's *provenance* rather than its text: a client that passes `x-name-prefix` gets `<prefix>-<base64url>` from the same generator and is equally unique per declaration, and a queue somebody deliberately named `amq.gen-something` is stripped for nothing. #2055 carries that.

**Do not copy the OpenTelemetry Java instrumentation's canonical-UUID arm.** It treats a bare UUID as generated because Spring AMQP mints queue names that way. In .NET a GUID is an ordinary deliberate queue name, and the arm matched 13 of this repository's own tests when tried.

`deliver` spans cannot carry `messaging.destination.anonymous` at all, because a delivery frame carries no queue; same gap as #2055. `messaging.destination.temporary` is never emitted either, since `autoDelete` and `exclusive` are not available at the span site, and the Java instrumentation returns `false` for it unconditionally.

Measured span names after the fix, with `messaging.destination.name` keeping the full value in every row including the generated one:

| case | span name | `messaging.destination.anonymous` |
|---|---|---|
| publish, named exchange | `publish probe-ex:warning` | absent |
| publish, default exchange + generated queue | `publish` | set |
| fetch, named queue | `fetch probe-ex:warning:probe-q` | absent |
| fetch, generated queue, hit and empty alike | `fetch` | set |
| deliver | `deliver probe-ex:warning` | absent, see above |

### Attribute coverage per span, measured against v1.44.0

Counted from spans captured against a live broker rather than read off the code, against each span's own table in `rabbitmq.md`:

| span | Required | Conditionally Required | Recommended | Opt-In |
|---|---|---|---|---|
| publish (Send) | 3/3 | 3/7 | 4/8 | 2/2 |
| fetch (Receive) | 3/3 | 4/8 | 0/8 | 1/2 |
| empty fetch (Receive) | 3/3 | 2/8 | 0/8 | 0/2 |
| deliver (Process) | 3/3 | 3/8 | 0/6 | 1/2 |

Every `Required` attribute is present on every span. The absent `Conditionally Required` ones are conditions this client does not meet: `messaging.batch.message_count` (it never batches), `messaging.destination.template` (RabbitMQ has no destination templates), `messaging.destination.temporary` (above), and on the empty fetch the routing key and delivery tag, there being no message. `error.type` is wired on publish and deliver; a failed `basic.get` creates no span at all, which is #2065.

The Opt-In column counts what the code *can* emit; since #1980 both of those attributes are off unless `IncludeMessageSizes` is set. The Recommended asymmetry, where only publish carries the server and peer attributes, is #2064.

### `messaging.message.envelope.size` and `body.size` are Opt-In, and now gated

Opt-In is defined as "instrumentations SHOULD populate the attribute if and only if the user configures the instrumentation to do so", with a separate "instrumentation that doesn't support configuration MUST NOT populate Opt-In attributes". That second sentence does not apply here, because this client does support configuration, so emitting them unconditionally was a SHOULD deviation rather than a MUST violation. Worth keeping straight: the two were conflated in review.

Both now sit behind `IncludeMessageSizes`, off by default, on `RabbitMQTracingOptions` and overridable per connection through `ConnectionTracingOptions`. `body.size` is gated in `PopulateMessagingTags`, which has the resolved options at every call site. `envelope.size` is gated inside `PopulateMessageEnvelopeSizeOnAmbientPublisherActivity`, which `SessionBase` calls for every AMQP method transmitted, behind the `PublisherHasListeners` guard. It reads the decision the publish span recorded when it resolved the options, not the options themselves: re-reading them per frame let a change while a publish waited give one span `body.size` without `envelope.size` (#2154).

### Sampling-relevant attributes at span creation time

`rabbitmq.md` repeats, per span, that certain attributes "can be important for making sampling decisions and SHOULD be provided **at span creation time** (if provided at all)". **The list is eight attributes, not three.** An earlier revision of this page named only `messaging.destination.name`, `messaging.operation.name` and `messaging.operation.type`; the sentence also names `messaging.system`, `messaging.destination.partition.id`, `messaging.destination.template`, `server.address` and `server.port`. Do not rely on the three-item version.

Measured, so it is not an inference: a listener whose `Sample` callback reads `ActivityCreationOptions.Tags` sees exactly the tags passed to `CreateActivity`, and those tags also land in `Activity.Tags` and are returned by `GetTagItem`. A span sampled `PropagationData` keeps its creation tags and gets no post-creation tags at all, which is what makes `TestSamplingRelevantAttributesReachTheSampler_GH1980` discriminating.

Five of the eight are settled. `messaging.system` was already a creation tag. The three messaging attributes are creation tags now, composed from `CreationTags` by `MessagingCreationTags` so the shared and per-span lists cannot drift, and deliberately not added to `CreationTags` itself because the ambient-pollution test requires connection spans to carry no messaging attributes. `partition.id` and `template` do not apply to this client.

`server.address` and `server.port` are **not** fixed and are not cheap to fix. They do not reach a publish span from the tracing call at all: `SessionBase` and `Connection.WriteAsync` tag `Activity.Current` from the frame-writing path, which is the only place the endpoint is known, and `RabbitMQActivitySource.BasicPublish` receives no endpoint. Moving them to creation time means plumbing the endpoint through `Channel.BasicPublishAsync`. Tracked separately.

The original audit did not list any of this, which is the more interesting fact - it checked attribute names and values and did not check *when* they are set.

Lower value, same gap: `messaging.destination.anonymous` and `messaging.destination.temporary` are Conditionally Required "If value is `true`" and are never emitted, though a server-named queue is knowable to the client at the `BasicGet` call site.

## The conformance matrix, and how to rebuild it

Reviewers kept finding one attribute gap at a time, because nobody on this side knew the convention well enough to enumerate them up front. The way out is to build the whole matrix once, pinned to a spec version, and let a reviewer check the table rather than the diff.

Pin the version. Everything below is **semconv v1.44.0**, fetched as source rather than read off the rendered site:

```
curl -sfL https://raw.githubusercontent.com/open-telemetry/semantic-conventions/v1.44.0/docs/messaging/rabbitmq.md
```

The four span tables there are `Send`, `Receive`, `Process` and `Settle`, and their columns are `Key | Stability | Requirement Level | Value Type | Description | Example Values` - the requirement level is the **third** column, which is easy to get wrong by index.

**Measure the emitted side, do not read it off the code.** A first attempt resolved attributes statically by following `PopulateMessagingTags` and reported `messaging.destination.name` missing from `publish`, which it plainly is not; it also treated operation-name values such as `publish` as attribute keys. A probe that starts an `ActivityListener` on `RabbitMQ.Client.*`, exercises publish, a fetch that hits, a fetch that misses and a delivery, and prints each span's sorted tag keys is both shorter and correct. Include a server-named queue: that is the case that revealed the span-name cardinality defect.

State of the matrix at v1.44.0: every `Required` attribute is emitted on all four spans. The `Conditionally Required` absences are conditions this client does not meet, with two exceptions tracked as #2064 and #2065, and `messaging.destination.anonymous`, which this work added.

**Watch for conditions that are unreachable rather than unmet.** `error.type` looked absent on all four spans because the probe only exercised success paths; it is wired on publish and deliver. On `basic.get` it is unreachable for a different reason - the span is created after the RPC returns, so a failed get produces no span at all (#2065). "Absent from a measurement" and "not implemented" are different findings.

## Context propagation

**Verified** against a live broker with the `Publisher` source deliberately left unlistened so hand-planted headers survive the injector. Every one of these produced an unparented `fetch` span with zero links and no exception: no headers at all, an unrelated header only, a malformed `traceparent` as bytes, `traceparent = null`, `traceparent` as an `int`, `tracestate` with no `traceparent`, an empty-string `traceparent`, and a legacy `Request-Id` only. A well-formed `traceparent` parsed correctly as `byte[]` and as `string`, producing both a parent and a link.

`DefaultContextGetter` handles only `byte[]`, which is *not* a defect: the broker returns header values as `byte[]` on the wire. It would only matter for an in-process carrier, which does not arise.

Two extractor fixes in Group A, one of which turned out not to be cosmetic:

- `OpenTelemetryContextExtractor` passed `props.Headers` to `Propagators.DefaultTextMapPropagator.Extract` with no null check. With null headers the getter dereferenced null once per propagator field; the outcome was correct only because `catch (Exception)` swallowed it. That blanket catch was load-bearing rather than defensive, and its logger line was commented out, so a genuine extraction failure was silent. Now: an early return for null `Headers`, a `carrier != null` guard in the getter, and a comment explaining that the catch is now defensive-only (a custom `IDictionary` reaching the header table could still throw from `TryGetValue`, and a failed extraction must not fail the delivery). That early return is *not* purely cosmetic, though: the non-early path also runs `Baggage.Current = parentContext.Baggage`, which resets ambient baggage to empty for a header-less message. Returning early skipped that reset, and because `Baggage.Current` is `AsyncLocal` and the consumer dispatcher reuses one async flow across deliveries, a header-less delivery then inherited the previous message's baggage. Fixed by resetting `Baggage.Current = default` in the early-return branch; `TestContextExtractorHandlesPropertiesWithNoHeaders_GH1967` was extended to seed non-empty baggage and assert the extract clears it.
- `DefaultContextSetter`'s comment said "Only propagate headers if they haven't already been set"; the code assigns unconditionally. The overwrite is the right behavior - the comment was wrong, and now says so.

Extraction and dispatch-loop invariants (#2154):

- `DefaultContextExtractor`, the process-wide path, returned early for a message without trace headers, so the propagator never ran and `OpenTelemetryPropagator`'s per-message baggage reset with it. It now always calls the propagator, as `PropagatorAdapter` already did; a propagator must therefore tolerate a `null` carrier on both paths.
- Both extractors parsed with the three-argument `ActivityContext.TryParse`, so an extracted context was local. They pass `isRemote: true`; `ParentBased` sampling decides on it.
- The extractor is application code and ran unguarded before the consumer callback, so one that threw dropped the delivery. `ExtractUpstreamContext` logs the exception and traces the message without its upstream context.
- `ActivityListener` `Sample`/`ActivityStarted`/`ActivityStopped` are also unguarded by .NET. A throw from start dropped a delivery or lost a fetch result; a throw from stop could leave the span as `Activity.Current` and re-parent later deliveries. `Activity.Start` makes the span current before notifying listeners, so after a throw the failed span is still current. `StartRabbitMQActivity`/`StartLinkedRabbitMQActivity` catch start failures, put back the span that was current before the start (none if that one has stopped, since the setter ignores a stopped span), and return null. `SafeDispose` catches stop failures and clears the span; its callers, the deliver and fetch paths, had nothing current before it. The publish and connection spans still stop with a bare `Dispose`, and `Activity.AddException` is unguarded too (#2218). #2198.
- A delivery span without an upstream parent falls back to `Activity.Current`, and the consumer dispatch loops inherited it from whatever created the channel: an application span, or after recovery the stopped `connection attempt` span. The connection main loop, recovery, heartbeat timers and the OAuth2 refresher inherited it the same way, so each reconnection's `connection attempt` span chained onto the previous one. All of them, and the socket write loop, now start under `ExecutionContextFlow.Suppress()` (copied inline in the OAuth2 package, which cannot see it) and see no caller `AsyncLocal` state (#2196). The dispatch loops also clear `Activity.Current` on entry, as they did for #2154, in case a .NET Framework pool thread still holds a span another callback left behind; that runtime behavior was not measured. Clearing only `Activity.Current`, as the dispatch loops first did, was not enough: OpenTelemetry's `Baggage.Current` is a mutable holder shared by reference with the captured context, so a delivery's baggage reset reached the channel creator and the other loops, and a channel created inside `SuppressInstrumentationScope` never traced its deliveries (#2197).
- A fetch runs on the caller's flow, and the extractor writes `Baggage.Current`, so a fetch replaces the caller's baggage with the message's, as a delivery does. Skipping extraction for a fetch without headers was tried and rejected: a previous fetch with headers had already written its baggage into the caller's flow, so it stayed. Leaving the caller's baggage alone needs the extractor to know it serves a fetch (#2212).

## Consumer concurrency: no defects found

**Verified** with 40 messages, `ConsumerDispatchConcurrency = 8` on both the factory and the channel, and a random 1-15 ms delay inside each callback to force interleaving:

```
publish spans 40, deliver spans 40
deliver spans parented to a span in the publish set   40/40
distinct deliver parent ids                          40
distinct deliver trace ids                            40
parent ids shared by more than one deliver span        0
Activity.Current inside the callback was that message's own deliver span  40/40
```

No mis-parenting, no context bleed across dispatch slots.

## Test coverage gaps

`TestActivitySource.cs` and `TestOpenTelemetry.cs` (4 tests) both live in `SequentialIntegration`, because `ActivityRecorder` and the activity sources are process-global. `TestOpenTelemetry.cs` drives the real SDK (`Sdk.CreateTracerProviderBuilder`, `AddRabbitMQInstrumentation`, `AddInMemoryExporter`); `TestActivitySource.cs` uses a bare `ActivityListener`.

Group A closed the first two gaps, adding six `_GH1967` tests to `TestActivitySource.cs`, one to `TestOpenTelemetry.cs`, and the `ActivityAssert.RecordsFailure` / `HasRecordedExceptionOnce` helpers:

- ~~**Error status** is asserted only on connection spans.~~ Now asserted on `publish` and `deliver`.
- ~~**Ambient-span pollution** has no coverage at all. `ActivityAssert.HasNoTag` exists and is used nowhere.~~ `HasNoTag` is now used for 11 tags in the ambient test, for three more after a publish in the same ambient scope, and for `messaging.message.envelope.size` on the connection span.

Three gaps found by the review of the Group A branch itself, all now closed:

- **Exception event *count* was unasserted,** so the duplicate-recording defect above went unnoticed. `HasRecordedExceptionOnce` fixes this; see that section.
- **Span parenting was unasserted.** All the new recorders set `VerifyParent = false`, which is unavoidable through the recorder - `ExpectedParent` has to be set before the recorder sees anything, and the ambient activity does not exist that early. `TestAmqpOperationsDoNotTagAnUnrelatedAmbientActivity_GH1967` now asserts `Assert.Same(appActivity, publishActivity.Parent)` directly instead, so scoping the tags to the publisher source cannot silently detach the publish span from the caller's trace. A detached span would show `Parent is null`, so the assertion is not vacuous.
- **The null-`Headers` extractor guard had no test.** `TestContextExtractorHandlesPropertiesWithNoHeaders_GH1967` pins the observable contract: no headers extracts to `default` without throwing, and the extract resets ambient baggage. The return-value half would also have passed *before* the fix (swallowing the `NullReferenceException` reached the same result), and protects the outcome if someone later narrows or removes that blanket `catch`. The baggage-reset assertion, added with the baggage fix above, fails on the pre-fix early return, so the test now guards a real behavior rather than only a latent one.

Closed by #1980:

- **Two assertions locked in the span-kind gap.** `TestOpenTelemetry.cs` and `TestActivitySource.cs` both asserted `ActivityKind.Consumer` for the `fetch` span; #1980 changed the kind to `Client` and updated both.
- **One assertion locked in the destination gap.** `TestActivitySource.cs` asserted `messaging.destination.name == "amq.default"` for the default-exchange case; #1980 updated it.

`ActivityRecorder.ShouldListenTo` is an exact source-name match, so a recorder constructed with `ConnectionSourceName` cannot see publisher or subscriber spans. Keep that in mind when reasoning about which tests would catch which regression.

### `ActivityRecorder` matches on span name, and the destination is in it by default

`UseRoutingKeyAsOperationName` defaults to **`true`**, so a publish span is named `publish <destination>` - `publish {exchange}:{routing key}` since #1980, and `publish <routing-key>` before it - not `publish`. `ActivityRecorder` matches `activity.OperationName` as a whole string, so a recorder built for `"publish"` records **zero** activities under the default configuration and fails with `Expected: 1 / Actual: 0` - no hint that the name is the problem.

Three of the five new tests hit this. Any new test that constructs a recorder with a bare operation name needs `TestActivitySource.PlainOperationNames`, a `using` scope that sets the flag false and **restores the previous value on dispose**.

The restore matters beyond politeness. The pre-existing parameterized tag tests set this flag and `TracingOptions.UsePublisherAsParent` without restoring them, so test outcomes depended on execution order, and `TestOpenTelemetry.TestDefaultTracingOptions` asserts the default is `true` - it would fail if an earlier test left it `false`. That was Group C's defect (process-global configuration, last writer wins) reproducing inside our own test suite. The suite-level reproduction is now fixed: a `TracingOptionsScope` snapshots both options and restores them on dispose, applied to all six parameterized tag tests. The underlying Group C API defect still stands.

## Documentation gap

`messaging-spans.md` states that an instrumentation using the message creation context as the parent of `process` spans SHOULD document that it does so, and MAY offer a configuration option. This client does exactly that by default (`UsePublisherAsParent = true`) and the option exists, but the `RabbitMQ.Client.OpenTelemetry` README documented only SDK wiring - not the trace structure, the span names, the attributes emitted, or either option.

**Mostly closed** alongside the Group C validation work. The README now documents the three activity sources and their span names, both options, and the scope of the configuration. Still missing: the emitted attributes, which belong with Group B, since that is where the attribute set changes.

One correction came out of writing it. Saying that `UsePublisherAsParent = false` attaches the publisher context "as a link instead" is wrong: `StartLinkedRabbitMQActivity` adds the link whenever the extracted context is non-default, in both modes, and the flag only feeds `parentContext`. So the flag drops the parent and leaves the link rather than swapping one for the other. Worth stating precisely, because this is the sentence the convention asks instrumentations to document and therefore the one a downstream consumer will quote.

## What was checked and found clean

- Activity disposal on every path, including the error branches through `BasicPublishCoreAsync`.
- `HasListeners()` / `IsAllDataRequested` guard pairing at all activity-creation sites.
- Exception recording on the connection spans (`IEndpointResolverExtensions.cs` sets both the event and the status, and deliberately leaves the parent connection activity alone when a later endpoint succeeds - Group A preserved that, routing it through `SetActivityError` and picking up `error.type` in the process).
- Public API surface parity between `net8.0` and `netstandard2.0`.
- `RabbitMQ.Client.OpenTelemetry` packaging: TFMs, signing, and the `otel-` MinVer prefix for independent versioning. SourceLink was not clean: the tree this was checked on built the package with none (#1972). CI now validates the symbols of every package (#2145).
- The `OpenTelemetry.Api` 1.15.3 pin, which is the oldest version without GHSA-g94r-2vxg-569j.
