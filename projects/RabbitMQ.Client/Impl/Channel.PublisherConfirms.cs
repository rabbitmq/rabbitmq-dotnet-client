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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;

namespace RabbitMQ.Client.Impl
{
    internal partial class Channel : IChannel, IRecoverable
    {
        private bool _publisherConfirmationsEnabled = false;
        private bool _publisherConfirmationTrackingEnabled = false;
        private ulong _nextPublishSeqNo = 0;
        private readonly SemaphoreSlim _confirmSemaphore = new(1, 1);
        private readonly ConcurrentDictionary<ulong, TaskCompletionSource<bool>> _confirmsTaskCompletionSources = new();
        private RateLimiter? _outstandingPublisherConfirmationsRateLimiter;

        private sealed class PublisherConfirmationInfo
        {
            private TaskCompletionSource<bool>? _publisherConfirmationTcs;

            internal PublisherConfirmationInfo(ulong publishSequenceNumber,
                TaskCompletionSource<bool>? publisherConfirmationTcs)
            {
                PublishSequenceNumber = publishSequenceNumber;
                _publisherConfirmationTcs = publisherConfirmationTcs;
            }

            internal ulong PublishSequenceNumber { get; }

            internal async Task MaybeWaitForConfirmationAsync(CancellationToken cancellationToken)
            {
                if (_publisherConfirmationTcs is not null)
                {
                    await _publisherConfirmationTcs.Task.WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            internal bool MaybeHandleException(Exception ex)
            {
                bool exceptionWasHandled = false;

                if (_publisherConfirmationTcs is not null)
                {
                    _publisherConfirmationTcs.SetException(ex);
                    exceptionWasHandled = true;
                }

                return exceptionWasHandled;
            }
        }

        public async ValueTask<ulong> GetNextPublishSequenceNumberAsync(CancellationToken cancellationToken = default)
        {
            if (_publisherConfirmationsEnabled)
            {
                await _confirmSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return _nextPublishSeqNo;
                }
                finally
                {
                    _confirmSemaphore.Release();
                }
            }
            else
            {
                return _nextPublishSeqNo;
            }
        }

        private void ConfigurePublisherConfirmations(bool publisherConfirmationsEnabled,
            bool publisherConfirmationTrackingEnabled,
            RateLimiter? outstandingPublisherConfirmationsRateLimiter)
        {
            _publisherConfirmationsEnabled = publisherConfirmationsEnabled;
            _publisherConfirmationTrackingEnabled = publisherConfirmationTrackingEnabled;
            _outstandingPublisherConfirmationsRateLimiter = outstandingPublisherConfirmationsRateLimiter;
        }

