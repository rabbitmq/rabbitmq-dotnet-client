# Connection Shutdown, Channel 0, and Cancellation

This document captures the connection/channel shutdown model of the 7.x client, with emphasis on the areas that are subtle enough to have produced real hangs (notably issues #1921 and #1960). It is written for maintainers who need to reason about what happens when a connection open is cancelled or aborted, how channel 0 gets torn down, and which cancellation token a shutdown handler actually receives.

## The central fact: channel 0 is special

Every connection has a hidden channel/session pair on channel number 0 (`_channel0` / `_session0` in `Connection.cs`). It carries connection-level methods (`connection.start`, `connection.tune`, `connection.open`, `connection.close`), not application traffic.

The single most important and least obvious fact about shutdown:

> **Session 0 does not subscribe to either connection-shutdown event.**

See `SessionBase` construction:

```csharp
// projects/RabbitMQ.Client/Impl/SessionBase.cs
protected SessionBase(Connection connection, ushort channelNumber)
{
    Connection = connection;
    ChannelNumber = channelNumber;
    if (channelNumber != 0)
    {
        connection.PreConnectionShutdownAsync += OnConnectionShutdownAsync;
    }
    ...
}
```

Application channels (channel number != 0) are shut down automatically when the connection shuts down, because their session is wired to `PreConnectionShutdownAsync`. That event handler chain ends in `Channel.OnSessionShutdownAsync -> OnChannelShutdownAsync -> _continuationQueue.HandleChannelShutdown(reason)`, which faults any pending RPC continuation with an `OperationInterruptedException`.

`PreConnectionShutdownAsync` is an internal event that fires *before* the public `ConnectionShutdownAsync`: `Connection.OnShutdownAsync` awaits every pre-shutdown handler to completion, then awaits the public handlers. The ordering is load-bearing - it guarantees every application session is closed before `AutorecoveringConnection.HandleConnectionShutdownAsync` (a public handler) starts automatic recovery. The subscribe in the `SessionBase` constructor and the unsubscribe in `OnSessionShutdownAsync` must target the same event; a mismatch leaks every closed session's handler onto the connection for its lifetime and re-fires session shutdown when the connection later closes.

Channel 0 has **no such wiring**. Its only shutdown path is `Connection.FinishCloseAsync`:

```csharp
// projects/RabbitMQ.Client/Impl/Connection.cs
// Only call at the end of the Mainloop or HeartbeatLoop
private async Task FinishCloseAsync(CancellationToken cancellationToken)
{
    _mainLoopCts.Cancel();
    _closed = true;
    MaybeStopHeartbeatTimers();

    await _frameHandler.CloseAsync(cancellationToken).ConfigureAwait(false);
    _channel0.SetCloseReason(CloseReason!);
    await _channel0.FinishCloseAsync(cancellationToken).ConfigureAwait(false);
    RabbitMqClientEventSource.Log.ConnectionClosed();
}
```

`Connection.FinishCloseAsync` runs in exactly one place: at the end of `MainLoop` (`Connection.Receive.cs`), after `ReceiveLoopAsync` returns or throws. In other words:

> **If `MainLoop` never runs to completion, channel 0 is never shut down.**

## Why an un-shut-down channel 0 causes a hang

When a `Channel` (including channel 0) is disposed while still `IsOpen`, its dispose path issues an abort:

```csharp
// projects/RabbitMQ.Client/Impl/Channel.cs  (DisposeAsyncCoreAsync)
if (IsOpen)
{
    await this.AbortAsync().ConfigureAwait(false);
}
```

`AbortAsync` funnels into `Channel.CloseAsync(ShutdownEventArgs, bool abort)`, which enqueues a `ChannelCloseAsyncRpcContinuation` and then awaits it:

```csharp
var k = new ChannelCloseAsyncRpcContinuation(ContinuationTimeout,
            IsOpen ? CancellationToken.None : cancellationToken);
...
AssertResultIsTrue(await k);   // <-- waits here
```

`await k` completes when one of:

1. a `channel.close-ok` frame arrives (normal case), or
2. the continuation is faulted via `HandleChannelShutdown` (channel shutdown), or
3. the `ContinuationTimeout` elapses (default 20s).

If the connection is already dead and channel 0 was never shut down, neither (1) nor (2) happens, so `await k` blocks for the **entire `ContinuationTimeout`** before failing. That is the observed "hang".

The continuation timeout is a self-contained `CancellationTokenSource`; note that `k`'s cancellation token deliberately does **not** include the user's token when the channel `IsOpen` ("we should really try to close the channel"), which is why a cancelled user token does not shorten this wait.

The source is created **unarmed** and armed only by `StartTimeout()`, which runs after the channel's RPC semaphore has been acquired, so that queueing behind another RPC is not charged against this operation's budget (#1964):

```csharp
// projects/RabbitMQ.Client/Impl/AsyncRpcContinuations.cs (AsyncRpcContinuation ctor)
// Deliberately unarmed: StartTimeout() arms it once the operation can actually be issued.
_continuationTimeoutCancellationTokenSource = new CancellationTokenSource();
```

Measure an expected stall from `StartTimeout`, not from the continuation's construction. When the budget elapses the continuation completes as **cancelled**, so the awaiter sees an `OperationCanceledException` rather than a `TimeoutException`; the token on that exception is the internal timeout token. That does *not* distinguish it from a caller cancel, which completes with a different internal token; the only signal available to a caller is its own token, and only in one direction (#1996, #2019).

## Issue #1921: hang when a CancellationToken fires during connection open

Symptom: `ConnectionFactory.CreateConnectionAsync(token)` could hang for the full `ContinuationTimeout` (not the 5s abort timeout) when `token` fired while the connection was being opened.

### The open path

```
ConnectionFactory.CreateConnectionAsync
  -> AutorecoveringConnection.CreateAsync         (AutomaticRecoveryEnabled, the default)
       -> endpoints.SelectOneAsync(...)           frame handler (TCP) connects here
       -> Connection.OpenAsync(cancellationToken) throws on cancellation
       -> catch: connection.CloseAsync(abort:true); connection.DisposeAsync()
```

On the failure path, `Connection.DisposeAsync` disposes `_channel0`. If channel 0 is still `IsOpen` at that point, the dispose-time abort hangs as described above.

### Four distinct root causes (all verified via a memory dump or a native-Windows repro)

The hang had more than one trigger. Causes 1-3 were confirmed by collecting a dump of a hung process and inspecting the async chains and object fields (see "Diagnostic method" below); cause 4 is .NET Framework specific and was confirmed with the native-Windows repro app at `projects/Applications/GH-1921/`. None was guessed.

1. **`MainLoop` blocked on a socket read during abort.** On abort, the main loop was not being cancelled, so it sat in `ReadFrameAsync` until a timeout, delaying `FinishCloseAsync`. Fix: cancel the main loop on abort.

   ```csharp
   // Connection.CloseAsync, in the finally that runs after transmitting connection.close
   MaybeTerminateMainloopAndStopHeartbeatTimers(cancelMainLoop: abort);
   ```

2. **The abort path did not wait for `MainLoop` cleanup.** The final `await _mainLoopTask.WaitAsync(cts.Token)` used a token linked to the user's (already-cancelled) token, so it returned immediately without letting `FinishCloseAsync` shut down channel 0. Fix: on abort, wait bounded only by the abort timeout, not the user token.

   ```csharp
   CancellationToken mainLoopWaitToken = abort ? timeoutCts.Token : cts.Token;
   await _mainLoopTask.WaitAsync(mainLoopWaitToken).ConfigureAwait(false);
   ```

3. **`MainLoop` never started at all.** `OpenAsync` used to check `cancellationToken.ThrowIfCancellationRequested()` *before* starting the main loop, and passed the token to `Task.Run`. If the token was already cancelled, either the pre-check threw, or `Task.Run(MainLoop, cancelledToken)` produced a task that went straight to `Canceled` without ever running `MainLoop`. Either way `FinishCloseAsync` never ran, so channel 0 was left open and its dispose hung. This is the sub-millisecond window that made #1921 look intermittent.

   Fix: start `MainLoop` as the first action in `OpenAsync`, before any cancellation is observed, and do not pass the token to `Task.Run` (the loop observes cancellation via `_mainLoopCts`).

   ```csharp
   internal async ValueTask<IConnection> OpenAsync(CancellationToken cancellationToken)
   {
       try
       {
           RabbitMqClientEventSource.Log.ConnectionOpened();
           _mainLoopTask = Task.Run(MainLoop);       // no token, runs before any cancellation check
           cancellationToken.ThrowIfCancellationRequested();
           await StartAndTuneAsync(cancellationToken).ConfigureAwait(false);
           cancellationToken.ThrowIfCancellationRequested();
           await _channel0.ConnectionOpenAsync(_config.VirtualHost, cancellationToken).ConfigureAwait(false);
           return this;
       }
       catch { /* abort + rethrow */ }
   }
   ```

   Precondition check: the frame handler (TCP socket) is already connected by the endpoint resolver before `OpenAsync` is called (see `AutorecoveringConnection.CreateAsync` and the non-recovering branch of `ConnectionFactory.CreateConnectionAsync`), so starting the main loop first is safe.

4. **netstandard2.0 / .NET Framework only: a parked `PipeReader.ReadAsync` never observes cancellation.** On .NET Framework, `PipeReader.ReadAsync` over a `NetworkStream` does **not** honor its `CancellationToken` once it is parked (this happens when open is cancelled before the protocol header is sent, so no server bytes ever arrive). Cancelling `_mainLoopCts` therefore cannot unblock the read: `MainLoop` stays parked in `ReadFrameAsync`, `_mainLoopTask` never completes, and fixes 1-3 have nothing to unwind. The abort-timeout wait from fix 2 burns its full budget, and because `MainLoop` never reaches `FinishCloseAsync`, channel 0 is left open and its later dispose stalls for a second timeout (the ~10s stacked-timeout stall seen on the `integration-win32` job).

   On net8.0 this does not happen: `Frame.ReadFromPipeAsync` awaits `reader.ReadAsync(mainLoopToken)` and that read observes cancellation, so `_mainLoopCts.Cancel()` alone unwinds the loop. The fix is therefore netstandard-only.

   Fix: on abort, force-close the socket up front so the OS aborts the parked read, letting `MainLoop` unwind promptly and run `FinishCloseAsync` (the single authoritative frame-handler close and channel 0 shutdown). The close touches **only** the socket, never the pipe reader/writer, so it cannot corrupt the single-consumer `StreamPipeReader` or race the `_frameHandler.CloseAsync` inside `FinishCloseAsync` (a second socket close is idempotent).

   ```csharp
   // Connection.CloseAsync, immediately before awaiting _mainLoopTask
   CancellationToken mainLoopWaitToken = abort ? timeoutCts.Token : cts.Token;
#if NETSTANDARD
   if (abort)
   {
       _frameHandler.CloseSocket();   // OS-level abort of the parked read; see IFrameHandler.CloseSocket
   }
#endif
   await _mainLoopTask.WaitAsync(mainLoopWaitToken).ConfigureAwait(false);
   ```

   `IFrameHandler.CloseSocket` was declared and implemented under `#if NETSTANDARD` only until #2022 unguarded both; `SocketFrameHandler` is the sole implementer, so the change affects nothing else. The pre-existing `#if NETSTANDARD2_0` guard in `AutorecoveringConnection.DisposeAsync` was widened to `#if NETSTANDARD` at the same time for consistency (behavior-preserving today, since both TFMs are `net8.0;netstandard2.0`).

### How the four fixes compose

- Fix 3 guarantees `MainLoop` **starts**, so `FinishCloseAsync` will run.
- Fix 2 guarantees `Connection.CloseAsync` **waits** (bounded by the 5s abort timeout) for that cleanup before returning, so the subsequent dispose does not race an open channel 0.
- Fix 1 guarantees `MainLoop` **exits promptly** on abort instead of blocking on a socket read (net8.0, where the read observes cancellation).
- Fix 4 provides the same prompt exit on netstandard2.0 / .NET Framework, where the parked read cannot observe cancellation and only an OS-level socket close will unblock it.

Measured effect on a delay-sweep repro (cancellation timer swept across 0-50ms, `ContinuationTimeout` set high to make hangs obvious):

| Build / platform                        | Worst case | Hang rate       |
| --------------------------------------- | ---------- | --------------- |
| Pristine main (Linux, net8.0)           | 60s        | ~50% (30/60)    |
| + fix 1 only (Linux)                    | 60s        | ~0.5%           |
| + fix 2 (Linux)                         | 60s        | ~1.5%           |
| + fix 3 (all three; Linux, net8.0)      | 40ms       | 0 / 2100        |
| Fixes 1-3 only, Windows net472          | 10.2s      | present         |
| + fix 4 (Windows net472)                | ~0.2s      | 0 / 200         |

## Issue #1960: shutdown handlers deadlock on the main loop token

A second, independent cancellation defect in the same subsystem. It surfaced as an intermittent `integration-win32` failure in `TestConnectionShutdown.TestAbortWithSocketClosedOutOfBandAndCancellation`, timing out at that test's 6s wait.

### The race

`SetCloseReason` uses `Interlocked.CompareExchange`, so the **first writer wins** and every later path is a no-op. When a socket dies out of band and the application aborts at roughly the same moment, two paths compete:

| | Winner | Reason minted | Token carried by `ShutdownEventArgs` |
| --- | --- | --- | --- |
| Path A | abort caller | `Application` / 200 | the **caller's** token |
| Path B | `MainLoop` (dead socket) | `Library` / 541 | `_mainLoopCts.Token` |

Path A is healthy: the caller's token fires on its own schedule, independent of the shutdown machinery.

### Why Path B self-deadlocked

`OnShutdownAsync` invokes shutdown handlers **sequentially** (`AsyncEventingWrapper.InvokeAsync`) and awaits each one. Meanwhile `_mainLoopCts` is cancelled only by `FinishCloseAsync` - which `MainLoop` reaches only *after* `HandleMainLoopExceptionAsync` returns, i.e. after every handler has completed.

So a handler that awaits `args.CancellationToken` - the documented way to observe "this connection is going away" - parked on a token that nobody could cancel until the handler itself returned. The handler waited out its own timeout while `MainLoop` waited on the handler. Worse, because invocation is sequential, no *later* handler could run either, which is why the test's `ConnectionShutdownAsync` fallback could not rescue the TCS.

### The fix

Cancel the main loop token *before* invoking the handlers, in `HandleMainLoopExceptionAsync` (`Connection.Receive.cs`):

```csharp
MaybeTerminateMainloopAndStopHeartbeatTimers(cancelMainLoop: true);
await OnShutdownAsync(reason).ConfigureAwait(false);
```

By that point the close reason is set and the connection is unrecoverably down, so an already-cancelled token is the *correct* signal: handlers unwind immediately instead of waiting for a liveness that will never return.

Note this touches **only** the Library / dead-connection path. It does not conflict with the #1888 invariant (`ConsumerDispatcherChannelBase`) that a shutdown token must not *always* arrive already-cancelled - that constraint concerns the Application close path, where the caller's token is still passed through untouched.

### Two traps worth remembering

1. **`IsOpen` is defined as `CloseReason is null`.** The first fix attempt added the cancellation to `Connection.CloseAsync`'s lost-the-race branch and was **dead code**: `AutorecoveringConnection.CloseAsync` only calls into the inner connection via `CloseInnerConnectionAsync()`, which is guarded on `_innerConnection.IsOpen` - already `false` once `MainLoop` set the reason. The repro, not the reasoning, caught this. Re-run the reproduction after every "obvious" fix.

2. **A pre-cancelled shutdown token breaks code that awaits on it.** Making Path B's token arrive already-cancelled exposed a latent bug in `Channel.PublisherConfirms.cs`: `MaybeHandlePublisherConfirmationTcsOnChannelShutdownAsync` did `_confirmSemaphore.WaitAsync(reason.CancellationToken)`, which *throws* on a cancelled token - so `MaybeSetExceptionOnConfirmsTcs` never ran and publisher-confirm waiters hung forever. Shutdown **cleanup** must not be gated on the shutdown's own token; it now uses a bounded wait with `CancellationToken.None` and faults the TCS even if the semaphore cannot be acquired. When changing token semantics, audit every consumer of `ShutdownEventArgs.CancellationToken`.

### Reproducing it

Not net472-specific, despite appearances. net472 merely *loses the race reliably* on a cold process: the abort path (`AutorecoveringConnection.CloseAsync -> StopRecoveryLoopAsync -> Connection.CloseAsync -> SetCloseReason`) takes ~10ms un-JITted versus ~0.1ms warm, and that latency is the entire race window. Iterations 2..N in one process all win the race, so an in-process loop shows at most `1/N` - which is why this looked like a rare flake for so long.

Two gates, in `projects/Applications/GH-1960/`:

- **`force-race` mode** - delays between the out-of-band socket close and `AbortAsync`, standing in for the JIT latency. Deterministic on any platform and TFM, including Linux/net8.0. The fast local gate: 5/5 fail pre-fix (~6.25s each), 0/5 post-fix (~0.25s each).
- **`repro.ps1`** - the faithful reproduction: builds net472 once, then runs one *cold* iteration per fresh process. Measured 20/20 failures pre-fix, 0/20 post-fix on native Windows.

The token state in the app's output is the discriminating signal: `cancellable,not-yet` on a `Library/541` reason is the bug; `cancellable,already-cancelled` is the fix.

## Issue #1968: a disposed `SemaphoreSlim` strands the second frame-handler closer

This one presented as a flaky net472 test - `TestCleanClosureWithSocketClosedOutOfBand` failing after exactly 30s with a bare `OperationCanceledException` - and was filed as `S-needs-investigation`. It is a library bug, and the platform and the test were both red herrings.

### The mechanism

`SocketFrameHandler.CloseAsync` acquired `_closingSemaphore` and, in its `finally`, **disposed** it without ever releasing it. `SemaphoreSlim` grants disposal no special meaning for pending async waiters: a second `CloseAsync` already parked in `WaitAsync` when the first disposes the semaphore stays pending **forever**.

Verified directly, and worth internalizing because it is counter-intuitive - all three wait forms hang, so a timeout is not an escape hatch:

| Wait form | Outcome after the semaphore is disposed |
|---|---|
| `WaitAsync(token)` with a 3s CTS | still pending at 8s |
| `WaitAsync(TimeSpan.FromSeconds(3))` | still pending at 8s |
| `WaitAsync(3s, token)` | still pending at 8s |

Not even the waiter's own cancellation token releases it. `Dispose()` itself does not throw, so the first closer sees nothing wrong.

### Why that reaches a user-visible 30s stall

`MainLoop`'s `FinishCloseAsync` calls `_frameHandler.CloseAsync`, so it is itself one of the concurrent closers. When it lost this race it never returned, which means:

1. `MainLoop` never completes, so `_mainLoopTask` never completes.
2. `Connection.CloseAsync` waits on `_mainLoopTask` (in `Connection.CloseAsync`, near the end of its `try`) and burns its full timeout.
3. That timeout was `InternalConstants.DefaultConnectionCloseTimeout` (30s), **not** the caller's 6s, because a non-abort close floored the caller's value at 30s. That floor is gone as of #1973 - it was never policy, only incidental scaffolding from PR #1809 - so a 6s close now takes 6s and this symptom no longer presents as a 30s stall. `Connection.ResolveCloseTimeout` is where the resolution happens. Note the mechanism the floor was masking, which still applies: the timeout feeds the same linked `CancellationTokenSource` as the caller's token, so a short value cancels the close handshake itself rather than only bounding the wait for it. A graceful close also honors `Timeout.InfiniteTimeSpan` (see #1973), and in exactly this stranded-`MainLoop` scenario that means there is no escape hatch at all: the wait never ends, no timer is armed, and the caller's token is neutralized while the connection is open. Nothing else can end it either. `FinishCloseAsync` runs `_mainLoopCts.Cancel(); _closed = true; MaybeStopHeartbeatTimers();` (`Connection.cs:636-638`) *before* it parks on the semaphore, so the heartbeat read timer is already stopped by the time the stall begins - and even left running it could not help, because `HeartbeatReadTimerCallback` counts missed beats only under `if (false == _closed)` (`Connection.Heartbeat.cs:97`). An abort deliberately does *not* take the exemption: it is always bounded, between 5 and 10 seconds.

Two things about the "forced socket close" that the timeout is often assumed to trigger. The first was #2022 and is fixed; the second is a separate mechanism:

- **On a timeout it was a no-op on every target framework, until #2022.** The fallback in the `catch` called `_frameHandler.CloseAsync(cts.Token)` with the very token whose firing produced the `catch`; `SocketFrameHandler.CloseAsync` observes it on its first `await` and returns before reaching `_socket.Close()`. There is no `#if` around that behavior, so it is not modern-.NET-specific - and that is now **measured on both runtimes** rather than read from source. `SemaphoreSlim.WaitAsync` with an already-cancelled token throws `TaskCanceledException` even when the semaphore is uncontended, leaving `CurrentCount` at 1, identically on .NET Framework 4.7.2 and net8.0. So the wait never enters despite the semaphore being free, and the cause is `SemaphoreSlim`'s own token check rather than contention.
- **The `#if NETSTANDARD` `_frameHandler.CloseSocket()` on the abort path is not a timeout path at all.** It sits *before* the `await _mainLoopTask.WaitAsync(...)` and is gated only on `abort`, so it runs whether or not the timeout ever fires. That is what unparks a stranded read on .NET Framework, and it is unrelated to the bound.
4. On netstandard2.0 the throwing frame is `TaskExtensions.DoWaitAsync`, which is inside `#if !NET`, so it surfaces as a bare `OperationCanceledException`.

Item 4 is the only platform-specific part, and it affects the *exception type*, not the hang. The 30-second duration was the tell that this tracked the close timeout rather than a merely-slow close.

### The fix

Release the semaphore instead of disposing it, and set `_closed` before releasing so the next waiter returns rather than repeating the close. A `WaitAsync` that faults now returns instead of proceeding - it must not run the close body without holding the semaphore. `SemaphoreSlim` only requires disposal once `AvailableWaitHandle` has been read, and this one never exposes it, so nothing leaks.

`_closed` is also now `volatile`. Both `CloseAsync` and `WriteAsync` read it outside any lock, on a field written by whichever thread happens to own the close, so those reads need acquire semantics rather than a value the JIT may keep in a register. The store paired with `Release()` is already ordered by the semaphore; the fast-path reads are not. `Connection._closed` (`Connection.cs:51`) is `volatile` for the same reason.

### Fixed in #2022: the forced socket close on a timeout

**Fixed.** `Connection.CloseAsync`'s fallback now calls the token-free `CloseSocket()` when the close budget has expired. `TestToxiproxy.TestTimedOutCloseStillClosesTheSocket_GH2022` pins it: it needs `RABBITMQ_TOXIPROXY_TESTS` and a toxiproxy instance, holds both stream directions with `Timeout = 0` toxics, asserts the frame handler's socket is disposed, and asserts the write loop finished. Verified to discriminate: it passes in 2 s with the fix and fails in 4 s with the `CloseSocket()` call removed. What follows is why the fix has the shape it does; three things were established, two by measurement and one by reading the protocol code.

**A token-free `_socket.Close()` is the only step here that cannot block.** Measured on .NET Framework 4.7.2 and net8.0: a write already parked on an unreading peer faults within 2-4 ms of `Socket.Close()`, with `IOException` from `NetworkStream` (a raw `Socket.SendAsync` gives `SocketException`; the close body swallows either). Left alone, the same write is still parked after 4 seconds, so the unparking is the close and not the delay. That matters because **the close body awaits `_writerTask` *before* `_socket.Close()`**, and per #1265 `WriteTimeout`/`SendTimeout` do not apply to async writes - so a writer blocked on an unresponsive peer is unbounded and the socket is never reached. Changing *which token* the fallback passes therefore does not fix the leak on its own.

**Closing the socket earlier in the close body is not an option.** `FinishCloseAsync` is "only call at the end of the Mainloop", so `SocketFrameHandler.CloseAsync` is on the **graceful** path too, and the client writes `connection.close-ok` through the same writer immediately before the main loop stops - `Channel.cs`, with a comment citing #1777: "Send the connection.close-ok message prior to closing within the client, because `ClosedViaPeerAsync` will stop the main loop". `_channelWriter.TryComplete()` followed by `await _writerTask` is what flushes that frame. Closing the socket first would drop it on every server-initiated close, turning a clean handshake into an abrupt disconnect that shows up as broker-side log noise rather than a failing test.

So the fix lives **in the fallback only**, guarded on `cts.IsCancellationRequested` so it fires on a timeout and not when the main loop merely faulted, where the budget is untouched. `CloseSocket()` came out of `#if NETSTANDARD` for it, which also gives net8.0 the escape net472 already had.

**Still open, and left so on purpose.** An abort that lost the `SetCloseReason` race reaches the same catch on its own shorter budget and can force the socket shut under a longer graceful close that is still awaiting `close-ok` - the #1777 truncation, by a different route. The fallback was a no-op before, so this is new in effect though not in shape, and bounding it needs the two close paths to agree on an owner rather than racing. Also unchanged: a forced close makes the main loop's read fault, so `IConnection.ShutdownReport` gains a `code=541` entry labeled "unexpected" for a condition the library caused on purpose.

**The `catch` in `SocketFrameHandler.CloseAsync` protects against one thing only.** It used to claim it also covered "another closer disposed the semaphore"; nothing has disposed this semaphore since #1976, and #1968 is the issue that established the release-rather-than-dispose protocol for it. Note what the guard does *not* imply: when the wait faults on an already-cancelled token the semaphore is free, so there is frequently no other closer at all and nobody else finishes the close - which is why the caller needs `CloseSocket` rather than trusting an owner to finish.

**`CloseSocket()` must not set `_closed`, and a revision of this fix did.** It looks like the obvious companion change - `_closed` is volatile and both `WriteAsync` and `CloseAsync` fast-path on it, so leaving it false over a dead descriptor looks like a race. It is not worth having. `CloseAsync` opens with `if (_closed) { return; }`, so setting it in `CloseSocket` makes **every** later `CloseAsync` a no-op, including the one `MainLoop` -> `FinishCloseAsync` performs and which this document calls the single authoritative frame-handler close. `_channelWriter.TryComplete()` then never runs, the write loop stays parked on `WaitToReadAsync` forever, `_writerTask` is never awaited, and neither pipe is completed: a leaked task rooting the handler, both pipes and the disposed socket, substituted for the file descriptor #2022 leaked - plus an unobserved write-loop exception, which is the hazard the #1930 comment in `WriteLoopAsync` exists to prevent. Measured on net8.0 by reflection 3 s after a timed-out close: with the store, `_writerTask.Status == WaitingForActivation` and `_channelWriter.TryComplete(null)` returns `true`, i.e. nobody ever completed it; without it, `RanToCompletion` and `false`. Worse on netstandard/net472, where `CloseSocket()` already ran *before* the main-loop wait on the abort path and `FinishCloseAsync` was the only cleanup, so every `AbortAsync`/`DisposeAsync` would have leaked its write-loop task on the one TFM that only `build-win32` compiles. The test now asserts the write loop completed, so this cannot come back silently.

Three justifications were offered for the store and none survive: a concurrent publish cannot reach `WriteAsync`, because `OnShutdownAsync` has already awaited the pre-shutdown wrapper and every `SessionBase` has set its close reason, so `TransmitAsync` throws `AlreadyClosedException` first; a heartbeat write is impossible, because `MaybeStopHeartbeatTimers()` disposes both timers in the `finally` that runs before this catch; and the OpenTelemetry network tags do not consult `_closed` at all - `SetNetworkTags` reads `RemoteEndPoint`/`LocalEndPoint`, which are ungated.

**What no test pins: the guard itself.** Calling `CloseSocket()` unconditionally rather than under `cts.IsCancellationRequested` leaves the whole suite green - 58/58 across the Toxiproxy, shutdown, close, dispose and semaphore tests. The guard's justification is the `close-ok` truncation above, and the catch is simply not reached on the paths where that would show. Treat the guard as reasoned, not as covered.

## Issue #1976: the same anti-pattern everywhere else

#1968 fixed one instance. An audit for the rest found **six** `SemaphoreSlim` fields in the client and **seven** disposal calls across three types - two more sites than the issue's own audit claimed, because it recorded `AutorecoveringConnection`'s two semaphores as never disposed when in fact both were.

| Field | Disposed in | Concurrent waiters |
|---|---|---|
| `MainSession._closingSemaphore` | `MainSession.Dispose` | `SetSessionClosingAsync` |
| `Channel._rpcSemaphore` | `Dispose(bool)` and `DisposeAsyncCoreAsync` | ~20 RPC sites |
| `Channel._confirmSemaphore` | `Dispose(bool)` and `DisposeAsyncCoreAsync` | publish path, shutdown cleanup |
| `AutorecoveringConnection._recordedEntitiesSemaphore` | `DisposeAsync` | ~30 recording sites |
| `AutorecoveringConnection._channelsSemaphore` | `DisposeAsync` | 4 sites |
| `SocketFrameHandler._closingSemaphore` | (fixed in #1968) | `CloseAsync` |

All seven disposal calls were removed. Proving no waiter can be parked at each of these sites is more expensive than simply not disposing, and there is nothing to reclaim: `SemaphoreSlim` only requires disposal once `AvailableWaitHandle` has been read, and no site in this client ever exposes it.

`MainSession._closingSemaphore` is the closest analog of #1968 and reachable the same way. `Connection.DisposeAsync` disposes the session after `AbortAsync` (`Connection.cs:594`), while `MainLoop`'s `FinishCloseAsync` independently calls `SetSessionClosingAsync`; if the latter is parked on the semaphore when disposal runs, `MainLoop` never returns. The `DefaultConnectionAbortTimeout` on that wait does not mitigate it - see the table above.

`Channel`'s two are worth noting for the same reason. `_rpcSemaphore` is awaited under the continuation's linked token, so `ContinuationTimeout` will not shake a stranded RPC loose. `_confirmSemaphore` is awaited during shutdown cleanup with a 5s timeout added *specifically* so a stuck semaphore cannot block shutdown - reasoning that does not survive the semaphore being disposed rather than merely held.

`_recoveryCancellationTokenSource.Dispose()` in `AutorecoveringConnection.DisposeAsync` was deliberately **kept**. A `CancellationTokenSource` is genuinely different: it owns a timer and registrations that need reclaiming, and cancelling it already released anything waiting on its token.

`MainSession._disposed` is now `volatile`, matching `_closing` and `_closeIsServerInitiated` beside it - `SetSessionClosingAsync` reads it from whichever thread reaches it, and disposal writes it from another.

### Testing this

`projects/Test/Integration/TestSemaphoreDisposal.cs`. The race is not deterministically forceable from the public API at every site, so the tests assert the invariant that makes it impossible: after a full dispose, every semaphore is still usable. `Wait(0)` throws `ObjectDisposedException` on a disposed instance and returns immediately otherwise, so it detects disposal without blocking - note that `CurrentCount` does *not* throw and cannot be used for this. A third test reflects over the assembly and fails if the set of `SemaphoreSlim` fields changes, so adding one forces a decision about its disposal.

Two things to know if you extend these tests. As of #1988 `AutorecoveringChannel.DisposeAsync` disposes its inner channel, so disposing the `IChannel` that `CreateChannelAsync` returns does reach `Channel`'s dispose path; the test captures `InnerChannel` beforehand only to inspect its semaphores afterwards. And use `BindingFlags.DeclaredOnly` when enumerating: `_rpcSemaphore` is `protected`, so `RecoveryAwareChannel` otherwise reports it a second time.

## Issue #1988: who owns the publisher-confirmation rate limiter

`AutorecoveringChannel` wraps a `RecoveryAwareChannel` and is what `CreateChannelAsync` returns whenever automatic recovery is enabled, which is the default. It never released anything the inner channel owned, so the inner channel's consumer dispatcher - a worker loop plus a `CancellationTokenSource`, created fresh per channel - was abandoned both when the wrapper was disposed and once per recovery cycle for the channel each recovery replaced.

The reason it could not simply dispose the inner channel was `Channel.DisposeAsyncCoreAsync` disposing the publisher-confirmation `RateLimiter`. That limiter belongs to the caller's `CreateChannelOptions`, not to any one channel: since #2034 the library copies that object per channel rather than handing the caller's own instance around, but the copy carries the limiter *by reference*, so a caller-supplied limiter still reaches every channel created from the caller's object and every channel a recovery rebuilds. The replacement therefore publishes through the very limiter its predecessor would have disposed. That was the root defect, and disposing only the dispatcher was a way around it rather than a fix for it.

So the ownership is corrected instead: a `Channel` no longer disposes the limiter, on either the sync or the async dispose path. The lifetime is the caller's. The library-created default (the `ThrottlingRateLimiter` the copy constructor supplies when there are no caller options, which is channel 0 and `CreateChannelAsync()`) is left to the garbage collector: it wraps a `ConcurrencyLimiter`, which was verified to hold no timer and no unmanaged handle, so there is nothing to reclaim. This is the same reasoning as the semaphores above, and it applies with more force here because the limiter has concurrent waiters on the publish path.

With that fixed, the wrapper disposes the whole inner channel: in `DisposeAsync`, and during recovery for the channel being replaced. The newly created channel is released from a lifetime `finally` in `AutomaticallyRecoverAsync` on every path that does not install it as the live channel - a failure in the setup that follows the creation - the `TakeOver`, which is an in-memory handover rather than an RPC, or the `basic.qos` or `tx.select` RPCs or the disposed-during-recovery branch - and unlike reaching into the dispatcher this also closes the channel on the broker. Those disposals are best-effort and log rather than throw, because they run in `finally` blocks where a throw would mask the exception already unwinding or fail an otherwise-successful recovery, and channel disposal can throw when the wait for a server-originated `channel.close` times out.

**That `finally` does not make every failed recovery leak-free, and it cannot.** A failure inside `CreateNonRecoveringChannelAsync` itself is not covered: the dispatcher and its worker tasks are built by the `Channel` constructor *before* `CreateAndOpenAsync` awaits `channel.open`, and neither that RPC nor `confirm.select` disposes the half-built channel on the way out, so the exception propagates with `newChannel` still `null` and the `finally` has nothing to release. Recovering against a node that has just restarted therefore still abandons one dispatcher per attempt. The fix belongs in `OpenAsync` / `CreateAndOpenAsync` and is not attempted here; the comment on that `try` says the same thing, and this paragraph previously claimed the `finally` meant "a failed recovery does not leak it", which is the case it misses.

A related defect surfaced while doing this and is fixed here too: `ThrottlingRateLimiter` overrode `Dispose(bool)` but not `DisposeAsyncCore()`. `RateLimiter.DisposeAsync` runs `DisposeAsyncCore` and then `Dispose(disposing: false)`, and the override's body was gated on `disposing`, so `await limiter.DisposeAsync()` disposed nothing: the inner `ConcurrencyLimiter` leaked and a "disposed" limiter kept handing out leases, making a use-after-dispose undetectable.

The consumer dispatcher's shutdown token is now captured once in its constructor rather than read from `_shutdownCts` per work item. `CancellationTokenSource.Token` throws `ObjectDisposedException` once the source is disposed, even if it was cancelled first, while a token already copied out stays usable. Reading it per work item meant a dispatcher `Dispose()` racing an inbound `basic.deliver` threw from the frame-receive loop, which nothing on that path catches, tearing down the entire connection rather than the one channel. Making dispatcher disposal reachable on the default recovery path is what would have exposed that.

Note on scope: `Channel.DisposeAsync` / `Channel.Dispose(bool)` are reachable through the public API for channel 0, which `Connection.DisposeAsync` disposes directly; what was previously unreachable was disposal of a channel obtained from `CreateChannelAsync` on a recovering connection.

Two holes remain, both pre-existing. **A connection's disposal disposes none of its channels** - `AutorecoveringConnection.DisposeAsync` clears `_channels` and nothing else - so `await using` a connection with channels still open reaches none of the above. That is benign for the parked worker, because session shutdown completes each work channel, but it means the wrapper's disposal is only reached when the application disposes the channel itself.

The other is deliberately left open. A `DisposeAsync` racing an in-flight recovery can still leave a recovery-installed channel open on the broker, because `DisposeAsync` and `AutomaticallyRecoverAsync` read and mutate `_disposed` and `_innerChannel` without a shared lock: the recovery can pass its `_disposed` check and install the new channel just after `DisposeAsync` aborted the old one. Note the mirror image, which is the same race read the other way: `DisposeAsync` snapshots `_innerChannel` once, but the `IsOpen` check and `AbortAsync` that follow re-read the field, so a recovery installing C2 in that window means the wrapper aborts C2 while disposing C1 - C2 is closed on the broker with its dispatcher never disposed, which is the leak this work targets. Closing that pre-existing race needs synchronization between dispose and recovery - the same coordination that made connection shutdown deadlock-prone in #1960 and #1921 - so it is tracked separately, as issue #2020, rather than folded into this fix.

## Issue #1996: a continuation timeout is cancellation, and cannot be told from a caller cancel

`AsyncRpcContinuation` used to try to surface a `TimeoutException` on top of the cancellation:

```csharp
if (tcs.TrySetCanceled(...))
{
    tcs.TrySetException(GetTimeoutException());
}
```

A `TaskCompletionSource` completes once, so the `TrySetCanceled` that guards the block is exactly what makes the `TrySetException` a no-op. It was dead from the first commit that introduced it (`cc16b1045`, #1750), whose own comment recorded the intent as an open question. 6.x did throw `TimeoutException`, from `BlockingCell.WaitForValue(TimeSpan)`, under a `// TODO do not use System.TimeoutException here`. The doubt was about that type specifically, in both generations, so the dead code is deleted rather than made live: whether an RPC timeout should be distinguishable at all, and by what type, is left open rather than settled by accident.

**Why the completing token is passed on every target framework.** Not because it identifies a timeout - it does not. A caller cancel completes with an internal linked token, so *both* outcomes complete with a token the caller does not own, and comparing `ex.CancellationToken` against your own reports a difference either way. The token is passed so that the completing token is a *real cancelled token* rather than `CancellationToken.None`, which is what a defaulted caller token also looks like. Passing it only under `#if NET` made netstandard report `None`, which was the whole netstandard defect on this branch. The `#else` `Register` overload supplies no token to the callback, which is why `state` is the continuation rather than the `TaskCompletionSource`.

**The timeout callback does not always win.** The linked source is created *after* the timeout registration, and cancellation callbacks run last-registered-first, so an awaiter released by the linked token can complete the source first and `HandleContinuationTimeout`'s `TrySetCanceled` then returns false. It is still the only timeout path when the broker never replies at all.

**What a caller can actually determine, and it is one-directional.** Verified against the three cases:

| scenario | `myToken.IsCancellationRequested` | verdict |
|---|---|---|
| timeout, no cancel | `false` | timed out - **correct** |
| cancelled before the frame is written | `true` | cannot tell - correct |
| cancelled mid-flight, then the budget expires | `true` | cannot tell - **conservative, was a timeout** |

So an *uncancelled* token means the operation definitely timed out, because the client never cancels a token it does not own. A cancelled one means "cannot tell", not "not a timeout": cancelling it does not abort the wait for the reply, since only the timeout token is registered against the `TaskCompletionSource`, so once the request is on the wire the operation runs its full budget. No false positives, only false negatives. #2019 tracks making it positively knowable.

A close on an open channel or connection is a further exception: those deliberately build the continuation with `CancellationToken.None` so a close already under way is not truncated, so a cancelled caller token there does not even imply the request was never sent.

**Paths that do not surface it as cancellation at all.** `CreateConnectionAsync` wraps it in `BrokerUnreachableException`; an abort swallows it, so `AbortAsync` can return successfully after waiting out the full budget; and topology recovery wraps it in a `TopologyRecoveryException`, which is logged and fails the recovery attempt. Waiting for a publisher confirmation is not bounded by this timeout at all.

Because `StartTimeout()` is the first statement inside the `try`, before `ModelSendAsync`, the budget is armed before the request is sent. Unless it is very small, a timeout therefore means the request reached the wire and the broker may still act on it.

## Issue #1997: every recovery operation must carry the recovery token

Topology recovery runs `RecoverAsync` on `RecordedExchange`, `RecordedQueue`, `RecordedBinding` and `RecordedConsumer`, and each must receive the recovery cancellation token, which is `AutorecoveringConnection._recoveryCancellationTokenSource.Token` and is cancelled only by `CloseAsync` / `DisposeAsync`. Note the shapes differ: exchange, queue and binding recovery each open a dedicated channel, declare or bind, then close it, so three operations per entity, while consumer recovery reuses the channel being recovered. Recovery also issues RPCs outside these four methods, notably the `basic.qos` and `tx.select` replays in `AutorecoveringChannel.AutomaticallyRecoverAsync`, and those must carry the token too; the reflection test in `projects/Test/Unit/TestRecordedEntityRecovery.cs` pins only the four `RecoverAsync` methods.

`RecordedConsumer.RecoverAsync` did not take a token, so its `basic.consume` ran with `CancellationToken.None`.

**What that actually cost, which is not what it looks like.** Cancelling an RPC's token does *not* shorten the wait for its reply. Only the continuation's own timeout token is registered against the `TaskCompletionSource` (`AsyncRpcContinuations.cs`, `UnsafeRegister(HandleContinuationTimeout, _tcs)`); the caller's token goes solely into `_linkedCancellationTokenSource`, which is exposed as `CancellationToken` but never registered against the TCS nor awaited, and linked-source propagation is parent to child, so cancelling the caller's token does not cancel the timeout source either. `TestAsyncRpcContinuation` states this outright. So once `basic.consume` is on the wire, the wait for `basic.consume-ok` runs to the broker's reply or to `ContinuationTimeout`, before and after this fix alike.

The real cost was earlier in the method. `Channel.BasicConsumeAsync` does `await _rpcSemaphore.WaitAsync(k.CancellationToken)` *before* `k.StartTimeout()`, deliberately, so that queueing behind another RPC is not charged against this operation's budget (#1964). That wait's only bounds are the holder releasing within roughly its own `ContinuationTimeout`, and the caller's token. With `CancellationToken.None` the second bound did not exist, and because `AutomaticallyRecoverAsync` assigns `_innerChannel = newChannel` *before* recovering consumers (deliberately, for #1140), application RPCs already contend for that same semaphore. Under sustained application traffic the recovery `basic.consume` could park there for an unbounded multiple of `ContinuationTimeout`. That is the window the token closes.

One consequence of threading it. The token becomes part of the continuation's linked token, which `DoHandleCommandAsync` hands to `HandleBasicConsumeOkAsync`, and that method opens with `ThrowIfCancellationRequested()`. So a `basic.consume-ok` arriving after recovery was cancelled is now refused and the consumer is removed from the dispatcher, where previously it was accepted. This is bounded rather than a leak: the recovery token is cancelled only by close or dispose, so the connection is going away and the broker discards its consumers with it.

The classification added for #1993 is unaffected and still needed. A protocol operation that outruns `ContinuationTimeout` completes its continuation as cancelled, so an `OperationCanceledException` is ambiguous by type alone, and `ShouldRetryRecoveryAfter` still has to consult the recovery token to tell a timeout (retry) from a cancelled recovery (do not retry).

**A related hazard, fixed here as well.** The entity-recovery loops follow a "release `_recordedEntitiesSemaphore`, await application code, re-acquire in a `finally`" pattern, and every re-acquire passed the recovery token. If the token is already cancelled the re-acquire throws, because `SemaphoreSlim.WaitAsync` observes the token before it looks at the count, so the `finally` completes without holding the semaphore and the outer `finally` in `TryPerformAutomaticRecoveryAsync` releases one it does not hold, raising `SemaphoreFullException` on a `SemaphoreSlim(1, 1)` that replaces the real cancellation - turning an orderly shutdown into a 541 internal error. Which handler is needed to reach it differed per loop: the exchange and binding loops need a `TopologyRecoveryExceptionHandler` whose condition matches, the queue loop needs only a `QueueNameChangedAfterRecovery` handler, and the consumer loop needed nothing at all until its release was guarded on `_recoveringConsumerAsyncWrapper.IsEmpty`. That guard narrowed the consumer case but did not remove it, because `RecoveringConsumerAsync` is public and any subscriber puts the release back.

All seven `_recordedEntitiesSemaphore` re-acquire sites - across the exchange, queue, queue-name-changed, binding and consumer loops - now pass `CancellationToken.None`. Fixing one and leaving six would have read as a fix while leaving the same failure reachable from the other three entity types.

Three waits are deliberately still cancellable, and none of them is a *semaphore-accounting* hazard, because each sits before the `try` whose `finally` releases the semaphore it waits on. The initial `_recordedEntitiesSemaphore` acquisition in `TryPerformAutomaticRecoveryAsync` is one; the two `_channelsSemaphore` waits in `RecoverChannelsAndItsConsumersAsync` are the others. Cancelling one ends the attempt with an `OperationCanceledException`, and so do the setup RPCs in `AutorecoveringChannel.AutomaticallyRecoverAsync` (`basic.qos`, `tx.select`, and the `_rpcSemaphore.WaitAsync(k.CancellationToken)` inside each), because only the topology-entity loops swallow cancellation via `HandleTopologyRecoveryException`. `TryPerformAutomaticRecoveryAsync`'s catch aborts any connection recovery opened, because `CloseAsync` can return without waiting for recovery and would then leave it open; when the recovery token is cancelled it aborts with 200 `ClosedDuringRecovery` rather than 541 `FailedAutoRecovery` (#2037).

**Why untokenized waiting is safe on those seven, and the one place it is not.** Apart from the initial acquisition just described, every acquirer of `_recordedEntitiesSemaphore` is one of the ten `WaitAsync` sites on that field in `AutorecoveringConnection.Recording.cs` - the file has twelve in total, the other two being on `_channelsSemaphore` - and each holds it only across in-memory mutation of `_recordedExchanges` / `_recordedQueues` / `_recordedBindings` / `_recordedConsumers`; where one of them awaits, it awaits another `Recording` method passed `recordedEntitiesSemaphoreHeld: true`, which does not re-acquire. None performs I/O or invokes application code while holding it.

**Fixed since, by #2041**, so the following describes what was wrong rather than what is: handlers now run after every channel has recovered and after the semaphore is released. See `docs/internal/recovery-event-handler-invocation.md`. The exception was a pre-existing bug rather than a property of this change, and it was the initial acquisition's critical section that contained it. `TryPerformAutomaticRecoveryAsync` calls `RecoverChannelsAndItsConsumersAsync` with `recordedEntitiesSemaphoreHeld: true`; that loops over the recovered channels calling `AutomaticallyRecoverAsync`, which reaches `Channel.RunRecoveryEventHandlers` (declared in `Impl/Channel.cs`, invoked from `AutorecoveringChannel` on `_innerChannel`) and invokes user channel-recovery handlers **while the semaphore is held**. A handler that declares an exchange calls `RecordExchangeAsync`, which waits on that same semaphore with no token at all, and never returns - recovery is then wedged for the connection's lifetime. **Tracked as issue #2038**, which also records that `BasicConsumeAsync` and `BasicCancelAsync` reach the same wait, so re-attaching a consumer from a recovery handler deadlocks identically, and that the connection keeps reporting `IsOpen == true` while every subsequent topology call on it blocks. Confirmed on `main`, and reproduced independently more than once: a probe registering an `IRecoverable.RecoveryAsync` handler that declares an exchange, with recovery forced by `rabbitmqctl close_all_connections`, stayed blocked past 25 seconds.

It could not deadlock the seven re-acquires even then, and **not** because it ran strictly after them: the channel loop ran each channel's `RecoverConsumersAsync` and then that channel's recovery handlers, so with two or more channels the first channel's handlers ran *before* the second channel's consumer loop. What made it safe was simply that this is all one sequential task - there is never a second holder to contend with, and a wedged handler meant the remaining consumer loops never started rather than blocking on a semaphore.

## Issue #2006: the consumer shutdown reason and why clearing it is safe

`AsyncDefaultBasicConsumer.ShutdownReason` documents itself as null unless the channel has shut down, but nothing ever cleared it, so after a recovered connection drop a consumer served deliveries again while still reporting the shutdown that triggered the recovery. `HandleBasicConsumeOkAsync` now clears it, because that is where the broker confirms the registration.

The shutdown always precedes the re-registration, by the ordering this document establishes above: the pre-shutdown chain reaches `SessionBase` teardown, which awaits `ConsumerDispatcher.ShutdownAsync(reason)` and so the dispatcher's worker, while recovery starts from a public `ConnectionShutdownAsync` handler. Every consumer's `HandleChannelShutdownAsync` has therefore run before recovery can clear anything.

Nothing in the suite can falsify that ordering. A test recording the order of a consumer's callbacks across a recovery stays green with the pre-shutdown `InvokeAsync` made fire-and-forget, so it was not added: the margin is too large to lose, the competing write needing a reconnect, handshake, `channel.open` and `basic.consume` after `Task.Delay(NetworkRecoveryInterval)` against one already-queued work item. Do not read the green suite as evidence the sequential awaits are what make it work.

The clear is skipped when the work item's token is already cancelled, so a registration confirmed on a dying channel records nothing at all - no tag, no `IsRunning`, no clear. An unconditional clear would leave a dead channel reading as healthy; the stale reason is the fail-safe answer. `IsQuiescing` reads the shutdown token, so the dispatcher cannot report quiescing while the token a work item carries is still live (#2074).

The token check and the writes run under one lock, which `HandleChannelShutdownAsync` and `OnCancelAsync` also take (#2016). Every path that queues shutdown items calls `Quiesce()` first (`Channel.OnSessionShutdownAsync`, and the dispatcher's own dispose), so a consume-ok that takes the lock after the shutdown sees a cancelled token and records nothing, and one that takes it before is overwritten by the shutdown. Either way the consumer rests at (reason, `IsRunning` false). The properties read under the same lock, so each reflects a completed callback; reading both is still two reads, which a callback can fall between.

Before #2016 the check and the writes were separate steps, and above a dispatch concurrency of one nothing orders a consume-ok against a shutdown item. Driving the two callbacks concurrently, three runs of 400,000 trials cleared the reason despite a recorded shutdown 881, 1060 and 1272 times, mostly leaving a null reason with `IsRunning` false; a 12-core box got 3510, 6083 and 2977. `TestConsumerStateConcurrency` fails on every run against that code. Do not move the token check out of the lock: the window comes back and that test catches it.

The lock orders the consumer's own state, not dispatch. Above a concurrency of one, deliveries and lifecycle callbacks for one consumer still run in parallel, so `ReceivedAsync` can run before `RegisteredAsync` finishes, a cancel-ok that overtakes its consume-ok leaves the consumer reading as running, and `AsyncEventingBasicConsumer` can raise `RegisteredAsync` after `ShutdownAsync`. That half of #2016 is open.

Known limits, not fixed here. The value is per consumer instance rather than per tag, so one confirmed registration clears it for an instance registered under several tags. `IsRunning` has the mirror-image problem on cancel. A suppressed registration leaves an empty `ConsumerTags` payload and still receives already-queued deliveries, which is #2073.

## Write-loop failure and body ownership (#2108)

A write-loop failure records the exception on the frame handler, completes the outgoing channel with it, then calls `CloseSocket()`. Completing the channel releases blocked publishers, including one that may hold the publisher-confirmation semaphore needed by shutdown. Closing only the socket interrupts the receive loop on both target frameworks. The receive loop records the connection shutdown, closes application sessions, starts automatic recovery when enabled, and reaches `FinishCloseAsync` for transport cleanup. None of this waits for missed heartbeats. When the read fails with an I/O error after the write loop has failed, the write loop's exception becomes the shutdown cause and the read's goes to the shutdown report; any other cause, such as the peer's end of stream, is kept. The exception can come from application code, so its `Message` is read defensively.

Closing a socket with a read pending is abortive in .NET on Linux and on Windows, so frames still in the client's send queue are lost to the reset (#2124). Shutting the socket down first does not fix it: inbound data after the shutdown still resets the connection, and ending the pending read with end of stream makes the frame reader spin on a partial frame (#2106). The frame handler captures its endpoints when it is created, because tracing and shutdown handlers read them after the write loop has disposed the socket.

Calling `CloseAsync` from the writer would await the writer's own task. Setting `_closed` in this path would skip the authoritative cleanup, as described under #2022. `CloseSocket` does neither and tolerates a concurrent socket close. `CloseAsync` observes a failed writer task and completes each pipe independently, so neither the writer failure nor a failed final flush skips releasing the reader's buffers.

An owner-backed publish retains application memory until the write loop serializes it, and reading that memory can throw after method and header bytes have entered the pipe, so a serialization failure terminates the connection. Skipping the failed frame and continuing does not work, even if the body were checked before anything is written. Without publisher confirmations the publish has already returned successfully, so it would be dropped silently. With them it has taken a sequence number, while the broker numbers only the publishes it receives, so every later confirm on the channel would complete the wrong publish. A publish without an owner copies the body before enqueueing and can instead fail on the caller's thread.

`BodyOwner.Dispose` contains exceptions from application cleanup and its logging. The rejection and ownership-transfer paths in `SessionBase`, `Channel` and `AutorecoveringChannel`, including the disposed recovery wrapper, use that policy, so the original validation, cancellation, or closed-channel exception remains the caller's result. A null `CachedString`, `PublicationAddress` or extension-method `channel`, rejected in `Channel` or `IChannelExtensions` before anything else takes the owner, goes through `BodyOwner.DisposeOwnerAndThrowIfNull`, which disposes it and then throws `ArgumentNullException` (#2101). A frame clears its owner before invoking cleanup; ownership still transfers once, and queue rejection disposes the frame that never reached the reader. An owner that blocks remains prohibited by the public API contract: catching exceptions cannot make blocking cleanup safe.

## Issue #2066: a reply sent after the write loop has stopped

`SocketFrameHandler.WriteAsync` only queues a frame; it never raises the socket's `IOException`. Once the writer is completed, by `WriteLoopAsync` after a failed write (#1930) or by `CloseAsync` before it sets `_closed`, a send fails with `ChannelClosedException`, an `InvalidOperationException`, wrapping the write loop's exception in the first case and nothing in the second. The exception is an unwrapped `OperationCanceledException` instead when the internal, test-only `SocketFlushTimeout` fired. A handler on the receive path that lets it escape reaches `MainLoop`'s general catch, and the connection reports `InternalError` (541) with the `ChannelClosedException`.

The two courtesy replies, `basic.cancel-ok` and `connection.close-ok`, therefore tolerate it. `HandleConnectionCloseAsync` catches it around the send alone and still calls `ClosedViaPeerAsync`, because the broker's `connection.close` carries the real reason. Adding it to the outer filter beside `IOException` would skip that call and leave the main loop reading until the socket drops. Against a local broker that came 30 seconds later as a reset, and the connection reported 541 with the `IOException` instead of the broker's 320. `AlreadyClosedException` from the send still skips `ClosedViaPeerAsync`: session 0 gets a close reason only in `Connection.FinishCloseAsync`, after `_closed` is set, so the connection's reason is already recorded and `ClosedViaPeerAsync` would throw the same exception.

`basic.cancel-ok` is queued before the cancel reaches the consumer, and not awaited, because the receive loop is what sends it: on a write queue a broker has stopped draining, as under a memory or disk alarm, an awaited send parked the loop. Queued that early, it stays ahead of a re-consume under the same tag from the consumer's cancel callback. That ordering matters because a 4.3.7+ broker keeps a consumer it cancelled for a delivery timeout until the reply arrives or 10 seconds pass (read in `rabbit_channel.erl`, not measured). Still open (#2096): `channel.close-ok` and `channel.flow-ok` are awaited on the receive loop and let `ChannelClosedException` escape, and the `connection.close` sent by `HardProtocolExceptionHandlerAsync` lets it escape `MainLoop` without running `FinishCloseAsync`.

## Relevant timeouts

These are easy to confuse; distinguishing which one a hang tracks is the key diagnostic signal.

| Constant / setting                         | Default | Meaning                                             |
| ------------------------------------------ | ------- | --------------------------------------------------- |
| `ContinuationTimeout`                      | 20s     | Max wait for an RPC reply (e.g. `channel.close-ok`), armed by `StartTimeout`; surfaces as cancellation, not `TimeoutException` |
| `HandshakeContinuationTimeout`             | 10s     | Continuation timeout during the AMQP handshake      |
| `InternalConstants.DefaultConnectionAbortTimeout` | 5s | Default abort budget, and the floor an abort is raised to |
| `InternalConstants.MaxConnectionAbortTimeout` | 10s | Ceiling an abort is capped at, however much was asked for (#1973) |
| `InternalConstants.DefaultConnectionCloseTimeout` | 30s | Default graceful close budget. Since #1973 it is only the default, **not** a floor: a caller's smaller value is honored down to `MinConnectionCloseTimeout` |
| `InternalConstants.DefaultChannelDisposeTimeout`  | 5s  | Wait for server-originated channel close on dispose |
| `InternalConstants.MaxCancellationTokenSourceDelay` | 24.86d | Largest bound the timer accepts on any runtime a build can load on; a larger graceful timeout is clamped to it, **not** treated as unbounded, and so are `RequestedConnectionTimeout`, `ContinuationTimeout`, `HandshakeContinuationTimeout` and the socket timeouts (#2029). An abort budget is never compared against it |
| `Timeout.InfiniteTimeSpan` as a graceful close timeout | none | **No budget at all.** A graceful close honors it (#1973), so a hang here matches no duration; an abort caps it at 10s |
| `InternalConstants.MinConnectionCloseTimeout` | 1s | Floor for a graceful close, including `TimeSpan.Zero` and negatives. Small on purpose: below roughly this, the timeout cancels the close handshake before `connection.close` is transmitted, and that cancellation escapes before the teardown block, so the socket stays open and the broker keeps the connection while `IsOpen` reports false (measured) |

A close that hangs with no duration matching any row is the `Timeout.InfiniteTimeSpan` case in the last row; do not rule out the close path just because no timeout value fits. A hang whose duration matches `ContinuationTimeout` (not the 5s abort timeout) points at an un-completed RPC continuation - the channel-0 abort described here. A stacked pair of 5s stalls (~10s) on .NET Framework points at cause 4: the abort-timeout wait plus a subsequent channel-0 dispose timeout.

## Diagnostic method

This bug was intermittent (sub-millisecond timing window) and involved suspended async state machines, so thread stacks alone were useless. The workflow that worked:

1. **Reproduce deterministically.** A small console app swept a `CancellationTokenSource.CancelAfter` delay across microsecond values around the TCP-connect / handshake boundary, running many iterations per delay and counting how many exceeded a threshold. Setting `ContinuationTimeout` high made any hang unmistakable. This app lives at `projects/Applications/GH-1921/` and multi-targets net8.0 and net472 so both platform behaviors can be exercised natively on Windows.

2. **Set the continuation timeout high, not low.** A large timeout turns a "flaky slow test" into a clear multi-second stall you can catch and dump.

3. **Capture a dump of the hung process.** On WSL/Linux with `kernel.yama.ptrace_scope=1`, `createdump` cannot attach to a sibling/parent process. Instead, have the repro hold the hung task alive (`await Task.Delay(...)`) and attach from another shell:

   ```bash
   dotnet-dump collect -p <pid> -o hang.dmp --type Full
   ```

4. **Read async chains, not thread stacks.**

   ```bash
   printf 'dumpasync\nexit\n' | dotnet-dump analyze hang.dmp
   ```

   This walks the continuation graph on the heap. The #1921 hang showed a chain ending at `Channel.CloseAsync` awaiting a `Task<bool>` (the RPC continuation), reached from `Channel.DisposeAsyncCoreAsync <- Connection.DisposeAsync <- AutorecoveringConnection.DisposeAsync <- ...CreateAsync (catch)`.

5. **Confirm object state with `dumpobj`.** The decisive evidence for fix 3 was dumping the `Connection` instance and observing `_closed == false` together with `_mainLoopTask` having a `null` task scheduler and `RanToCompletion` flags - proving `_mainLoopTask` was still the constructor's `Task.CompletedTask` and `MainLoop` had never run.

   ```bash
   printf 'dumpheap -mt <MethodTable>\ndumpobj <addr>\nexit\n' | dotnet-dump analyze hang.dmp
   ```

6. **Prove the fix with the regression test both ways.** Revert only the suspected fix, confirm the strengthened test fails for the full `ContinuationTimeout`, then restore and confirm it passes. This guards against a test that passes for the wrong reason.

## Testing

### #1960

`TestConnectionShutdown.TestAbortCancellationWhenMainLoopWinsCloseReasonRace_GH1960` is the deterministic counterpart to `TestAbortWithSocketClosedOutOfBandAndCancellation`. It delays before `AbortAsync` so `MainLoop` wins the reason race on every platform and TFM, rather than relying on cold-start JIT latency that only net472 provides.

It asserts more than "the TCS completed": it asserts the channel shutdown handler was released **by its own cancellation token** and not by the `ConnectionShutdownAsync` fallback. Without that assertion the test would pass on a build where the handler is still parked, since the fallback also completes the TCS. Verified to fail at the 6s bar with the fix reverted.

### #1968

`TestConnectionShutdown.TestConcurrentFrameHandlerCloseDoesNotHang_GH1968` calls `CloseFrameHandlerAsync()` twice concurrently, which is the minimal deterministic form of the `MainLoop` race. Two direct closes are used rather than trying to time the real race, and the result is not platform-specific: verified failing at the 6s bar on net8.0/Linux with the fix reverted (`TimeoutException`), passing in ~140ms with it. The pre-fix signature is a task left in `WaitingForActivation` indefinitely.

### #1976

`projects/Test/Integration/TestSemaphoreDisposal.cs` - see "Testing this" under #1976 above. Verified to fail with the fix reverted, naming all five reachable disposal sites across the two runtime tests, while `SocketFrameHandler._closingSemaphore` still passes because #1968 already fixed it.

### #1921

The regression test (`projects/Test/Integration/TestConnectionFactory.cs::TestCreateConnectionAsync_CancellationDuringHandshake_CompletesQuickly`) sweeps short cancellation delays (0us .. 50ms) with a 30s `ContinuationTimeout` and asserts each attempt completes in under 3s. The wide `ContinuationTimeout` is deliberate: it makes a regression manifest as a ~30s stall rather than a subtle few-second delay that a slow CI runner could mask.

The test is a timing assertion and does not assert a specific exception type. It catches the only two exceptions `CreateConnectionAsync` can surface: `OperationCanceledException` (rethrown when the token was the cause) and `BrokerUnreachableException` (the wrapper for any other handshake failure, including the Windows DNS-cancel `SocketException`). Anything else escapes and fails the test.

### #1997

`projects/Test/Unit/TestRecordedEntityRecovery.cs` holds two tests covering two different failures.

`EveryRecordedEntityRecoveryAcceptsACancellationToken_GH1997` pins the set of entity `RecoverAsync` methods and requires each to take a *required* `CancellationToken`, so adding an entity, or defaulting the token, is a deliberate act. Verified by mutation: making the token optional fails the test. It is a signature check, so on its own it cannot see a method that accepts the token and then ignores it - keeping the parameter and passing `CancellationToken.None` in the body is a one-word change, it is the shape a refactor really takes, and before the behavioral test below existed it was measured to leave the whole suite green. It no longer does: under that mutation the suite now fails 1 of 225, which is exactly the test below.

`RecordedConsumerActuallyPassesTheTokenToBasicConsume_GH1997` closes that gap by pinning the body. It drives `RecordedConsumer.RecoverAsync` against a `DispatchProxy` `IChannel` that captures the token `basic.consume` was handed, asserts `basic.consume` was reached at all so the test cannot pass vacuously, and then asserts the captured token is the one supplied. `net8.0` only, because `DispatchProxy` does not exist on `net472`; the behavior is framework-independent. Note the `#if NET` guard only ever bites in the `build-win32` job - `Unit.csproj` adds `net472` solely under `IsOSPlatform('Windows')`, so a Linux run targets `net8.0` alone and never compiles the excluded branch. Do not assert the token with `Assert.Equal`: `CancellationToken` does not override `ToString()`, so the failure prints `System.Threading.CancellationToken` for both expected and actual and says nothing - measured, and the reason the test asserts on `Equals` with a message naming `CanBeCanceled` and whether the captured token is `CancellationToken.None`.

What still has no test is the cancellation *latency* the fix improves. `TestToxiproxy.TestConsumerRecoveryContinuationTimeoutIsRetried_GH1993` already builds the necessary state (a `RecoveringConsumerAsync` handler plus a downstream `timeout` toxic so the consume goes out but the reply cannot return), so adding a concurrent close with a stopwatch assertion there is the natural way to reach it.

### #2006

`projects/Test/Unit/TestConsumerShutdownReason.cs` covers the state transitions with no broker; `TestConsumerRecovery.TestConsumerShutdownReasonIsClearedAfterRecovery_GH2006` covers them against one, using a delivery rather than the registration event as its barrier so a recovery that re-registered and then failed cannot satisfy it.

Verified by mutation: deleting the early return, moving either the tag write or the `IsRunning` write above it, each fail one test, dropping `Cancel()` from `Quiesce()` fails two, and the integration test fails with the clear reverted.

One change has no test, and it is a gap rather than a decision: deleting `AsyncEventingBasicConsumer`'s suppression of `RegisteredAsync` leaves the suite green, and it is cheap to cover without a broker.

### Stalling a connection in the Toxiproxy tests (#2072)

Four tests need the broker's reply withheld while the connection stays open, so a continuation timeout fires rather than the socket failing. They use a `timeout` toxic with `Timeout = 0` on the downstream direction, which stops data without closing the connection **on Linux**. Windows has not been shown to behave the same way: see #2083.

**Do not use a `BandwidthToxic` with `Rate = 0` for this.** That is what they used until #2072, and it worked by accident: a non-positive rate left Toxiproxy's packet-splitting loop with a split size of zero, emitting empty chunks forever without forwarding the payload. Shopify/toxiproxy#764 fixed that hang on purpose in 2.13.0, where a non-positive rate now falls through to the unthrottled send path, so the tests stopped blocking and asserted nothing. The hang is not coming back, and the image is unpinned again on the strength of the `timeout` toxic.

Measured on 2026-10-18, **all of it on Linux**: against 2.13.0 the rate-0 version failed three of the four locally, and the `timeout` version passed the whole class on 2.13.0, on 2.12.0, and twice through the unpinned setup script. A separate probe held a connection open past 45 seconds under the toxic at a 60-second heartbeat with no traffic in flight, which is where the "without closing the connection" claim above comes from. A heartbeat does not interfere on that platform, because the continuation timeouts under test are milliseconds to seconds while the stall only has to outlast them.

**None of that transfers to Windows, and taking it as platform-independent was the mistake.** `TestRpcContinuationTimeout_GH1802` has since failed once in four `integration-win32` runs of identical code, with the client observing `EndOfStreamException: Pipe is completed` inside the 5 ms window it depends on. #2083 carries it, and the fix shape there is to assert the invariant rather than which exception wins the race.

The two `Rate = 1` toxics are a different mechanism and are unaffected: they throttle the write path rather than stalling a reply.

**Both container images stay floating, deliberately.** `gha-setup.sh` runs `ghcr.io/shopify/toxiproxy:latest` and `rabbitmq:management` with `--pull always`, so an upstream release that breaks this client shows up in CI on the next run rather than whenever someone remembers to bump a pin. That is the point: the cost is an occasional morning of red pull requests, and the alternative is testing against versions the project no longer ships against. Do not pin either one to make a red build go away; find what changed, as #2072 did.

### Running against a local broker

Integration and sequential-integration tests need a broker. The CI setup script is the source of truth:

```bash
.ci/ubuntu/gha-setup.sh
```

It starts a `rabbitmq:management` container named `<prefix>-rabbitmq` (i.e. `rabbitmq-dotnet-client-rabbitmq`) publishing 5671 (TLS), 5672 (AMQP), and 15672 (management), mounting the TLS certs from `.ci/certs`. Once it is up:

```bash
dotnet test projects/Test/Integration/Integration.csproj -c Release \
  --filter "FullyQualifiedName~TestCreateConnectionAsync"
```
