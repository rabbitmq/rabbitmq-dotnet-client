// This source code is dual-licensed under the Apache License, version
// 2.0, and the Mozilla Public License, version 2.0.
//
// The APL v2.0:
//
//---------------------------------------------------------------------------
//   Copyright (c) 2007-2026 Broadcom. All Rights Reserved.
//
//   Licensed under the Apache License, Version 2.0 (the "License");
//   you may not use this file except in compliance with the License.
//   You may obtain a copy of the License at
//
//       https://www.apache.org/licenses/LICENSE-2.0
//
//   Unless required by applicable law or agreed to in writing, software
//   distributed under the License is distributed on an "AS IS" BASIS,
//   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//   See the License for the specific language governing permissions and
//   limitations under the License.
//---------------------------------------------------------------------------
//
// The MPL v2.0:
//
//---------------------------------------------------------------------------
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
//
//  Copyright (c) 2007-2026 Broadcom. All Rights Reserved.
//---------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class AutorecoveringConnection
    {
        // TODO: Use Lock once update to .NET 9+
        // https://learn.microsoft.com/en-us/dotnet/api/system.threading.lock?view=net-10.0
        private readonly object _recoverySync = new object();
        private Task? _recoveryTask;
        private bool _recoveryPendingRequest;
        private readonly CancellationTokenSource _recoveryCancellationTokenSource = new CancellationTokenSource();
        // Of the current recovery attempt, which recovers its entities one at a time.
        private int _skippedEntityCount;

        // While recovering the connection is not open, but the application can still close it.
        private void LogClosedByApplication()
        {
            if (IsOpen || Volatile.Read(ref _recoveryTask) is not null)
            {
                Connection.Log.ClosedByApplication(_config.Loggers);
            }
        }

        private Task HandleConnectionShutdownAsync(object? _, ShutdownEventArgs args)
        {
            if (ShouldTriggerConnectionRecovery(args))
            {
                // Safe to lock here: no await runs while the lock is held (this method is
                // not async), so Monitor is entered and released on the same thread. An
                // await inside a lock is a C# compile error precisely because it would
                // break that thread affinity.
                lock (_recoverySync)
                {
                    if (_disposed)
                    {
                        // Disposal has begun; _recoveryCancellationTokenSource may already be
                        // disposed, so do not start a new recovery task. This is best-effort
                        // (DisposeAsync does not take _recoverySync); RecoverConnectionAsync
                        // still tolerates a disposed source by capturing the token inside its
                        // try.
                        return Task.CompletedTask;
                    }

                    if (_recoveryTask == null)
                    {
                        // Run the recovery loop on the thread pool. Assigning the task
                        // returned by Task.Run (rather than invoking RecoverConnectionAsync
                        // directly) guarantees _recoveryTask is set before the loop's finally
                        // can run: a direct call executes inline while we hold _recoverySync,
                        // and if recovery completes synchronously the finally would clear
                        // _recoveryTask before this assignment resurrected a completed task
                        // into it, permanently wedging recovery. Task.Run also uses
                        // TaskScheduler.Default rather than the ambient TaskScheduler.Current
                        // that a bare Task.Start() would capture.
                        _recoveryTask = Task.Run(RecoverConnectionAsync);
                    }
                    else
                    {
                        // Notify current recovery task about new recovery request,
                        // as there is no other task to catch it.
                        _recoveryPendingRequest = true;
                    }
                }
            }
            else if (args.Initiator != ShutdownInitiator.Application)
            {
                Log.RecoveryNotStarted(_config.Loggers, args.ReplyCode, args.ReplyText);
            }

            return Task.CompletedTask;

            static bool ShouldTriggerConnectionRecovery(ShutdownEventArgs args)
            {
                if (args.Initiator == ShutdownInitiator.Peer)
                {
                    if (args.ReplyCode == Constants.AccessRefused)
                    {
                        return false;
                    }
                    else
                    {
                        return true;
                    }
                }

                if (args.Initiator == ShutdownInitiator.Library)
                {
                    /*
                     * https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/826
                     * Happens when an AppDomain is unloaded
                     */
                    if (args is { Exception: ThreadAbortException, ReplyCode: Constants.InternalError })
                    {
                        return false;
                    }
                    else
                    {
                        // happens when EOF is reached, e.g. due to RabbitMQ node
                        // connectivity loss or abrupt shutdown
                        return true;
                    }
                }

                return false;
            }
        }

        private async Task RecoverConnectionAsync()
        {
            bool retryRecovery = true;
            bool success = false;
            bool cancellationLogged = false;
            while (retryRecovery)
            {
                int attempt = 0;
                try
                {
                    // Capture the token inside the try. If _recoveryCancellationTokenSource
                    // was already disposed (a shutdown notification racing with DisposeAsync),
                    // reading Token throws ObjectDisposedException; catching it here logs it
                    // and lets the finally clear _recoveryTask, rather than faulting this task
                    // unobserved and leaving _recoveryTask non-null (which would permanently
                    // block further recovery).
                    CancellationToken token = _recoveryCancellationTokenSource.Token;

                    // Re-check if connection is not opened already, as we could execute it multiple times.
                    success = IsOpen;
                    while (false == success && false == token.IsCancellationRequested && false == _disposed)
                    {
                        await Task.Delay(_config.NetworkRecoveryInterval, token)
                            .ConfigureAwait(false);
                        success = await TryPerformAutomaticRecoveryAsync(++attempt, token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // expected when recovery cancellation token is set.
                }
                catch (Exception e)
                {
                    Log.RecoveryLoopFailed(_config.Loggers, e);
                }
                finally
                {
                    // Before _recoveryTask is cleared, so that a close still waits for the record.
                    if (false == success && false == cancellationLogged
                        && (_disposed || _recoveryCancellationTokenSource.IsCancellationRequested))
                    {
                        cancellationLogged = true;
                        Log.RecoveryCancelled(_config.Loggers);
                    }

                    // Safe to lock inside this async method: the lock body has no await
                    // (all awaits are in the try above), so Monitor is entered and released
                    // on the same thread.
                    lock (_recoverySync)
                    {
                        /*
                         * It is possible that the re-opened connection was again shut down while we executed recovery method above.
                         * In those cases the shutdown callback didn't enqueue a new recovery task, so recovery will not happen.
                         * There could be a delay between opening the connection and returning from the recovery method,
                         * so there is a race-condition that could lead to a permanently never recovered connection.
                         */
                        if (_recoveryPendingRequest)
                        {
                            _recoveryPendingRequest = false;
                            retryRecovery = true;
                        }
                        else
                        {
                            _recoveryTask = null;
                            retryRecovery = false;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Async cancels the main recovery loop and will block until the loop finishes, or the timeout
        /// expires, to prevent CloseAsync operations overlapping with recovery operations.
        /// </summary>
        private async ValueTask StopRecoveryLoopAsync(CancellationToken cancellationToken)
        {
            // We have to cancel the token regardless of whether there is a task,
            // as there could be a race condition that starts a new recovery task right after we checked.
            // It's safer to cancel it, so even if a new task is created - it will be a nop.
            _recoveryCancellationTokenSource.Cancel();

            // Read _recoveryTask under _recoverySync so we serialize with
            // HandleConnectionShutdownAsync: if it is concurrently starting a task, we wait
            // for it to publish _recoveryTask and then await that task. Any task started
            // strictly after this read sees the already-cancelled token and is a nop.
            //
            // Safe to lock inside this async method: the lock body only reads a field and
            // holds no await (the WaitAsync below runs after the lock is released), so
            // Monitor is entered and released on the same thread.
            Task? task;
            lock (_recoverySync)
            {
                task = _recoveryTask;
            }

            if (task != null)
            {
                using var timeoutTokenSource = new CancellationTokenSource(
                    InternalConstants.ClampToCancellationTokenSourceDelay(_config.RequestedConnectionTimeout));
                using var lts = CancellationTokenSource.CreateLinkedTokenSource(timeoutTokenSource.Token, cancellationToken);
                try
                {
                    await task.WaitAsync(lts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (timeoutTokenSource.Token.IsCancellationRequested)
                    {
                        Log.RecoveryStopTimedOut(_config.Loggers);
                    }
                    else if (cancellationToken.IsCancellationRequested)
                    {
                        // The caller's cancellationToken fired (possibly before this method was
                        // called), which aborted the WaitAsync above. We do NOT rethrow: a
                        // caller-cancelled close should complete quietly rather than surface an
                        // OperationCanceledException (this mirrors the abort path in
                        // Connection.CloseAsync). Note the recovery loop has been signaled to
                        // cancel via _recoveryCancellationTokenSource but is NOT awaited here, so
                        // it may still be unwinding when this returns; cancellation is cooperative.
                    }
                    else
                    {
                        throw;
                    }
                }
            }
        }

        /*
         * Reached only when no handler is configured for this entity type, or its condition rejects
         * this exception. A configured handler bypasses this classification entirely and the failure
         * is swallowed, so recovery can report success for an entity that was never recovered: issue
         * #1995, open. Applying this classification after the handler is not the fix - it was tried
         * and measured to be a regression, because consumers share one recovery channel and because
         * a handler has no way to say it handled the failure. See
         * docs/internal/topology-recovery-exception-handling.md.
         */
        private void HandleTopologyRecoveryException(TopologyRecoveryException e, string entityKind, string entityName,
            CancellationToken recoveryCancellationToken)
        {
            Log.TopologyRecoveryException(e);
            if (ShouldRetryRecoveryAfter(e.InnerException, recoveryCancellationToken))
            {
                if (recoveryCancellationToken.IsCancellationRequested)
                {
                    Log.TopologyRetryAbandoned(_config.Loggers, entityKind, entityName, e);
                }
                else
                {
                    Log.TopologyRecoveryFailed(_config.Loggers, entityKind, entityName, e);
                    e.IsReportedAsRetried = true;
                }
                throw e;
            }
            if (recoveryCancellationToken.IsCancellationRequested)
            {
                // Recovery was cancelled by close or dispose. Saying this is "not a known problem
                // with connectivity" would send an operator chasing a broker or topology fault
                // during an ordinary shutdown, once per entity still being recovered.
                Log.TopologyRecoveryAbandoned(_config.Loggers, entityKind, entityName, e);
                return;
            }

            _skippedEntityCount++;
            Log.TopologyEntitySkipped(_config.Loggers, entityKind, entityName, e.InnerException?.GetType().FullName, e);
        }

        /// <summary>
        /// Decides whether a failure to recover a single topology entity means the whole recovery
        /// attempt has to be abandoned and retried, rather than skipped over.
        /// </summary>
        /// <remarks>
        /// The distinction that matters is whether the broker may still act on the request after the
        /// client has given up on it. If it may, the client's view of the connection is no longer
        /// trustworthy and recovery must not be reported as successful.
        /// </remarks>
        internal static bool ShouldRetryRecoveryAfter(Exception? topologyRecoveryInnerException,
            CancellationToken recoveryCancellationToken)
        {
            switch (topologyRecoveryInnerException)
            {
                // Known connectivity problems. The connection is gone, so nothing was applied.
                case AlreadyClosedException:
                case OperationInterruptedException:
                case TimeoutException:
                    return true;

                /*
                 * A protocol operation that ran past ContinuationTimeout completes its continuation
                 * as cancelled (AsyncRpcContinuation.HandleContinuationTimeout), so by type alone it
                 * is indistinguishable from the caller cancelling recovery. Tell them apart with the
                 * recovery token: if recovery itself was not cancelled, the operation timed out.
                 *
                 * A timed-out operation must be retried, because its frame is already on the wire and
                 * the broker can still apply it after the client has stopped waiting. The case that
                 * brought this to light is basic.consume against a quorum queue that has lost quorum:
                 * the queue cannot answer until it elects a new leader, which can take longer than the
                 * 20s default. Skipping it leaves the broker with a registered, active consumer that
                 * the client never added to the channel's ConsumerDispatcher, so from then on every
                 * delivery for that consumer tag resolves to the FallbackConsumer and is discarded
                 * without being acked. With a non-zero prefetch the broker then waits forever for an
                 * acknowledgment that cannot come, and the queue stops being consumed for good -
                 * silently, on a connection and channel that both still report IsOpen.
                 *
                 * https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1993
                 */
                case OperationCanceledException:
                    return false == recoveryCancellationToken.IsCancellationRequested;

                default:
                    return false;
            }
        }

        private async ValueTask<bool> TryPerformAutomaticRecoveryAsync(int attempt, CancellationToken cancellationToken)
        {
            _skippedEntityCount = 0;
            Log.RecoveryStarted(_config.Loggers, attempt);

            try
            {
                ThrowIfDisposed();
                if (await TryRecoverConnectionDelegateAsync(attempt, cancellationToken).ConfigureAwait(false))
                {
                    IReadOnlyCollection<AutorecoveringChannel> recoveredChannels;
                    await _recordedEntitiesSemaphore.WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    try
                    {
                        ThrowIfDisposed();
                        if (_config.TopologyRecoveryEnabled)
                        {
                            // The recovery sequence is the following:
                            //
                            // 1. Recover exchanges
                            // 2. Recover queues
                            // 3. Recover bindings
                            // 4. Recover consumers
                            await RecoverExchangesAsync(_innerConnection, recordedEntitiesSemaphoreHeld: true, cancellationToken)
                                .ConfigureAwait(false);
                            await RecoverQueuesAsync(_innerConnection, recordedEntitiesSemaphoreHeld: true, cancellationToken)
                                .ConfigureAwait(false);
                            await RecoverBindingsAsync(_innerConnection, recordedEntitiesSemaphoreHeld: true, cancellationToken)
                                .ConfigureAwait(false);

                        }
                        recoveredChannels = await RecoverChannelsAndItsConsumersAsync(recordedEntitiesSemaphoreHeld: true, cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        _recordedEntitiesSemaphore.Release();
                    }

                    /*
                     * User code, so it runs only once _recordedEntitiesSemaphore is released:
                     * holding it across a handler deadlocked recovery permanently (issue #2038).
                     * See docs/internal/recovery-event-handler-invocation.md.
                     */
                    foreach (AutorecoveringChannel channel in recoveredChannels)
                    {
                        await channel.RunRecoveryEventHandlersAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    Log.RecoverySucceeded(_config.Loggers, attempt, _skippedEntityCount);
                    ThrowIfDisposed();
                    await _recoverySucceededAsyncWrapper.InvokeAsync(this, AsyncEventArgs.CreateOrDefault(cancellationToken))
                        .ConfigureAwait(false);

                    return true;
                }

                // A failed reconnect also returns false and has already logged its error. #2223.
                if (cancellationToken.IsCancellationRequested)
                {
                    Log.RecoveryAborted();
                }
            }
            catch (Exception e)
            {
                // A cancelled token means close or dispose stopped recovery: still abort what it
                // opened, since CloseAsync may not have waited, but as a normal close. #2037.
                bool closing = cancellationToken.IsCancellationRequested;
                if (closing)
                {
                    Log.RecoveryAttemptCancelled();
                }
                else
                {
                    // A retried topology entity already has event 209 with this exception.
                    LogLevel level = e is TopologyRecoveryException { IsReportedAsRetried: true }
                        ? LogLevel.Debug
                        : LogLevel.Warning;
                    Log.RecoveryAttemptFailed(_config.Loggers, level, attempt, _config.NetworkRecoveryInterval, e);
                }

                try
                {
                    /*
                     * To prevent connection leaks on the next recovery loop,
                     * we abort the delegated connection if it is still open.
                     * We do not want to block the abort forever (potentially deadlocking recovery),
                     * so we ask for the abort ceiling rather than the configured connection timeout.
                     * This used to pass RequestedConnectionTimeout, which since #1973 an abort caps
                     * at MaxConnectionAbortTimeout anyway - naming the ceiling makes the effective
                     * budget visible instead of leaving a value here that is silently reduced.
                     */
                    if (_innerConnection?.IsOpen == true)
                    {
                        // Not AbortAsync, which would log this as a close by the application.
                        var reason = new ShutdownEventArgs(ShutdownInitiator.Application,
                            (ushort)(closing ? Constants.ReplySuccess : Constants.InternalError),
                            closing ? "ClosedDuringRecovery" : "FailedAutoRecovery");
                        await _innerConnection.CloseAsync(reason, true, InternalConstants.MaxConnectionAbortTimeout)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception e2)
                {
                    Log.RecoveryCleanupFailed(_config.Loggers, e2);
                }

                // Reconnection failures raise this in TryRecoverConnectionDelegateAsync; topology and
                // channel failures land here. Re-read the token: the abort runs shutdown handlers. #2014.
                if (false == cancellationToken.IsCancellationRequested && false == _connectionRecoveryErrorAsyncWrapper.IsEmpty)
                {
                    await _connectionRecoveryErrorAsyncWrapper.InvokeAsync(this, new ConnectionRecoveryErrorEventArgs(e, cancellationToken))
                        .ConfigureAwait(false);
                }
            }

            return false;
        }

        private async ValueTask<bool> TryRecoverConnectionDelegateAsync(int attempt, CancellationToken cancellationToken)
        {
            Connection? maybeNewInnerConnection = null;
            using Activity? connectionActivity = RabbitMQActivitySource.OpenConnection(true, _config.Loggers.Tracing);
            try
            {
                Connection defunctConnection = _innerConnection;
                IFrameHandler fh = await _endpoints
                    .SelectOneAsync(_config.FrameHandlerFactoryAsync, _config.Loggers, cancellationToken)
                    .ConfigureAwait(false);
                connectionActivity?.SetNetworkTags(fh);
                maybeNewInnerConnection = new Connection(_config, fh, isReconnection: true);

                await maybeNewInnerConnection.OpenAsync(cancellationToken)
                    .ConfigureAwait(false);
                maybeNewInnerConnection.TakeOver(defunctConnection);

                /*
                 * Note: do this last in case something above throws an exception during re-connection
                 * We don't want to lose te old defunct connection in this case, since we have to take
                 * over its data / event handlers / etc when the re-connect eventually succeeds.
                 * https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1623 
                 */
                _innerConnection = maybeNewInnerConnection;
                return true;
            }
            catch (Exception e)
            {
                bool isClosing = cancellationToken.IsCancellationRequested;
                connectionActivity.SetActivityError(e,
                    isLogged: false == isClosing && _config.Loggers.Recovery.IsEnabled(LogLevel.Warning));
                Log.ConnectionRecoveryFailed(_config.Loggers, attempt, _config.NetworkRecoveryInterval, isClosing, e);
                // Trigger recovery error events
                if (!_connectionRecoveryErrorAsyncWrapper.IsEmpty)
                {
                    // Note: recordedEntities semaphore is _NOT_ held at this point
                    await _connectionRecoveryErrorAsyncWrapper.InvokeAsync(this, new ConnectionRecoveryErrorEventArgs(e, cancellationToken))
                        .ConfigureAwait(false);
                }

                maybeNewInnerConnection?.Dispose();
            }

            return false;
        }

        private async ValueTask RecoverExchangesAsync(IConnection connection,
            bool recordedEntitiesSemaphoreHeld, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return;
            }

            if (false == recordedEntitiesSemaphoreHeld)
            {
                throw new InvalidOperationException("recordedEntitiesSemaphore must be held");
            }

            // Names, not records: the exception handler runs with the semaphore released and can add,
            // delete or replace a record, so each is read as it stands when its turn comes. #2182.
            foreach (string exchangeName in _recordedExchanges.Keys.ToArray())
            {
                if (!_recordedExchanges.TryGetValue(exchangeName, out RecordedExchange recordedExchange)
                    || !(_config.TopologyRecoveryFilter?.ExchangeFilter(recordedExchange) ?? true))
                {
                    continue;
                }

                try
                {
                    IChannel channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    ((Channel)channel).IsRecoveringTopology = true;
                    await using (channel.ConfigureAwait(false))
                    {
                        await recordedExchange.RecoverAsync(channel, cancellationToken)
                            .ConfigureAwait(false);
                        await channel.CloseAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    if (_config.TopologyRecoveryExceptionHandler.ExchangeRecoveryExceptionHandlerAsync != null
                        && _config.TopologyRecoveryExceptionHandler.ExchangeRecoveryExceptionCondition(recordedExchange, ex))
                    {
                        // The handler runs and the exception is then swallowed: the retry
                        // classification below is deliberately NOT consulted here. That is
                        // issue #1995, still open. See
                        // docs/internal/topology-recovery-exception-handling.md before
                        // "fixing" it - the obvious fix was measured to be a regression.
                        try
                        {
                            _recordedEntitiesSemaphore.Release();
                            // FUTURE (?) cancellation token
                            await _config.TopologyRecoveryExceptionHandler.ExchangeRecoveryExceptionHandlerAsync(recordedExchange, ex, this)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // Not the recovery token: see issue #1997 in the design doc.
                            await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        HandleTopologyRecoveryException(new TopologyRecoveryException($"Caught an exception while recovering exchange '{recordedExchange}'", ex), "exchange", exchangeName, cancellationToken);
                    }
                }
            }
        }

        private async Task RecoverQueuesAsync(IConnection connection,
            bool recordedEntitiesSemaphoreHeld, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return;
            }

            if (false == recordedEntitiesSemaphoreHeld)
            {
                throw new InvalidOperationException("recordedEntitiesSemaphore must be held");
            }

            foreach (RecordedQueue recordedQueue in _recordedQueues.Values.Where(x => _config.TopologyRecoveryFilter?.QueueFilter(x) ?? true).ToArray())
            {
                try
                {
                    string newName = string.Empty;
                    IChannel channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    ((Channel)channel).IsRecoveringTopology = true;
                    await using (channel.ConfigureAwait(false))
                    {
                        newName = await recordedQueue.RecoverAsync(channel, cancellationToken)
                            .ConfigureAwait(false);
                        await channel.CloseAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                    string oldName = recordedQueue.Name;

                    if (oldName != newName)
                    {
                        // Make sure server-named queues are re-added with their new names.
                        // We only remove old name after we've updated the bindings and consumers,
                        // plus only for server-named queues, both to make sure we don't lose
                        // anything to recover. MK.
                        UpdateBindingsDestination(oldName, newName);
                        UpdateConsumerQueue(oldName, newName);

                        // see rabbitmq/rabbitmq-dotnet-client#43
                        if (recordedQueue.IsServerNamed)
                        {
                            await DeleteRecordedQueueAsync(oldName,
                                recordedEntitiesSemaphoreHeld: recordedEntitiesSemaphoreHeld, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        await RecordQueueAsync(new RecordedQueue(newName, recordedQueue),
                            recordedEntitiesSemaphoreHeld: recordedEntitiesSemaphoreHeld, cancellationToken)
                            .ConfigureAwait(false);

                        if (!_queueNameChangedAfterRecoveryAsyncWrapper.IsEmpty)
                        {
                            try
                            {
                                _recordedEntitiesSemaphore.Release();
                                await _queueNameChangedAfterRecoveryAsyncWrapper.InvokeAsync(this, new QueueNameChangedAfterRecoveryEventArgs(oldName, newName, cancellationToken))
                                    .ConfigureAwait(false);
                            }
                            finally
                            {
                                // Not the recovery token: see issue #1997 in the design doc.
                                await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (_config.TopologyRecoveryExceptionHandler.QueueRecoveryExceptionHandlerAsync != null
                        && _config.TopologyRecoveryExceptionHandler.QueueRecoveryExceptionCondition(recordedQueue, ex))
                    {
                        // The handler runs and the exception is then swallowed: the retry
                        // classification below is deliberately NOT consulted here. That is
                        // issue #1995, still open. See
                        // docs/internal/topology-recovery-exception-handling.md before
                        // "fixing" it - the obvious fix was measured to be a regression.
                        try
                        {
                            _recordedEntitiesSemaphore.Release();
                            // FUTURE (?) cancellation token
                            await _config.TopologyRecoveryExceptionHandler.QueueRecoveryExceptionHandlerAsync(recordedQueue, ex, this)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // Not the recovery token: see issue #1997 in the design doc.
                            await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        HandleTopologyRecoveryException(new TopologyRecoveryException($"Caught an exception while recovering queue '{recordedQueue}'", ex), "queue", recordedQueue.Name, cancellationToken);
                    }
                }

                void UpdateBindingsDestination(string oldName, string newName)
                {
                    foreach (RecordedBinding b in _recordedBindings.ToArray())
                    {
                        if (b.IsQueueBinding && b.Destination == oldName)
                        {
                            _recordedBindings.Remove(b);
                            _recordedBindings.Add(new RecordedBinding(newName, b));
                        }
                    }
                }

                void UpdateConsumerQueue(string oldName, string newName)
                {
                    foreach (RecordedConsumer consumer in _recordedConsumers.Values.ToArray())
                    {
                        if (consumer.Queue == oldName)
                        {
                            _recordedConsumers[consumer.ConsumerTag] = RecordedConsumer.WithNewQueueName(newName, consumer);
                        }
                    }
                }
            }
        }

        private async ValueTask RecoverBindingsAsync(IConnection connection,
            bool recordedEntitiesSemaphoreHeld, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return;
            }

            if (false == recordedEntitiesSemaphoreHeld)
            {
                throw new InvalidOperationException("recordedEntitiesSemaphore must be held");
            }

            // A snapshot: the exception handler runs with the semaphore released and can change the set. #2147.
            foreach (RecordedBinding binding in _recordedBindings.Where(x => _config.TopologyRecoveryFilter?.BindingFilter(x) ?? true).ToArray())
            {
                if (!_recordedBindings.Contains(binding))
                {
                    continue;
                }

                try
                {
                    IChannel channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    ((Channel)channel).IsRecoveringTopology = true;
                    await using (channel.ConfigureAwait(false))
                    {
                        await binding.RecoverAsync(channel, cancellationToken)
                            .ConfigureAwait(false);
                        await channel.CloseAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    if (_config.TopologyRecoveryExceptionHandler.BindingRecoveryExceptionHandlerAsync != null
                        && _config.TopologyRecoveryExceptionHandler.BindingRecoveryExceptionCondition(binding, ex))
                    {
                        // The handler runs and the exception is then swallowed: the retry
                        // classification below is deliberately NOT consulted here. That is
                        // issue #1995, still open. See
                        // docs/internal/topology-recovery-exception-handling.md before
                        // "fixing" it - the obvious fix was measured to be a regression.
                        try
                        {
                            _recordedEntitiesSemaphore.Release();
                            // FUTURE (?) cancellation token
                            await _config.TopologyRecoveryExceptionHandler.BindingRecoveryExceptionHandlerAsync(binding, ex, this)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // Not the recovery token: see issue #1997 in the design doc.
                            await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        HandleTopologyRecoveryException(new TopologyRecoveryException($"Caught an exception while recovering binding between {binding.Source} and {binding.Destination}", ex),
                            "binding", $"{binding.Source} -> {binding.Destination}", cancellationToken);
                    }
                }
            }
        }

        // Both parameters are deliberately non-optional: a defaulted token would silently
        // reintroduce #1997 at a future call site.
        internal async ValueTask RecoverConsumersAsync(AutorecoveringChannel channelToRecover, RecoveryAwareChannel channelToUse,
            bool recordedEntitiesSemaphoreHeld, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return;
            }

            if (false == recordedEntitiesSemaphoreHeld)
            {
                throw new InvalidOperationException("recordedEntitiesSemaphore must be held");
            }

            foreach (RecordedConsumer consumer in _recordedConsumers.Values.Where(x => _config.TopologyRecoveryFilter?.ConsumerFilter(x) ?? true).ToArray())
            {
                if (consumer.Channel != channelToRecover)
                {
                    continue;
                }

                // Skip a tag the application already has live on the new channel. Checked before RecoveringConsumerAsync,
                // whose handlers edit arguments that only a recovered consumer sends. #2080, docs/internal/channel-state-across-recovery.md.
                if (channelToUse.ConsumerDispatcher.IsRegisteredConsumer(consumer.ConsumerTag))
                {
                    continue;
                }

                // Only release when there is a handler to invoke, as the sibling loops do:
                // releasing unconditionally made the cancelled re-acquire below reachable from any
                // two recorded consumers. See issue #1997 in the design doc.
                if (false == _recoveringConsumerAsyncWrapper.IsEmpty)
                {
                    try
                    {
                        _recordedEntitiesSemaphore.Release();
                        await _recoveringConsumerAsyncWrapper.InvokeAsync(this, new RecoveringConsumerEventArgs(consumer.ConsumerTag, consumer.Arguments, cancellationToken))
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        /*
                         * Deliberately not the recovery token. A cancelled re-acquire escapes
                         * without the semaphore, and the outer finally then releases one it does not
                         * hold, raising SemaphoreFullException and replacing the real cancellation
                         * with a 541. Waiting untokenized is bounded here, and issue #2038 is a
                         * pre-existing deadlock that does not reach it. Both arguments are in
                         * docs/internal/connection-shutdown-and-cancellation.md, issue #1997.
                         */
                        await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }

                // Again: the handler ran with the semaphore released and may have subscribed with this tag.
                if (channelToUse.ConsumerDispatcher.IsRegisteredConsumer(consumer.ConsumerTag))
                {
                    continue;
                }

                string oldTag = consumer.ConsumerTag;
                string? newTag = null;
                try
                {
                    channelToUse.IsRecoveringTopology = true;
                    try
                    {
                        newTag = await consumer.RecoverAsync(channelToUse, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        channelToUse.IsRecoveringTopology = false;
                    }
                    RecordedConsumer consumerWithNewConsumerTag = RecordedConsumer.WithNewConsumerTag(newTag, consumer);
                    UpdateConsumer(oldTag, newTag, consumerWithNewConsumerTag);

                    if (!_consumerTagChangeAfterRecoveryAsyncWrapper.IsEmpty)
                    {
                        try
                        {
                            _recordedEntitiesSemaphore.Release();
                            await _consumerTagChangeAfterRecoveryAsyncWrapper.InvokeAsync(this, new ConsumerTagChangedAfterRecoveryEventArgs(oldTag, newTag, cancellationToken))
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // Not the recovery token: see issue #1997 in the design doc.
                            await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                }
                catch (InvalidOperationException) when (newTag is null && channelToUse.ConsumerDispatcher.IsRegisteredConsumer(oldTag))
                {
                    // An application consume of this tag got consume-ok while ours waited on _rpcSemaphore.
                    // #2080, docs/internal/channel-state-across-recovery.md.
                }
                catch (Exception ex)
                {
                    if (_config.TopologyRecoveryExceptionHandler.ConsumerRecoveryExceptionHandlerAsync != null
                        && _config.TopologyRecoveryExceptionHandler.ConsumerRecoveryExceptionCondition(consumer, ex))
                    {
                        // The handler runs and the exception is then swallowed: the retry
                        // classification below is deliberately NOT consulted here. That is
                        // issue #1995, still open. See
                        // docs/internal/topology-recovery-exception-handling.md before
                        // "fixing" it - the obvious fix was measured to be a regression.
                        try
                        {
                            _recordedEntitiesSemaphore.Release();
                            await _config.TopologyRecoveryExceptionHandler.ConsumerRecoveryExceptionHandlerAsync(consumer, ex, this)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // Not the recovery token: see issue #1997 in the design doc.
                            await _recordedEntitiesSemaphore.WaitAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        HandleTopologyRecoveryException(new TopologyRecoveryException($"Caught an exception while recovering consumer {oldTag} on queue {consumer.Queue}", ex), "consumer", oldTag, cancellationToken);
                    }
                }
            }

            void UpdateConsumer(string oldTag, string newTag, in RecordedConsumer consumer)
            {
                // make sure server-generated tags are re-added
                _recordedConsumers.Remove(oldTag);
                _recordedConsumers.Add(newTag, consumer);
            }
        }

        private async ValueTask<IReadOnlyCollection<AutorecoveringChannel>> RecoverChannelsAndItsConsumersAsync(bool recordedEntitiesSemaphoreHeld, CancellationToken cancellationToken)
        {
            if (false == recordedEntitiesSemaphoreHeld)
            {
                throw new InvalidOperationException("recordedEntitiesSemaphore must be held");
            }

            var channelsToRecover = new List<AutorecoveringChannel>();
            await _channelsSemaphore.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                channelsToRecover.AddRange(_channels);
            }
            finally
            {
                _channelsSemaphore.Release();
            }

            var recoveredChannels = new List<AutorecoveringChannel>();
            var notRecoveredChannels = new List<AutorecoveringChannel>();
            foreach (AutorecoveringChannel channel in channelsToRecover)
            {
                bool recovered = await channel.AutomaticallyRecoverAsync(this, _config.TopologyRecoveryEnabled,
                    recordedEntitiesSemaphoreHeld: recordedEntitiesSemaphoreHeld,
                    cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (recovered)
                {
                    recoveredChannels.Add(channel);
                }
                else
                {
                    notRecoveredChannels.Add(channel);
                }
            }

            await _channelsSemaphore.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                foreach (AutorecoveringChannel channel in notRecoveredChannels)
                {
                    _channels.Remove(channel);
                }
            }
            finally
            {
                _channelsSemaphore.Release();
            }

            return recoveredChannels;
        }
    }
}