        private async Task MaybeConfirmSelectAsync(CancellationToken cancellationToken)
        {
            if (_publisherConfirmationsEnabled)
            {
                // NOTE: _rpcSemaphore is held
                bool enqueued = false;
                var k = new ConfirmSelectAsyncRpcContinuation(ContinuationTimeout, cancellationToken);

                try
                {
                    // There is no semaphore wait to exclude here, since the caller already
                    // holds it, so the timeout starts right away. It must still be started
                    // explicitly: continuations are constructed unarmed. See #1964.
                    k.StartTimeout();

                    if (_nextPublishSeqNo == 0UL)
                    {
                        if (_publisherConfirmationTrackingEnabled)
                        {
                            _confirmsTaskCompletionSources.Clear();
                        }
                        _nextPublishSeqNo = 1;
                    }

                    enqueued = Enqueue(k);

                    var method = new ConfirmSelect(false);

                    await ModelSendAsync(in method, k.CancellationToken)
                        .ConfigureAwait(false);

                    if (false == await k)
                    {
                        throw new InvalidOperationException(InternalConstants.BugFound);
                    }
                }
                finally
                {
                    if (enqueued)
                    {
                        LogIfTimedOut(k);
                    }
                    else
                    {
                        k.Dispose();
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool ShouldHandleAckOrNack(ulong deliveryTag)
        {
            return _publisherConfirmationsEnabled && _publisherConfirmationTrackingEnabled &&
                deliveryTag > 0 && !_confirmsTaskCompletionSources.IsEmpty;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void HandleAck(ulong deliveryTag, bool multiple)
        {
            if (ShouldHandleAckOrNack(deliveryTag))
            {
                if (multiple)
                {
                    foreach (KeyValuePair<ulong, TaskCompletionSource<bool>> pair in _confirmsTaskCompletionSources.ToArray())
                    {
                        if (pair.Key <= deliveryTag)
                        {
                            if (_confirmsTaskCompletionSources.TryRemove(pair.Key, out TaskCompletionSource<bool>? tcs))
                            {
                                tcs.SetResult(true);
                            }
                        }
                    }
                }
                else
                {
                    if (_confirmsTaskCompletionSources.TryRemove(deliveryTag, out TaskCompletionSource<bool>? tcs))
                    {
                        tcs.SetResult(true);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void HandleNack(ulong deliveryTag, bool multiple, bool isReturn,
            string? exchange = null, string? routingKey = null,
            ushort? replyCode = null, string? replyText = null)
        {
            if (ShouldHandleAckOrNack(deliveryTag))
            {
                if (multiple)
                {
                    foreach (KeyValuePair<ulong, TaskCompletionSource<bool>> pair in _confirmsTaskCompletionSources.ToArray())
                    {
                        if (pair.Key <= deliveryTag)
                        {
                            if (_confirmsTaskCompletionSources.TryRemove(pair.Key, out TaskCompletionSource<bool>? tcs))
                            {
                                PublishException ex = PublishExceptionFactory.Create(isReturn, pair.Key,
                                    exchange, routingKey, replyCode, replyText);
                                tcs.SetException(ex);
                            }
                        }
                    }
                }
                else
                {
                    if (_confirmsTaskCompletionSources.TryRemove(deliveryTag, out TaskCompletionSource<bool>? tcs))
                    {
                        PublishException ex = PublishExceptionFactory.Create(isReturn, deliveryTag,
                            exchange, routingKey, replyCode, replyText);
                        tcs.SetException(ex);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void HandleReturn(BasicReturnEventArgs basicReturnEvent)
        {
            if (_publisherConfirmationsEnabled && _publisherConfirmationTrackingEnabled)
            {
                ulong publishSequenceNumber = 0;
                IReadOnlyBasicProperties props = basicReturnEvent.BasicProperties;
                object? maybeSeqNum = props.Headers?[Constants.PublishSequenceNumberHeader];
                if (maybeSeqNum != null)
                {
                    switch (maybeSeqNum)
                    {
                        case long seqNumLong:
                            publishSequenceNumber = (ulong)seqNumLong;
                            break;
                        case string seqNumString:
                            publishSequenceNumber = ulong.Parse(seqNumString);
                            break;
                        case byte[] seqNumBytes:
                            publishSequenceNumber = ulong.Parse(Encoding.ASCII.GetString(seqNumBytes));
                            break;
                    }
                }

                HandleNack(publishSequenceNumber, multiple: false, isReturn: true,
                    exchange: basicReturnEvent.Exchange, routingKey: basicReturnEvent.RoutingKey,
                    replyCode: basicReturnEvent.ReplyCode, replyText: basicReturnEvent.ReplyText);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private async Task MaybeHandlePublisherConfirmationTcsOnChannelShutdownAsync(ShutdownEventArgs reason)
        {
            if (_disposed)
            {
                return;
            }

            if (_publisherConfirmationsEnabled)
            {
                /*
                 * Note: do NOT pass reason.CancellationToken here. This is shutdown
                 * cleanup whose whole job is to fault the outstanding confirmation TCS;
                 * if the shutdown's own token is already cancelled we would throw out of
                 * the wait and leave publisher-confirm waiters hanging forever. Bound the
                 * wait with a timeout instead so a stuck semaphore cannot block shutdown.
                 */
                if (await _confirmSemaphore.WaitAsync(InternalConstants.DefaultConnectionAbortTimeout, CancellationToken.None)
                    .ConfigureAwait(false))
                {
                    try
                    {
                        MaybeSetExceptionOnConfirmsTcs(reason);
                    }
                    finally
                    {
                        _confirmSemaphore.Release();
                    }
                }
                else
                {
                    // Could not acquire the lock; still fault the TCS so waiters observe
                    // the shutdown rather than hanging.
                    MaybeSetExceptionOnConfirmsTcs(reason);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private async Task<RateLimitLease?> MaybeAcquirePublisherConfirmationLockAsync(CancellationToken cancellationToken)
        {
            if (_publisherConfirmationsEnabled)
            {
                RateLimitLease? lease = null;
                if (_publisherConfirmationTrackingEnabled && _outstandingPublisherConfirmationsRateLimiter is not null)
                {
                    lease = await _outstandingPublisherConfirmationsRateLimiter.AcquireAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    if (false == lease.IsAcquired)
                    {
                        throw new InvalidOperationException("Could not acquire a lease from the rate limiter.");
                    }
                }

                try
                {
                    await _confirmSemaphore.WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    lease?.Dispose();
                    throw;
                }

                return lease;
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MaybeReleasePublisherConfirmationLock(RateLimitLease? lease)
        {
            if (_publisherConfirmationsEnabled)
            {
                _confirmSemaphore.Release();
                lease?.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PublisherConfirmationInfo? MaybeStartPublisherConfirmationTracking()
        {
            if (_publisherConfirmationsEnabled)
            {
                ulong publishSequenceNumber = _nextPublishSeqNo;

                TaskCompletionSource<bool>? publisherConfirmationTcs = null;
                if (_publisherConfirmationTrackingEnabled)
                {
                    publisherConfirmationTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!_confirmsTaskCompletionSources.TryAdd(publishSequenceNumber, publisherConfirmationTcs))
                    {
                        throw new InvalidOperationException($"Failed to track the publisher confirmation for sequence number '{publishSequenceNumber}' because it already exists.");
                    }
                }

                _nextPublishSeqNo++;

                return new PublisherConfirmationInfo(publishSequenceNumber, publisherConfirmationTcs);
            }
            else
            {
                return null;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool MaybeHandleExceptionWithEnabledPublisherConfirmations(PublisherConfirmationInfo? publisherConfirmationInfo,
            Exception ex)
        {
            bool exceptionWasHandled = false;

            if (_publisherConfirmationsEnabled &&
                publisherConfirmationInfo is not null)
            {
                _nextPublishSeqNo--;

                if (_publisherConfirmationTrackingEnabled)
                {
                    _confirmsTaskCompletionSources.TryRemove(publisherConfirmationInfo.PublishSequenceNumber, out _);
                }

                exceptionWasHandled = publisherConfirmationInfo.MaybeHandleException(ex);
            }

            return exceptionWasHandled;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private async Task MaybeEndPublisherConfirmationTrackingAsync(PublisherConfirmationInfo? publisherConfirmationInfo,
            CancellationToken cancellationToken)
        {
            if (_publisherConfirmationsEnabled)
            {
                if (publisherConfirmationInfo is not null)
                {
                    try
                    {
                        await publisherConfirmationInfo.MaybeWaitForConfirmationAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _confirmsTaskCompletionSources.TryRemove(publisherConfirmationInfo.PublishSequenceNumber, out _);
                        throw;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MaybeSetExceptionOnConfirmsTcs(ShutdownEventArgs? reason = null)
        {
            if (!_confirmsTaskCompletionSources.IsEmpty)
            {
                Exception ex;
                if (reason is not null)
                {
                    ex = new AlreadyClosedException(reason);
                }
                else
                {
                    ex = new OperationInterruptedException();
                }
                foreach (TaskCompletionSource<bool> confirmsTaskCompletionSource in _confirmsTaskCompletionSources.Values)
                {
                    confirmsTaskCompletionSource.TrySetException(ex);
                }
                _confirmsTaskCompletionSources.Clear();
            }
        }
    }
}
