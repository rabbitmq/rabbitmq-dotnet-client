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
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.ConsumerDispatching;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class AutorecoveringChannel : IChannel, IRecoverable
    {
        private readonly CreateChannelOptions _createChannelOptions;

        private AutorecoveringConnection _connection;
        private RecoveryAwareChannel _innerChannel;
        private bool _disposed;
        private int _isDisposing;

        private ushort _prefetchCountConsumer;
        private ushort _prefetchCountGlobal;

        private bool _usesTransactions;

        // Replayed onto the new inner channel on recovery, which would otherwise lose both.
        // Ticks behind Volatile because the setter and recovery race with no common lock, and a
        // Nullable<TimeSpan> reads as two loads. docs/internal/channel-state-across-recovery.md.
        private long _continuationTimeoutTicks;
        private IAsyncBasicConsumer? _defaultConsumer;

        internal IConsumerDispatcher ConsumerDispatcher => InnerChannel.ConsumerDispatcher;

        internal RecoveryAwareChannel InnerChannel
        {
            get
            {
                ThrowIfDisposed();
                return _innerChannel;
            }
        }

        // A disposed wrapper throws before the inner channel can take bodyOwner, which the caller has
        // handed over: dispose it, as the inner channel does when publication fails. #2099.
        private RecoveryAwareChannel InnerChannelTakingOwnership(IDisposable? bodyOwner)
        {
            try
            {
                return InnerChannel;
            }
            catch (ObjectDisposedException)
            {
                BodyOwner.Dispose(bodyOwner, _innerChannel.Loggers.Connection);
                throw;
            }
        }

        public TimeSpan ContinuationTimeout
        {
            get => InnerChannel.ContinuationTimeout;
            set
            {
                Volatile.Write(ref _continuationTimeoutTicks, value.Ticks);
                InnerChannel.ContinuationTimeout = value;
            }
        }

        public AutorecoveringChannel(AutorecoveringConnection conn,
            RecoveryAwareChannel innerChannel,
            CreateChannelOptions createChannelOptions)
        {
            _connection = conn;
            _innerChannel = innerChannel;
            _createChannelOptions = createChannelOptions;
            Volatile.Write(ref _continuationTimeoutTicks, innerChannel.ContinuationTimeout.Ticks);
        }

        public event AsyncEventHandler<BasicAckEventArgs> BasicAcksAsync
        {
            add => InnerChannel.BasicAcksAsync += value;
            remove => InnerChannel.BasicAcksAsync -= value;
        }

        public event AsyncEventHandler<BasicNackEventArgs> BasicNacksAsync
        {
            add => InnerChannel.BasicNacksAsync += value;
            remove => InnerChannel.BasicNacksAsync -= value;
        }

        public event AsyncEventHandler<BasicReturnEventArgs> BasicReturnAsync
        {
            add => InnerChannel.BasicReturnAsync += value;
            remove => InnerChannel.BasicReturnAsync -= value;
        }

        public event AsyncEventHandler<CallbackExceptionEventArgs> CallbackExceptionAsync
        {
            add => InnerChannel.CallbackExceptionAsync += value;
            remove => InnerChannel.CallbackExceptionAsync -= value;
        }

        public event AsyncEventHandler<FlowControlEventArgs> FlowControlAsync
        {
            add { InnerChannel.FlowControlAsync += value; }
            remove { InnerChannel.FlowControlAsync -= value; }
        }

        public event AsyncEventHandler<ShutdownEventArgs> ChannelShutdownAsync
        {
            add => InnerChannel.ChannelShutdownAsync += value;
            remove => InnerChannel.ChannelShutdownAsync -= value;
        }

        public event AsyncEventHandler<AsyncEventArgs> RecoveryAsync
        {
            add { InnerChannel.RecoveryAsync += value; }
            remove { InnerChannel.RecoveryAsync -= value; }
        }

        public int ChannelNumber => InnerChannel.ChannelNumber;

        public ShutdownEventArgs? CloseReason => InnerChannel.CloseReason;

        public IAsyncBasicConsumer? DefaultConsumer
        {
            get => InnerChannel.DefaultConsumer;
            set
            {
                // Kept here rather than in Channel.TakeOver, which would lose an assignment
                // made while a recovery is already in flight. #2031.
                _defaultConsumer = value;
                InnerChannel.DefaultConsumer = value;
            }
        }

        public bool IsClosed => !IsOpen;

        public bool IsOpen => !_disposed && _innerChannel.IsOpen;

        public string? CurrentQueue => InnerChannel.CurrentQueue;

        internal async Task<bool> AutomaticallyRecoverAsync(AutorecoveringConnection conn, bool recoverConsumers,
            bool recordedEntitiesSemaphoreHeld, CancellationToken cancellationToken)
        {
            if (false == recordedEntitiesSemaphoreHeld)
            {
                throw new InvalidOperationException("recordedEntitiesSemaphore must be held");
            }

            if (_disposed)
            {
                return false;
            }

            _connection = conn;

            /*
             * Until it is installed as _innerChannel, this channel belongs to this method: every path
             * that leaves before installing it must release it, or a flaky recovery abandons one
             * dispatcher per cycle. A failure inside CreateNonRecoveringChannelAsync itself is not
             * covered and still abandons one. Issue #1988 and
             * docs/internal/connection-shutdown-and-cancellation.md have the reasoning.
             */
            RecoveryAwareChannel? newChannel = null;
            bool newChannelInstalled = false;
            try
            {
                newChannel = await conn.CreateNonRecoveringChannelAsync(_createChannelOptions, cancellationToken)
                    .ConfigureAwait(false);

                newChannel.TakeOver(_innerChannel);

                if (_prefetchCountConsumer != 0)
                {
                    await newChannel.BasicQosAsync(0, _prefetchCountConsumer, false, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (_prefetchCountGlobal != 0)
                {
                    await newChannel.BasicQosAsync(0, _prefetchCountGlobal, true, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (_usesTransactions)
                {
                    await newChannel.TxSelectAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                // Must stay below the replays above: an application timeout short enough to
                // break recovery would break those too. #2031.
                newChannel.ContinuationTimeout = TimeSpan.FromTicks(Volatile.Read(ref _continuationTimeoutTicks));
                newChannel.DefaultConsumer = _defaultConsumer;

                /*
                 * https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1140
                 * If this assignment is not done before recovering consumers, there is a good
                 * chance that an invalid Channel will be used to handle a basic.deliver frame,
                 * with the resulting basic.ack never getting sent out.
                 */

                if (_disposed)
                {
                    // The wrapper was disposed while this recovery was in flight, so the new
                    // channel will never be used. The finally aborts and releases it.
                    return false;
                }

                RecoveryAwareChannel replacedChannel = _innerChannel;
                _innerChannel = newChannel;
                newChannelInstalled = true;

                try
                {
                    if (recoverConsumers)
                    {
                        await _connection.RecoverConsumersAsync(this, newChannel, recordedEntitiesSemaphoreHeld, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    /*
                     * Release the replaced channel now it is swapped out, or every recovery cycle
                     * abandons one. In a finally so a throwing recovery step still releases it.
                     * Independent of the new channel's recovery. Drop its handlers: TakeOver has
                     * already given them to the survivor, and a replaced channel that still held
                     * them could invoke application code while the recorded-entity semaphore is
                     * held, which is the #2038 deadlock. Issue #1988.
                     */
                    await SafeDisposeAsync(replacedChannel, "replaced", dropHandlers: true)
                        .ConfigureAwait(false);
                }
                return true;
            }
            finally
            {
                if (newChannel is not null && false == newChannelInstalled)
                {
                    await SafeDisposeAsync(newChannel, "unused recovered", dropHandlers: true)
                        .ConfigureAwait(false);
                }
            }
        }

        /*
         * Callers dispose from a finally, so a failure is logged rather than thrown: it would mask an
         * unwinding exception or fail an otherwise-successful recovery. It is also time-bounded,
         * because this runs while the connection's recorded-entity semaphore is held and an open
         * channel's close waits on ContinuationTimeout; the dispose continues in the background.
         * dropHandlers is for a channel that was never installed. Issue #1988 and
         * docs/internal/connection-shutdown-and-cancellation.md.
         */
        private static async Task SafeDisposeAsync(RecoveryAwareChannel channel, string which,
            bool dropHandlers = false)
        {
            try
            {
                if (dropHandlers)
                {
                    channel.DropTakenOverHandlers();
                }

                Task disposeTask = channel.DisposeAsync().AsTask();

                // Never leave a faulted background dispose unobserved if the wait below gives up.
                _ = disposeTask.ContinueWith(static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                await disposeTask.WaitAsync(InternalConstants.DefaultChannelDisposeTimeout)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.ChannelDisposeFailed(channel.Loggers, channel.Session.ChannelNumber, which, e);
            }
        }

        internal Task RunRecoveryEventHandlersAsync(CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            return _innerChannel.RunRecoveryEventHandlers(this, cancellationToken);
        }

        public async Task CloseAsync(ushort replyCode, string replyText, bool abort,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            try
            {
                await _innerChannel.CloseAsync(replyCode, replyText, abort, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                await _connection.DeleteRecordedChannelAsync(this,
                    channelsSemaphoreHeld: false, recordedEntitiesSemaphoreHeld: false)
                        .ConfigureAwait(false);
            }
        }

        public Task CloseAsync(ShutdownEventArgs args, bool abort,
            CancellationToken cancellationToken)
        {
            return CloseAsync(args, abort);
        }

        public async Task CloseAsync(ShutdownEventArgs args, bool abort)
        {
            ThrowIfDisposed();
            try
            {
                await _innerChannel.CloseAsync(args, abort)
                    .ConfigureAwait(false);
            }
            finally
            {
                await _connection.DeleteRecordedChannelAsync(this,
                    channelsSemaphoreHeld: false, recordedEntitiesSemaphoreHeld: false)
                        .ConfigureAwait(false);
            }
        }

        public override string ToString()
            => InnerChannel.ToString();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (IsDisposing)
            {
                return;
            }

            /*
             * Snapshot the inner channel once. AbortAsync can park for a
             * long time, and a recovery completing in that window installs a different channel, so
             * re-reading the field afterwards would dispose the one the application is now using.
             * This narrows the race rather than closing it; the rest is #2020.
             */
            RecoveryAwareChannel channelToDispose = _innerChannel;

            try
            {
                if (IsOpen)
                {
                    await this.AbortAsync()
                        .ConfigureAwait(false);
                }
                else if (_connection.IsOpen)
                {
                    // Deregisters a broker-closed channel (#2024). Awaited only if it completes at once: a
                    // wait for recovery's semaphore stalls a handler's receive loop, and recovery skips the
                    // channel because the finally sets _disposed without yielding (#2149).
                    Task deregistration = DeregisterAsync();
                    if (deregistration.IsCompleted)
                    {
                        await deregistration.ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _disposed = true;

                /*
                 * Nothing else reaches the inner channel when automatic recovery is enabled, so
                 * without this its consumer dispatcher was abandoned. Safe now that a channel no
                 * longer disposes the shared publisher-confirmation rate limiter. Issue #1988.
                 */
                // Not awaited while the inner channel still runs a broker close's shutdown handlers, which
                // its dispose waits for: from one of those handlers that is a wait on itself. #2149.
                Task innerDisposal = SafeDisposeAsync(channelToDispose, "inner");
                if (false == channelToDispose.IsNotifyingServerClose || innerDisposal.IsCompleted)
                {
                    await innerDisposal.ConfigureAwait(false);
                }
            }
        }

        public ValueTask<ulong> GetNextPublishSequenceNumberAsync(CancellationToken cancellationToken = default) => InnerChannel.GetNextPublishSequenceNumberAsync(cancellationToken);

        public ValueTask BasicAckAsync(ulong deliveryTag, bool multiple, CancellationToken cancellationToken)
            => InnerChannel.BasicAckAsync(deliveryTag, multiple, cancellationToken);

        public ValueTask BasicNackAsync(ulong deliveryTag, bool multiple, bool requeue, CancellationToken cancellationToken)
            => InnerChannel.BasicNackAsync(deliveryTag, multiple, requeue, cancellationToken);

        public ValueTask BasicRejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken)
            => InnerChannel.BasicRejectAsync(deliveryTag, requeue, cancellationToken);

        public async Task BasicCancelAsync(string consumerTag, bool noWait, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            await _connection.DeleteRecordedConsumerAsync(consumerTag, recordedEntitiesSemaphoreHeld: false)
                .ConfigureAwait(false);
            await _innerChannel.BasicCancelAsync(consumerTag, noWait, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<string> BasicConsumeAsync(string queue, bool autoAck, string consumerTag, bool noLocal, bool exclusive,
            IDictionary<string, object?>? arguments, IAsyncBasicConsumer consumer,
            CancellationToken cancellationToken)
        {
            string resultConsumerTag = await InnerChannel.BasicConsumeAsync(queue, autoAck, consumerTag, noLocal,
                exclusive, arguments, consumer, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidOperationException("basic.consume returned null consumer tag");
            var rc = new RecordedConsumer(channel: this, consumer: consumer, consumerTag: resultConsumerTag,
                queue: queue, autoAck: autoAck, exclusive: exclusive, arguments: arguments);
            await _connection.RecordConsumerAsync(rc, recordedEntitiesSemaphoreHeld: false)
                .ConfigureAwait(false);
            return resultConsumerTag;
        }

        public Task<BasicGetResult?> BasicGetAsync(string queue, bool autoAck, CancellationToken cancellationToken)
            => InnerChannel.BasicGetAsync(queue, autoAck, cancellationToken);

        public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey,
            bool mandatory,
            TProperties basicProperties,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
            where TProperties : IReadOnlyBasicProperties, IAmqpHeader
            => InnerChannel.BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, cancellationToken);

        public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey,
            bool mandatory,
            TProperties basicProperties,
            ReadOnlyMemory<byte> body,
            IDisposable? bodyOwner,
            CancellationToken cancellationToken = default)
            where TProperties : IReadOnlyBasicProperties, IAmqpHeader
            => InnerChannelTakingOwnership(bodyOwner).BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, bodyOwner, cancellationToken);

        public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey,
            bool mandatory,
            TProperties basicProperties,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
            where TProperties : IReadOnlyBasicProperties, IAmqpHeader
            => InnerChannel.BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, cancellationToken);

        public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey,
            bool mandatory,
            TProperties basicProperties,
            ReadOnlyMemory<byte> body,
            IDisposable? bodyOwner,
            CancellationToken cancellationToken = default)
            where TProperties : IReadOnlyBasicProperties, IAmqpHeader
            => InnerChannelTakingOwnership(bodyOwner).BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, bodyOwner, cancellationToken);

        public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey,
            bool mandatory,
            TProperties basicProperties,
            ReadOnlySequence<byte> body,
            IDisposable? bodyOwner,
            CancellationToken cancellationToken = default)
            where TProperties : IReadOnlyBasicProperties, IAmqpHeader
            => InnerChannelTakingOwnership(bodyOwner).BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, bodyOwner, cancellationToken);

        public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey,
            bool mandatory,
            TProperties basicProperties,
            ReadOnlySequence<byte> body,
            IDisposable? bodyOwner,
            CancellationToken cancellationToken = default)
            where TProperties : IReadOnlyBasicProperties, IAmqpHeader
            => InnerChannelTakingOwnership(bodyOwner).BasicPublishAsync(exchange, routingKey, mandatory, basicProperties, body, bodyOwner, cancellationToken);

        public Task BasicQosAsync(uint prefetchSize, ushort prefetchCount, bool global,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();

            if (global)
            {
                _prefetchCountGlobal = prefetchCount;
            }
            else
            {
                _prefetchCountConsumer = prefetchCount;
            }

            return _innerChannel.BasicQosAsync(prefetchSize, prefetchCount, global, cancellationToken);
        }

        public async Task ExchangeBindAsync(string destination, string source, string routingKey,
            IDictionary<string, object?>? arguments, bool noWait,
            CancellationToken cancellationToken)
        {
            await InnerChannel.ExchangeBindAsync(destination, source, routingKey, arguments, noWait, cancellationToken)
                .ConfigureAwait(false);
            var recordedBinding = new RecordedBinding(false, destination, source, routingKey, arguments);
            await _connection.RecordBindingAsync(recordedBinding, recordedEntitiesSemaphoreHeld: false)
                .ConfigureAwait(false);
        }

        public Task ExchangeDeclarePassiveAsync(string exchange, CancellationToken cancellationToken)
            => InnerChannel.ExchangeDeclarePassiveAsync(exchange, cancellationToken);

        public async Task ExchangeDeclareAsync(string exchange, string type, bool durable, bool autoDelete,
            IDictionary<string, object?>? arguments, bool passive, bool noWait,
            CancellationToken cancellationToken)
        {
            await InnerChannel.ExchangeDeclareAsync(exchange, type, durable, autoDelete, arguments, passive, noWait, cancellationToken)
                .ConfigureAwait(false);
            if (false == passive)
            {
                var recordedExchange = new RecordedExchange(exchange, type, durable, autoDelete, arguments);
                await _connection.RecordExchangeAsync(recordedExchange, recordedEntitiesSemaphoreHeld: false)
                    .ConfigureAwait(false);
            }
        }

        public async Task ExchangeDeleteAsync(string exchange, bool ifUnused, bool noWait,
            CancellationToken cancellationToken)
        {
            await InnerChannel.ExchangeDeleteAsync(exchange, ifUnused, noWait, cancellationToken)
                .ConfigureAwait(false);
            await _connection.DeleteRecordedExchangeAsync(exchange, ifUnused, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task ExchangeUnbindAsync(string destination, string source, string routingKey,
            IDictionary<string, object?>? arguments, bool noWait,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            var recordedBinding = new RecordedBinding(false, destination, source, routingKey, arguments);
            await _connection.DeleteRecordedBindingAsync(recordedBinding, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                .ConfigureAwait(false);
            await InnerChannel.ExchangeUnbindAsync(destination, source, routingKey, arguments, noWait, cancellationToken)
                .ConfigureAwait(false);
            await _connection.DeleteAutoDeleteExchangeAsync(source, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task QueueBindAsync(string queue, string exchange, string routingKey,
            IDictionary<string, object?>? arguments, bool noWait,
            CancellationToken cancellationToken)
        {
            await InnerChannel.QueueBindAsync(queue, exchange, routingKey, arguments, noWait, cancellationToken)
                .ConfigureAwait(false);
            var recordedBinding = new RecordedBinding(true, queue, exchange, routingKey, arguments);
            await _connection.RecordBindingAsync(recordedBinding, recordedEntitiesSemaphoreHeld: false)
                .ConfigureAwait(false);
        }

        public Task<QueueDeclareOk> QueueDeclarePassiveAsync(string queue, CancellationToken cancellationToken)
        {
            return QueueDeclareAsync(queue: queue, passive: true,
                durable: false, exclusive: false, autoDelete: false,
                arguments: null, noWait: false, cancellationToken: cancellationToken);
        }

        public async Task<QueueDeclareOk> QueueDeclareAsync(string queue, bool durable, bool exclusive, bool autoDelete,
            IDictionary<string, object?>? arguments, bool passive, bool noWait,
            CancellationToken cancellationToken)
        {
            QueueDeclareOk result = await InnerChannel.QueueDeclareAsync(queue, durable, exclusive, autoDelete, arguments, passive, noWait, cancellationToken)
                .ConfigureAwait(false);
            if (false == passive)
            {
                var recordedQueue = new RecordedQueue(result.QueueName, queue.Length == 0, durable, exclusive, autoDelete, arguments);
                await _connection.RecordQueueAsync(recordedQueue, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            return result;
        }

        public Task<uint> MessageCountAsync(string queue,
            CancellationToken cancellationToken)
            => InnerChannel.MessageCountAsync(queue, cancellationToken);

        public Task<uint> ConsumerCountAsync(string queue,
            CancellationToken cancellationToken)
            => InnerChannel.ConsumerCountAsync(queue, cancellationToken);

        public async Task<uint> QueueDeleteAsync(string queue, bool ifUnused, bool ifEmpty, bool noWait,
            CancellationToken cancellationToken)
        {
            uint result = await InnerChannel.QueueDeleteAsync(queue, ifUnused, ifEmpty, noWait, cancellationToken)
                .ConfigureAwait(false);
            await _connection.DeleteRecordedQueueAsync(queue, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                .ConfigureAwait(false);
            return result;
        }

        public Task<uint> QueuePurgeAsync(string queue, CancellationToken cancellationToken)
            => InnerChannel.QueuePurgeAsync(queue, cancellationToken);

        public async Task QueueUnbindAsync(string queue, string exchange, string routingKey,
            IDictionary<string, object?>? arguments,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            var recordedBinding = new RecordedBinding(true, queue, exchange, routingKey, arguments);
            await _connection.DeleteRecordedBindingAsync(recordedBinding, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                .ConfigureAwait(false);
            await _innerChannel.QueueUnbindAsync(queue, exchange, routingKey, arguments, cancellationToken)
                .ConfigureAwait(false);
            await _connection.DeleteAutoDeleteExchangeAsync(exchange, recordedEntitiesSemaphoreHeld: false, cancellationToken)
                .ConfigureAwait(false);
        }

        public Task TxCommitAsync(CancellationToken cancellationToken)
            => InnerChannel.TxCommitAsync(cancellationToken);


        public Task TxRollbackAsync(CancellationToken cancellationToken)
            => InnerChannel.TxRollbackAsync(cancellationToken);

        public Task TxSelectAsync(CancellationToken cancellationToken)
        {
            _usesTransactions = true;
            return InnerChannel.TxSelectAsync(cancellationToken);
        }

        private async Task DeregisterAsync()
        {
            try
            {
                await _connection.DeleteRecordedChannelAsync(this,
                    channelsSemaphoreHeld: false, recordedEntitiesSemaphoreHeld: false)
                        .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.ChannelDeregistrationFailed(_innerChannel.Loggers, _innerChannel.Session.ChannelNumber, e);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                ThrowDisposed();
            }

            return;

            [DoesNotReturn]
            static void ThrowDisposed() => throw new ObjectDisposedException(typeof(AutorecoveringChannel).FullName);
        }

        private bool IsDisposing
        {
            get
            {
                if (Interlocked.Exchange(ref _isDisposing, 1) != 0)
                {
                    return true;
                }

                return false;
            }
        }

        private static partial class Log
        {
            public static void ChannelDisposeFailed(RabbitMqLoggers loggers, int channelNumber, string channelKind,
                Exception exception)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Warn($"Caught an exception while disposing the {channelKind} channel: {exception}");
                }
                WriteChannelDisposeFailed(loggers.Channel, channelNumber, loggers.ConnectionNumber,
                    loggers.ClientProvidedName, exception);
            }

            [LoggerMessage(EventId = 300, EventName = "ChannelDisposeFailed", Level = LogLevel.Warning,
                Message = "Could not close channel #{ChannelNumber} of connection #{ConnectionNumber} ({ClientProvidedName}) cleanly")]
            private static partial void WriteChannelDisposeFailed(ILogger logger, int channelNumber,
            int connectionNumber, string clientProvidedName,
                Exception exception);

            public static void ChannelDeregistrationFailed(RabbitMqLoggers loggers, int channelNumber, Exception exception)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Warn($"Caught an exception while deregistering a disposed channel: {exception}");
                }
                WriteChannelDeregistrationFailed(loggers.Channel, channelNumber, loggers.ConnectionNumber,
                    loggers.ClientProvidedName, exception);
            }

            [LoggerMessage(EventId = 301, EventName = "ChannelDeregistrationFailed", Level = LogLevel.Warning,
                Message = "Could not remove disposed channel #{ChannelNumber} of connection #{ConnectionNumber} ({ClientProvidedName}) from automatic recovery")]
            private static partial void WriteChannelDeregistrationFailed(ILogger logger, int channelNumber,
                int connectionNumber, string clientProvidedName, Exception exception);
        }
    }
}
