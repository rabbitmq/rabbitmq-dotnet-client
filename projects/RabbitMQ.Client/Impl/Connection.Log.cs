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
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class Connection
    {
        // 1xx: connections. IDs are unique across the client, see TestLogging.EventIdsAndNamesAreStable_GH357.
        internal static partial class Log
        {
            [LoggerMessage(EventId = 100, EventName = "ConnectionEstablished", Level = LogLevel.Information,
                Message = "Connection {ClientProvidedName} established to {Host}:{Port}")]
            public static partial void Established(ILogger logger, string clientProvidedName, string host, int port);

            [LoggerMessage(EventId = 101, EventName = "ConnectionBlocked", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} blocked by the broker: {Reason}")]
            public static partial void Blocked(ILogger logger, string clientProvidedName, string reason);

            [LoggerMessage(EventId = 102, EventName = "ConnectionUnblocked", Level = LogLevel.Information,
                Message = "Connection {ClientProvidedName} unblocked by the broker")]
            public static partial void Unblocked(ILogger logger, string clientProvidedName);

            [LoggerMessage(EventId = 103, EventName = "HeartbeatMissed",
                Message = "Connection {ClientProvidedName} missed {MissedHeartbeats} consecutive heartbeats")]
            public static partial void HeartbeatMissed(ILogger logger, LogLevel level, string clientProvidedName, int missedHeartbeats);

            [LoggerMessage(EventId = 104, EventName = "ConnectionClosedByBroker", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} closed by the broker: {ReplyCode} {ReplyText}")]
            public static partial void ClosedByBroker(ILogger logger, string clientProvidedName, ushort replyCode, string replyText);

            public static void CloseFailed(ILogger logger, string clientProvidedName, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                // Only the event source and the shutdown report keep a trailing separator.
                WriteCloseFailed(logger, clientProvidedName, eventSourceText.TrimEnd(':', ' '), exception);
            }

            [LoggerMessage(EventId = 105, EventName = "ConnectionCloseFailed", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} closing or failed: {Reason}")]
            private static partial void WriteCloseFailed(ILogger logger, string clientProvidedName, string reason, Exception exception);

            public static void LateChannelCloseReceived(ILogger logger, string clientProvidedName, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info("Received channel.close for channel {0} after its session was removed; sending channel.close-ok.", channelNumber);
                }
                WriteLateChannelCloseReceived(logger, clientProvidedName, channelNumber);
            }

            [LoggerMessage(EventId = 106, EventName = "LateChannelCloseReceived", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} received channel.close for channel {ChannelNumber} after its session was removed; sending channel.close-ok")]
            private static partial void WriteLateChannelCloseReceived(ILogger logger, string clientProvidedName, int channelNumber);

            public static void LateChannelCloseOkReceived(ILogger logger, string clientProvidedName, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info("Received late channel.close-ok for channel {0}; releasing reserved channel number.", channelNumber);
                }
                WriteLateChannelCloseOkReceived(logger, clientProvidedName, channelNumber);
            }

            [LoggerMessage(EventId = 107, EventName = "LateChannelCloseOkReceived", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} received late channel.close-ok for channel {ChannelNumber}; releasing reserved channel number")]
            private static partial void WriteLateChannelCloseOkReceived(ILogger logger, string clientProvidedName, int channelNumber);

            public static void LateFrameDiscarded(ILogger logger, string clientProvidedName, FrameType frameType, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info("Discarding frame type {0} for channel {1} after its session was removed.", frameType, channelNumber);
                }
                WriteLateFrameDiscarded(logger, clientProvidedName, frameType, channelNumber);
            }

            [LoggerMessage(EventId = 108, EventName = "LateFrameDiscarded", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} discarded frame type {FrameType} for channel {ChannelNumber} after its session was removed")]
            private static partial void WriteLateFrameDiscarded(ILogger logger, string clientProvidedName, FrameType frameType, int channelNumber);

            [LoggerMessage(EventId = 109, EventName = "ConnectionReestablished", Level = LogLevel.Information,
                Message = "Connection {ClientProvidedName} re-established to {Host}:{Port} by automatic recovery")]
            public static partial void Reestablished(ILogger logger, string clientProvidedName, string host, int port);

            public static void HeartbeatTimedOut(ILogger logger, string clientProvidedName, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                WriteHeartbeatTimedOut(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 110, EventName = "HeartbeatTimedOut", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} is closing because the broker stopped sending heartbeats")]
            private static partial void WriteHeartbeatTimedOut(ILogger logger, string clientProvidedName, Exception exception);

            public static void SocketClosedUnexpectedly(ILogger logger, string clientProvidedName, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                WriteSocketClosedUnexpectedly(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 111, EventName = "SocketClosedUnexpectedly", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} socket closed unexpectedly")]
            private static partial void WriteSocketClosedUnexpectedly(ILogger logger, string clientProvidedName, Exception exception);

            public static void ProtocolError(ILogger logger, string clientProvidedName, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                WriteProtocolError(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 112, EventName = "ProtocolError", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} failed with a protocol error")]
            internal static partial void WriteProtocolError(ILogger logger, string clientProvidedName, Exception exception);

            public static bool ConnectionFailed(ILogger logger, string clientProvidedName, Exception exception)
            {
                WriteConnectionFailed(logger, clientProvidedName, exception);
                return logger.IsEnabled(LogLevel.Warning);
            }

            [LoggerMessage(EventId = 113, EventName = "rabbitmq.client.connection.exception", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} could not be established")]
            private static partial void WriteConnectionFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static bool ConnectionAttemptFailed(ILogger logger, string clientProvidedName, AmqpTcpEndpoint? endpoint,
                Exception exception)
            {
                // Must not throw, or the other endpoints are not tried. Port reads Ssl when unset, and Ssl can be null. #2132
                int? port = endpoint is not null
                    && (endpoint.PortOrMinusOne != AmqpTcpEndpoint.UseDefaultPort || endpoint.Ssl is not null)
                    ? endpoint.Port
                    : null;
                WriteConnectionAttemptFailed(logger, clientProvidedName, endpoint?.HostName, port, exception);
                return logger.IsEnabled(LogLevel.Debug);
            }

            [LoggerMessage(EventId = 114, EventName = "ConnectionAttemptFailed", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} attempt to {Host}:{Port} failed")]
            private static partial void WriteConnectionAttemptFailed(ILogger logger, string clientProvidedName, string? host, int? port,
                Exception exception);
        }
    }
}
