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
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Logging;
using RabbitMQ.Client.Util;

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class Connection
    {
        private readonly CancellationTokenSource _mainLoopCts = new CancellationTokenSource();
        private readonly IFrameHandler _frameHandler;
        private Task _mainLoopTask;

        private async Task MainLoop()
        {
            CancellationToken mainLoopToken = _mainLoopCts.Token;
            try
            {
                await ReceiveLoopAsync(mainLoopToken)
                    .ConfigureAwait(false);
            }
#if NETSTANDARD
            catch (ThreadAbortException taex)
            {
                /*
                 * https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/826
                 */
                var ea = new ShutdownEventArgs(ShutdownInitiator.Library,
                    Constants.InternalError,
                    "Thread aborted (AppDomain unloaded?)",
                    exception: taex,
                    cancellationToken: mainLoopToken);
                await HandleMainLoopExceptionAsync(ea)
                    .ConfigureAwait(false);
            }
#endif
            catch (EndOfStreamException eose)
            {
                // Possible heartbeat exception
                var ea = new ShutdownEventArgs(ShutdownInitiator.Library,
                    0,
                    "End of stream",
                    exception: eose,
                    cancellationToken: mainLoopToken);
                await HandleMainLoopExceptionAsync(ea)
                    .ConfigureAwait(false);
            }
            catch (HardProtocolException hpe)
            {
                await HardProtocolExceptionHandlerAsync(hpe, mainLoopToken)
                    .ConfigureAwait(false);
            }
            catch (FileLoadException fileLoadException)
            {
                /*
                 * https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1434
                 * Ensure that these exceptions eventually make it to application code
                 */
                var ea = new ShutdownEventArgs(ShutdownInitiator.Library,
                    Constants.InternalError,
                    fileLoadException.Message,
                    exception: fileLoadException,
                    cancellationToken: mainLoopToken);
                await HandleMainLoopExceptionAsync(ea)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ocex)
            {
                if (mainLoopToken.IsCancellationRequested)
                {
                    // ignore
                }
                else
                {
                    var ea = new ShutdownEventArgs(ShutdownInitiator.Library,
                        Constants.InternalError,
                        ocex.Message,
                        exception: ocex,
                        cancellationToken: mainLoopToken);
                    await HandleMainLoopExceptionAsync(ea)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (_frameHandler.WriteLoopException is Exception writeLoopException
                && ex is IOException or SocketException or ObjectDisposedException)
            {
                // The write loop's own socket close leaves the read reporting only the abort, so the
                // write failure is the cause. The clauses above keep an end of stream and the rest. #2108
                LogCloseError(Log.FailedFollowUp, "Receive loop stopped after the write loop failed", ex);
                var ea = new ShutdownEventArgs(ShutdownInitiator.Library,
                    Constants.InternalError,
                    ShutdownEventArgs.SafeMessage(writeLoopException),
                    exception: writeLoopException,
                    cancellationToken: mainLoopToken);
                await HandleMainLoopExceptionAsync(ea)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var ea = new ShutdownEventArgs(ShutdownInitiator.Library,
                    Constants.InternalError,
                    ex.Message,
                    exception: ex,
                    cancellationToken: mainLoopToken);
                await HandleMainLoopExceptionAsync(ea)
                    .ConfigureAwait(false);
            }

            using var cts = new CancellationTokenSource(InternalConstants.DefaultConnectionCloseTimeout);
            await FinishCloseAsync(cts.Token)
                .ConfigureAwait(false);
        }

        private async Task ReceiveLoopAsync(CancellationToken mainLoopCancellationToken)
        {
            InboundFrame frame = new InboundFrame();

            while (false == _closed)
            {
                mainLoopCancellationToken.ThrowIfCancellationRequested();

                while (_frameHandler.TryReadFrame(frame))
                {
                    NotifyHeartbeatListener();
                    await ProcessFrameAsync(frame, mainLoopCancellationToken)
                        .ConfigureAwait(false);
                }

                // Done reading frames synchronously, go async
                await _frameHandler.ReadFrameAsync(frame, mainLoopCancellationToken)
                    .ConfigureAwait(false);
                NotifyHeartbeatListener();
                await ProcessFrameAsync(frame, mainLoopCancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private async Task ProcessFrameAsync(InboundFrame frame, CancellationToken cancellationToken)
        {
            if (frame.Channel == 0)
            {
                if (frame.Type == FrameType.FrameHeartbeat)
                {
                    // Ignore it: we've already recently reset the heartbeat
                }
                else
                {
                    // In theory, we could get non-connection.close-ok
                    // frames here while we're quiescing (m_closeReason !=
                    // null). In practice, there's a limited number of
                    // things the server can ask of us on channel 0 -
                    // essentially, just connection.close. That, combined
                    // with the restrictions on pipelining, mean that
                    // we're OK here to handle channel 0 traffic in a
                    // quiescing situation, even though technically we
                    // should be ignoring everything except
                    // connection.close-ok.
                    await _session0.HandleFrameAsync(frame, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                // If we're still m_running, but have a m_closeReason,
                // then we must be quiescing, which means any inbound
                // frames for non-zero channels (and any inbound
                // commands on channel zero that aren't
                // Connection.CloseOk) must be discarded.
                if (CloseReason is null)
                {
                    // No close reason, not quiescing the
                    // connection. Handle the frame. (Of course, the
                    // Session itself may be quiescing this particular
                    // channel, but that's none of our concern.)
                    //
                    // A frame can arrive after the session is removed, usually the close-ok answering a client close
                    // that crossed a broker close. It is treated as for a closed channel. #2206.
                    if (_sessionManager.TryLookup(frame.Channel, out ISession? session))
                    {
                        await session.HandleFrameAsync(frame, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await HandleFrameForMissingSessionAsync(frame, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            frame.TryReturnPayload();
        }

        private async Task HandleFrameForMissingSessionAsync(InboundFrame frame, CancellationToken cancellationToken)
        {
            if (frame.Type == FrameType.FrameMethod && frame.Payload.Length >= 4)
            {
                var commandId = (ProtocolCommandId)NetworkOrderDeserializer.ReadUInt32(frame.Payload.Span);
                if (commandId == ProtocolCommandId.ChannelClose)
                {
                    Log.LateChannelCloseReceived(_config.Loggers, frame.Channel);

                    var closeOk = new ChannelCloseOk();
                    OutgoingFrame bytes = Framing.SerializeToFrames(ref closeOk, (ushort)frame.Channel);
                    await WriteAsync(bytes, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (commandId == ProtocolCommandId.ChannelCloseOk
                    && _sessionManager.ReleaseAwaitingCloseOk(frame.Channel))
                {
                    Log.LateChannelCloseOkReceived(_config.Loggers, frame.Channel);
                    return;
                }
            }

            Log.LateFrameDiscarded(_config.Loggers, frame.Type, frame.Channel);
        }

        ///<remarks>
        /// May be called more than once. Should therefore be idempotent.
        ///</remarks>
        private void MaybeTerminateMainloopAndStopHeartbeatTimers(bool cancelMainLoop = false)
        {
            if (cancelMainLoop)
            {
                _mainLoopCts.Cancel();
            }
            MaybeStopHeartbeatTimers();
        }

        private async Task HandleMainLoopExceptionAsync(ShutdownEventArgs reason, bool isHeartbeatTimeout = false)
        {
            // Event 110 or 120 has already reported these two causes.
            bool isReported = isHeartbeatTimeout;
            if (_frameHandler.WriteLoopException is Exception writeLoopException)
            {
                if (ReferenceEquals(writeLoopException, reason.Exception))
                {
                    isReported = true;
                }
                else
                {
                    LogCloseError(Log.FailedFollowUp, "The write loop failed before the connection closed", writeLoopException);
                }
            }

            string message = reason.GetLogMessage();
            if (false == SetCloseReason(reason))
            {
                // Unless the application is closing, what ended the connection is already reported.
                isReported |= CloseReason!.Initiator != ShutdownInitiator.Application;
                LogCloseError(isReported ? Log.FailedFollowUp : Log.Failed,
                    $"unexpected main loop exception while closing: {message}", reason.Exception!);
                return;
            }

            _channel0.MaybeSetConnectionStartException(reason.Exception!);

            /*
             * The reason minted by MainLoop carries _mainLoopCts.Token, and shutdown
             * handlers are invoked SEQUENTIALLY. A handler that awaits
             * args.CancellationToken (the documented way to observe "this connection is
             * going away") would otherwise park on a token that only FinishCloseAsync
             * cancels -- and MainLoop reaches FinishCloseAsync only after every handler
             * returns. That is a deadlock: the handler waits out its own timeout while
             * MainLoop waits on the handler.
             *
             * By the time we get here the connection is unrecoverably down and the close
             * reason is set, so cancel the main loop token up front. Handlers then see an
             * already-cancelled token and unwind immediately, which is the correct signal.
             * See issue #1960.
             */
            MaybeTerminateMainloopAndStopHeartbeatTimers(cancelMainLoop: true);

            await OnShutdownAsync(reason).ConfigureAwait(false);
            Action<RabbitMqLoggers, string, Exception> write = isReported ? Log.FailedFollowUp : Log.Failed;
            // A heartbeat timeout already has its own event, although its exception is an end of stream.
            if (false == isHeartbeatTimeout && reason.Exception is (IOException and not FileLoadException) or SocketException)
            {
                write = isReported ? Log.SocketClosedFollowUp : Log.SocketClosedUnexpectedly;
            }

            LogCloseError(write, $"unexpected connection closure: {message}", reason.Exception!);
        }

        private async Task HardProtocolExceptionHandlerAsync(HardProtocolException hpe,
            CancellationToken mainLoopCancellationToken)
        {
            if (SetCloseReason(hpe.ShutdownReason))
            {
                Log.ProtocolError(_config.Loggers, hpe);
                await OnShutdownAsync(hpe.ShutdownReason).ConfigureAwait(false);
                await _session0.SetSessionClosingAsync(false, mainLoopCancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    var cmd = new ConnectionClose(hpe.ShutdownReason.ReplyCode, hpe.ShutdownReason.ReplyText, 0, 0);
                    await _session0.TransmitAsync(in cmd, mainLoopCancellationToken)
                        .ConfigureAwait(false);
                    if (hpe.CanShutdownCleanly)
                    {
                        await ClosingLoopAsync(mainLoopCancellationToken)
                           .ConfigureAwait(false);
                    }
                }
                catch (IOException ioe)
                {
                    LogCloseError(Log.SocketClosedUnexpectedly, "Broker closed socket unexpectedly", ioe);
                }
            }
            else
            {
                LogCloseError(Log.ProtocolError, "Hard Protocol Exception occurred while closing the connection", hpe);
            }
        }

        ///<remarks>
        /// Loop only used while quiescing. Use only to cleanly close connection
        ///</remarks>
        private async Task ClosingLoopAsync(CancellationToken mainLoopCancellationToken)
        {
            try
            {
                _frameHandler.ReadTimeout = default;
                // Wait for response/socket closure or timeout
                await ReceiveLoopAsync(mainLoopCancellationToken)
                   .ConfigureAwait(false);
            }
            catch (ObjectDisposedException ode)
            {
                if (false == _closed)
                {
                    LogCloseError(Log.Failed, "Connection didn't close cleanly", ode);
                }
            }
            catch (EndOfStreamException eose)
            {
                if (_channel0.CloseReason is null)
                {
                    LogCloseError(Log.SocketClosedUnexpectedly, "Connection didn't close cleanly. Socket closed unexpectedly", eose);
                }
            }
            catch (IOException ioe)
            {
                LogCloseError(Log.SocketClosedUnexpectedly, "Connection didn't close cleanly. Socket closed unexpectedly", ioe);
            }
            catch (Exception e)
            {
                LogCloseError(Log.Failed, "Unexpected exception while closing: ", e);
            }
        }
    }
}
