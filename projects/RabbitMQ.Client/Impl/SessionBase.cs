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
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.Impl
{
    internal abstract class SessionBase : ISession
    {
        private ShutdownEventArgs? _closeReason;
        public ShutdownEventArgs? CloseReason => Volatile.Read(ref _closeReason);

        protected SessionBase(Connection connection, ushort channelNumber)
        {
            Connection = connection;
            ChannelNumber = channelNumber;
            if (channelNumber != 0)
            {
                // Subscribe to the pre-shutdown event so the session is cleared before the public
                // ConnectionShutdownAsync handlers run (see Connection.OnShutdownAsync). This must
                // be paired with the matching unsubscribe in OnSessionShutdownAsync.
                connection.PreConnectionShutdownAsync += OnConnectionShutdownAsync;
            }
            RabbitMqClientEventSource.Log.ChannelOpened();
        }

        public event AsyncEventHandler<ShutdownEventArgs> SessionShutdownAsync
        {
            add
            {
                if (CloseReason is null)
                {
                    _sessionShutdownAsyncWrapper.AddHandler(value);
                }
                else
                {
                    value(this, CloseReason);
                }
            }
            remove
            {
                _sessionShutdownAsyncWrapper.RemoveHandler(value);
            }
        }
        private AsyncEventingWrapper<ShutdownEventArgs> _sessionShutdownAsyncWrapper;

        public ushort ChannelNumber { get; }

        public CommandReceivedAction? CommandReceived { get; set; }
        public Connection Connection { get; }

        // Some tests build a session without a connection.
        private ILogger Logger => ((Connection?)Connection)?.Loggers.Connection ?? NullLogger.Instance;

        public bool ServerAcceptsConsumerCancelOk => Connection.ServerAcceptsConsumerCancelOk;

        [MemberNotNullWhen(false, nameof(CloseReason))]
        public bool IsOpen => CloseReason is null;

        public override string ToString()
        {
            return $"{GetType().Name}#{ChannelNumber}:{Connection}";
        }

        public Task CloseAsync(ShutdownEventArgs reason, bool notify = true)
        {
            if (Interlocked.CompareExchange(ref _closeReason, reason, null) is null)
            {
                RabbitMqClientEventSource.Log.ChannelClosed();
            }

            if (notify)
            {
                return OnSessionShutdownAsync(CloseReason!);
            }

            return Task.CompletedTask;
        }

        public abstract Task HandleFrameAsync(InboundFrame frame, CancellationToken cancellationToken);

        public Task NotifyAsync(CancellationToken cancellationToken)
        {
            // Ensure that we notify only when session is already closed
            // If not, throw exception, since this is a serious bug in the library
            ShutdownEventArgs? reason = CloseReason;
            if (reason is null)
            {
                throw new InvalidOperationException("Internal Error in SessionBase.NotifyAsync");
            }

            return OnSessionShutdownAsync(reason);
        }

        public virtual ValueTask TransmitAsync<T>(in T cmd, CancellationToken cancellationToken) where T : struct, IOutgoingAmqpMethod
        {
            if (!IsOpen && cmd.ProtocolCommandId != ProtocolCommandId.ChannelCloseOk)
            {
                ThrowAlreadyClosedException();
            }

            OutgoingFrame bytes = Framing.SerializeToFrames(ref Unsafe.AsRef(in cmd), ChannelNumber);
            RabbitMQActivitySource.PopulateMessageEnvelopeSizeOnAmbientPublisherActivity(bytes.Size);
            return Connection.WriteAsync(bytes, cancellationToken);
        }

        public ValueTask TransmitAsync<TMethod, THeader>(in TMethod cmd, in THeader header, ReadOnlySequence<byte> body, IDisposable? bodyOwner, CancellationToken cancellationToken = default)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            if (!IsOpen && cmd.ProtocolCommandId != ProtocolCommandId.ChannelCloseOk)
            {
                BodyOwner.Dispose(bodyOwner, Logger);
                ThrowAlreadyClosedException();
            }

            // This try/catch covers the synchronous window between frame creation and the
            // point where Connection.WriteAsync returns its ValueTask. Once that ValueTask
            // is returned, ownership of `bodyOwner` has transferred to the frame, and any
            // subsequent async fault is handled inside SocketFrameHandler.WriteAsyncCore.
            //
            // If SerializeToFrames throws, `bytes` is still the default OutgoingFrame (Size == 0);
            // we must dispose `bodyOwner` directly because it was never captured.
            // If PopulateMessageEnvelopeSizeOnAmbientPublisherActivity or a synchronous
            // fault inside Connection.WriteAsync throws, `bytes` already owns
            // `bodyOwner`; disposing the frame releases both.
            OutgoingFrame bytes = default;
            try
            {
                bytes = Framing.SerializeToFrames(ref Unsafe.AsRef(in cmd), ref Unsafe.AsRef(in header), body, bodyOwner, ChannelNumber, Connection.MaxPayloadSize);
                RabbitMQActivitySource.PopulateMessageEnvelopeSizeOnAmbientPublisherActivity(bytes.Size);
                return Connection.WriteAsync(bytes, cancellationToken);
            }
            catch
            {
                if (bytes.Size == 0)
                {
                    BodyOwner.Dispose(bodyOwner, Logger);
                }
                else
                {
                    bytes.Dispose(Logger);
                }
                throw;
            }
        }

        public ValueTask TransmitAsync<TMethod, THeader>(in TMethod cmd, in THeader header, ReadOnlyMemory<byte> body, IDisposable? bodyOwner, CancellationToken cancellationToken = default)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            if (!IsOpen && cmd.ProtocolCommandId != ProtocolCommandId.ChannelCloseOk)
            {
                BodyOwner.Dispose(bodyOwner, Logger);
                ThrowAlreadyClosedException();
            }

            OutgoingFrame bytes = default;
            try
            {
                bytes = Framing.SerializeToFrames(ref Unsafe.AsRef(in cmd), ref Unsafe.AsRef(in header), body, bodyOwner, ChannelNumber, Connection.MaxPayloadSize);
                RabbitMQActivitySource.PopulateMessageEnvelopeSizeOnAmbientPublisherActivity(bytes.Size);
                return Connection.WriteAsync(bytes, cancellationToken);
            }
            catch
            {
                if (bytes.Size == 0)
                {
                    BodyOwner.Dispose(bodyOwner, Logger);
                }
                else
                {
                    bytes.Dispose(Logger);
                }
                throw;
            }
        }

        private Task OnConnectionShutdownAsync(object? conn, ShutdownEventArgs reason)
        {
            return CloseAsync(reason);
        }

        private Task OnSessionShutdownAsync(ShutdownEventArgs reason)
        {
            Connection.PreConnectionShutdownAsync -= OnConnectionShutdownAsync;
            return _sessionShutdownAsyncWrapper.InvokeAsync(this, reason);
        }

        private void ThrowAlreadyClosedException()
            => throw new AlreadyClosedException(CloseReason!);
    }
}
