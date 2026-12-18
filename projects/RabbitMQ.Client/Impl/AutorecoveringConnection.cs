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
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class AutorecoveringConnection : IConnection
    {
        private readonly ConnectionConfig _config;
        // list of endpoints provided on initial connection.
        // on re-connection, the next host in the line is chosen using
        // IHostnameSelector
        private readonly IEndpointResolver _endpoints;

        private Connection _innerConnection;
        private bool _disposed;
        private int _isDisposing;

        // Tells connections apart in the shared EventSource log; the number covers missing and shared names. #2238.
        private static long s_connectionCount;
        internal string LogPrefix { get; }

        private Connection InnerConnection
        {
            get
            {
                ThrowIfDisposed();
                return _innerConnection;
            }
        }

        internal AutorecoveringConnection(ConnectionConfig config, IEndpointResolver endpoints, Connection innerConnection)
        {
            _config = config;
            _endpoints = endpoints;
            _innerConnection = innerConnection;
            LogPrefix = $"[{config.ClientProvidedName}#{Interlocked.Increment(ref s_connectionCount)}] ";

            ConnectionShutdownAsync += HandleConnectionShutdownAsync;

            _recoverySucceededAsyncWrapper =
                new AsyncEventingWrapper<AsyncEventArgs>("OnConnectionRecovery", onExceptionAsync);

            _connectionRecoveryErrorAsyncWrapper =
                new AsyncEventingWrapper<ConnectionRecoveryErrorEventArgs>("OnConnectionRecoveryError", onExceptionAsync);

            _consumerTagChangeAfterRecoveryAsyncWrapper =
                new AsyncEventingWrapper<ConsumerTagChangedAfterRecoveryEventArgs>("OnConsumerRecovery", onExceptionAsync);

            _queueNameChangedAfterRecoveryAsyncWrapper =
                new AsyncEventingWrapper<QueueNameChangedAfterRecoveryEventArgs>("OnQueueRecovery", onExceptionAsync);

            _recoveringConsumerAsyncWrapper =
                new AsyncEventingWrapper<RecoveringConsumerEventArgs>("OnRecoveringConsumer", onExceptionAsync);

            Task onExceptionAsync(Exception exception, string context, CancellationToken cancellationToken) =>
                _innerConnection.OnCallbackExceptionAsync(CallbackExceptionEventArgs.Build(exception, context, cancellationToken));
        }

        internal static async ValueTask<AutorecoveringConnection> CreateAsync(ConnectionConfig config, IEndpointResolver endpoints, Activity? connectionActivity,
            CancellationToken cancellationToken)
        {
            IFrameHandler fh = await endpoints.SelectOneAsync(config.FrameHandlerFactoryAsync, cancellationToken)
                .ConfigureAwait(false);
            connectionActivity?.SetNetworkTags(fh);
            Connection innerConnection = new(config, fh);
            AutorecoveringConnection connection = new(config, endpoints, innerConnection);
            try
            {
                await innerConnection.OpenAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    /*
                     * abort: true, so this is bounded by the abort ceiling regardless of what is
                     * passed. Name it, rather than the 30 second close default that #1973 now
                     * silently reduces to it.
                     */
                    await connection.CloseAsync(Constants.InternalError, "FailedOpen",
                        InternalConstants.MaxConnectionAbortTimeout, true,
                        cancellationToken).ConfigureAwait(false);
                    await connection.DisposeAsync()
                        .ConfigureAwait(false);
                }
                catch
                {
                }

                throw;
            }

            return connection;
        }

        public event AsyncEventHandler<AsyncEventArgs> RecoverySucceededAsync
        {
            add => _recoverySucceededAsyncWrapper.AddHandler(value);
            remove => _recoverySucceededAsyncWrapper.RemoveHandler(value);
        }
        private AsyncEventingWrapper<AsyncEventArgs> _recoverySucceededAsyncWrapper;

        public event AsyncEventHandler<ConnectionRecoveryErrorEventArgs> ConnectionRecoveryErrorAsync
        {
            add => _connectionRecoveryErrorAsyncWrapper.AddHandler(value);
            remove => _connectionRecoveryErrorAsyncWrapper.RemoveHandler(value);
        }
        private AsyncEventingWrapper<ConnectionRecoveryErrorEventArgs> _connectionRecoveryErrorAsyncWrapper;

        public event AsyncEventHandler<CallbackExceptionEventArgs> CallbackExceptionAsync
        {
            add => InnerConnection.CallbackExceptionAsync += value;
            remove => InnerConnection.CallbackExceptionAsync -= value;
        }

        public event AsyncEventHandler<ConnectionBlockedEventArgs> ConnectionBlockedAsync
        {
            add => InnerConnection.ConnectionBlockedAsync += value;
            remove => InnerConnection.ConnectionBlockedAsync -= value;
        }

        public event AsyncEventHandler<ShutdownEventArgs> ConnectionShutdownAsync
        {
            add => InnerConnection.ConnectionShutdownAsync += value;
            remove => InnerConnection.ConnectionShutdownAsync -= value;
        }

        public event AsyncEventHandler<AsyncEventArgs> ConnectionUnblockedAsync
        {
            add => InnerConnection.ConnectionUnblockedAsync += value;
            remove => InnerConnection.ConnectionUnblockedAsync -= value;
        }

        public event AsyncEventHandler<ConsumerTagChangedAfterRecoveryEventArgs> ConsumerTagChangeAfterRecoveryAsync
        {
            add => _consumerTagChangeAfterRecoveryAsyncWrapper.AddHandler(value);
            remove => _consumerTagChangeAfterRecoveryAsyncWrapper.RemoveHandler(value);
        }
        private AsyncEventingWrapper<ConsumerTagChangedAfterRecoveryEventArgs> _consumerTagChangeAfterRecoveryAsyncWrapper;

        public event AsyncEventHandler<QueueNameChangedAfterRecoveryEventArgs> QueueNameChangedAfterRecoveryAsync
        {
            add => _queueNameChangedAfterRecoveryAsyncWrapper.AddHandler(value);
            remove => _queueNameChangedAfterRecoveryAsyncWrapper.RemoveHandler(value);
        }
        private AsyncEventingWrapper<QueueNameChangedAfterRecoveryEventArgs> _queueNameChangedAfterRecoveryAsyncWrapper;

        public event AsyncEventHandler<RecoveringConsumerEventArgs> RecoveringConsumerAsync
        {
            add => _recoveringConsumerAsyncWrapper.AddHandler(value);
            remove => _recoveringConsumerAsyncWrapper.RemoveHandler(value);
        }
        private AsyncEventingWrapper<RecoveringConsumerEventArgs> _recoveringConsumerAsyncWrapper;

        public string? ClientProvidedName => _config.ClientProvidedName;

        public ushort ChannelMax => InnerConnection.ChannelMax;

        public IDictionary<string, object?> ClientProperties => InnerConnection.ClientProperties;

        public ShutdownEventArgs? CloseReason => InnerConnection.CloseReason;

        public AmqpTcpEndpoint Endpoint => InnerConnection.Endpoint;

        public uint FrameMax => InnerConnection.FrameMax;

        public TimeSpan Heartbeat => InnerConnection.Heartbeat;

        public bool IsOpen => _innerConnection.IsOpen;

        public int LocalPort => InnerConnection.LocalPort;

        public int RemotePort => InnerConnection.RemotePort;

        public IDictionary<string, object?>? ServerProperties => InnerConnection.ServerProperties;

        public IEnumerable<ShutdownReportEntry> ShutdownReport => InnerConnection.ShutdownReport;

        public IProtocol Protocol => Endpoint.Protocol;

        public ValueTask<RecoveryAwareChannel> CreateNonRecoveringChannelAsync(
            CreateChannelOptions createChannelOptions,
            CancellationToken cancellationToken = default)
        {
            ISession session = InnerConnection.CreateSession();
            return RecoveryAwareChannel.CreateAndOpenAsync(session, createChannelOptions, cancellationToken);
        }

        public override string ToString()
            => $"AutorecoveringConnection({InnerConnection.Id},{Endpoint},{GetHashCode()})";

        internal ValueTask CloseFrameHandlerAsync()
        {
            return InnerConnection.FrameHandler.CloseAsync(CancellationToken.None);
        }

        ///<summary>API-side invocation of updating the secret.</summary>
        public Task UpdateSecretAsync(string newSecret, string reason,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            EnsureIsOpen();
            return _innerConnection.UpdateSecretAsync(newSecret, reason, cancellationToken);
        }

        ///<summary>Asynchronous API-side invocation of connection.close with timeout.</summary>
        public async Task CloseAsync(ushort reasonCode, string reasonText, TimeSpan timeout, bool abort,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            Task CloseInnerConnectionAsync()
            {
                if (_innerConnection.IsOpen)
                {
                    return _innerConnection.CloseAsync(reasonCode, reasonText, timeout, abort, cancellationToken);
                }
                else
                {
                    return Task.CompletedTask;
                }
            }

            try
            {
                await StopRecoveryLoopAsync(cancellationToken)
                    .ConfigureAwait(false);

                await CloseInnerConnectionAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    await CloseInnerConnectionAsync()
                        .ConfigureAwait(false);
                }
                catch (Exception innerConnectionException)
                {
                    throw new AggregateException(ex, innerConnectionException);
                }

                throw;
            }
        }

        public async Task<IChannel> CreateChannelAsync(CreateChannelOptions? createChannelOptions = default,
            CancellationToken cancellationToken = default)
        {
            EnsureIsOpen();

            createChannelOptions = CreateChannelOptions.ForConnection(createChannelOptions, _config);
            RecoveryAwareChannel recoveryAwareChannel = await CreateNonRecoveringChannelAsync(createChannelOptions, cancellationToken)
                .ConfigureAwait(false);

            var autorecoveringChannel = new AutorecoveringChannel(this, recoveryAwareChannel, createChannelOptions);

            await RecordChannelAsync(autorecoveringChannel, channelsSemaphoreHeld: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return autorecoveringChannel;
        }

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

            try
            {
#if NETSTANDARD
                _recoveryCancellationTokenSource.Cancel();
#else
                await _recoveryCancellationTokenSource.CancelAsync()
                    .ConfigureAwait(false);
#endif
            }
            catch
            {
                // Ensure dispose does not throw any exceptions.
            }

            try
            {
                await _innerConnection.DisposeAsync()
                    .ConfigureAwait(false);
            }
            catch (OperationInterruptedException)
            {
                // ignored, see rabbitmq/rabbitmq-dotnet-client#133
            }
            finally
            {
                try
                {
                    /*
                     * _recordedEntitiesSemaphore and _channelsSemaphore are
                     * deliberately NOT disposed. Disposing a SemaphoreSlim while
                     * another task is parked in WaitAsync leaves that waiter pending
                     * forever: it does not fault, it does not cancel, and neither the
                     * waiter's own token nor its wait timeout releases it. Both are
                     * awaited from the recording and recovery paths, which run
                     * concurrently with disposal, and a recovery attempt parked on
                     * either one would never return. Issue #1968 is the confirmed
                     * instance of this pattern.
                     *
                     * _recoveryCancellationTokenSource is still disposed: unlike
                     * SemaphoreSlim here, a CancellationTokenSource owns a timer and
                     * registrations that need reclaiming, and cancelling it above
                     * already released anything waiting on its token.
                     *
                     * See issue #1976.
                     */
                    _channels.Clear();
                    _recoveryCancellationTokenSource.Dispose();
                }
                catch
                {
                }

                _disposed = true;
            }
        }

        private void EnsureIsOpen()
            => InnerConnection.EnsureIsOpen();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                ThrowDisposed();
            }

            return;

            [DoesNotReturn]
            static void ThrowDisposed() => throw new ObjectDisposedException(typeof(AutorecoveringConnection).FullName);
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
    }
}
