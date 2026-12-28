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
            public static void Established(RabbitMqLoggers loggers, string host, int port, int localPort) =>
                WriteEstablished(loggers.Connection, loggers.ClientProvidedName, host, port, localPort);

            [LoggerMessage(EventId = 100, EventName = "ConnectionEstablished", Level = LogLevel.Information,
                Message = "Connection {ClientProvidedName} established to {Host}:{Port} from local port {LocalPort}")]
            private static partial void WriteEstablished(ILogger logger, string clientProvidedName, string host, int port,
                int localPort);

            public static void Blocked(RabbitMqLoggers loggers, string reason) =>
                WriteBlocked(loggers.Connection, loggers.ClientProvidedName, reason);

            [LoggerMessage(EventId = 101, EventName = "ConnectionBlocked", Level = LogLevel.Warning,
                Message = "The broker blocked connection {ClientProvidedName}: {Reason}")]
            private static partial void WriteBlocked(ILogger logger, string clientProvidedName, string reason);

            public static void Unblocked(RabbitMqLoggers loggers) =>
                WriteUnblocked(loggers.Connection, loggers.ClientProvidedName);

            [LoggerMessage(EventId = 102, EventName = "ConnectionUnblocked", Level = LogLevel.Information,
                Message = "The broker unblocked connection {ClientProvidedName}")]
            private static partial void WriteUnblocked(ILogger logger, string clientProvidedName);

            public static void HeartbeatMissed(RabbitMqLoggers loggers, LogLevel level, int missedHeartbeats) =>
                WriteHeartbeatMissed(loggers.Connection, level, loggers.ClientProvidedName, missedHeartbeats);

            [LoggerMessage(EventId = 103, EventName = "HeartbeatMissed",
                Message = "Nothing has arrived on connection {ClientProvidedName}; heartbeat intervals without traffic in a row: {MissedHeartbeats}")]
            private static partial void WriteHeartbeatMissed(ILogger logger, LogLevel level, string clientProvidedName,
                int missedHeartbeats);

            public static void ClosedByBroker(RabbitMqLoggers loggers, ushort replyCode, string replyText, ushort classId,
                ushort methodId) =>
                WriteClosedByBroker(loggers.Connection, loggers.ClientProvidedName, replyCode, replyText, classId, methodId);

            [LoggerMessage(EventId = 104, EventName = "ConnectionClosedByBroker", Level = LogLevel.Warning,
                Message = "The broker closed connection {ClientProvidedName}: {ReplyCode} {ReplyText} (class {ClassId}, method {MethodId})")]
            private static partial void WriteClosedByBroker(ILogger logger, string clientProvidedName, ushort replyCode,
                string replyText, ushort classId, ushort methodId);

            public static void Failed(RabbitMqLoggers loggers, string eventSourceText, Exception exception) =>
                Failed(loggers, LogLevel.Error, eventSourceText, exception);

            // The FollowUp variants are for a failure that event 110 or 120 has already reported.
            public static void FailedFollowUp(RabbitMqLoggers loggers, string eventSourceText, Exception exception) =>
                Failed(loggers, LogLevel.Debug, eventSourceText, exception);

            private static void Failed(RabbitMqLoggers loggers, LogLevel level, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                WriteFailed(loggers.Connection, level, loggers.ClientProvidedName, exception);
            }

            [LoggerMessage(EventId = 105, EventName = "ConnectionFailed",
                Message = "Connection {ClientProvidedName} failed or did not close cleanly")]
            private static partial void WriteFailed(ILogger logger, LogLevel level, string clientProvidedName, Exception exception);

            public static void LateChannelCloseReceived(RabbitMqLoggers loggers, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info("Received channel.close for channel {0} after its session was removed; sending channel.close-ok.", channelNumber);
                }
                WriteLateChannelCloseReceived(loggers.Connection, loggers.ClientProvidedName, channelNumber);
            }

            [LoggerMessage(EventId = 106, EventName = "LateChannelCloseReceived", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} received channel.close for channel {ChannelNumber}, which is already gone; acknowledging it")]
            private static partial void WriteLateChannelCloseReceived(ILogger logger, string clientProvidedName, int channelNumber);

            public static void LateChannelCloseOkReceived(RabbitMqLoggers loggers, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info("Received late channel.close-ok for channel {0}; releasing reserved channel number.", channelNumber);
                }
                WriteLateChannelCloseOkReceived(loggers.Connection, loggers.ClientProvidedName, channelNumber);
            }

            [LoggerMessage(EventId = 107, EventName = "LateChannelCloseOkReceived", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} received a late channel.close-ok for channel {ChannelNumber}; the number can be used again")]
            private static partial void WriteLateChannelCloseOkReceived(ILogger logger, string clientProvidedName, int channelNumber);

            public static void LateFrameDiscarded(RabbitMqLoggers loggers, FrameType frameType, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info("Discarding frame type {0} for channel {1} after its session was removed.", frameType, channelNumber);
                }
                WriteLateFrameDiscarded(loggers.Connection, loggers.ClientProvidedName, frameType, channelNumber);
            }

            [LoggerMessage(EventId = 108, EventName = "LateFrameDiscarded", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} discarded a frame of type {FrameType} for channel {ChannelNumber}, which is already gone")]
            private static partial void WriteLateFrameDiscarded(ILogger logger, string clientProvidedName, FrameType frameType, int channelNumber);

            public static void Reestablished(RabbitMqLoggers loggers, string host, int port, int localPort) =>
                WriteReestablished(loggers.Connection, loggers.ClientProvidedName, host, port, localPort);

            [LoggerMessage(EventId = 109, EventName = "ConnectionReestablished", Level = LogLevel.Information,
                Message = "Connection {ClientProvidedName} re-established to {Host}:{Port} from local port {LocalPort} by automatic recovery")]
            private static partial void WriteReestablished(ILogger logger, string clientProvidedName, string host, int port,
                int localPort);

            public static void HeartbeatTimedOut(RabbitMqLoggers loggers, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                WriteHeartbeatTimedOut(loggers.Connection, loggers.ClientProvidedName, exception);
            }

            [LoggerMessage(EventId = 110, EventName = "HeartbeatTimedOut", Level = LogLevel.Error,
                Message = "Closing connection {ClientProvidedName} because nothing arrived from the broker for several heartbeat intervals")]
            private static partial void WriteHeartbeatTimedOut(ILogger logger, string clientProvidedName, Exception exception);

            public static void SocketClosedUnexpectedly(RabbitMqLoggers loggers, string eventSourceText, Exception exception) =>
                SocketClosedUnexpectedly(loggers, LogLevel.Error, eventSourceText, exception);

            public static void SocketClosedFollowUp(RabbitMqLoggers loggers, string eventSourceText, Exception exception) =>
                SocketClosedUnexpectedly(loggers, LogLevel.Debug, eventSourceText, exception);

            private static void SocketClosedUnexpectedly(RabbitMqLoggers loggers, LogLevel level, string eventSourceText,
                Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                WriteSocketClosedUnexpectedly(loggers.Connection, level, loggers.ClientProvidedName, exception);
            }

            [LoggerMessage(EventId = 111, EventName = "SocketClosedUnexpectedly",
                Message = "The socket of connection {ClientProvidedName} closed unexpectedly")]
            private static partial void WriteSocketClosedUnexpectedly(ILogger logger, LogLevel level, string clientProvidedName,
                Exception exception);

            public static void ProtocolError(RabbitMqLoggers loggers, string eventSourceText, Exception exception)
            {
                ESLog.Error(eventSourceText, exception);
                ProtocolError(loggers, exception);
            }

            public static void ProtocolError(RabbitMqLoggers loggers, Exception exception) =>
                WriteProtocolError(loggers.Connection, loggers.ClientProvidedName, exception);

            [LoggerMessage(EventId = 112, EventName = "ProtocolError", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} failed with a protocol error")]
            private static partial void WriteProtocolError(ILogger logger, string clientProvidedName, Exception exception);

            public static bool ConnectionFailed(RabbitMqLoggers loggers, Exception exception)
            {
                WriteConnectionFailed(loggers.Connection, loggers.ClientProvidedName, exception);
                return loggers.Connection.IsEnabled(LogLevel.Warning);
            }

            [LoggerMessage(EventId = 113, EventName = "rabbitmq.client.connection.exception", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} could not be established")]
            private static partial void WriteConnectionFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static bool ConnectionAttemptFailed(RabbitMqLoggers loggers, AmqpTcpEndpoint? endpoint, Exception exception)
            {
                // Must not throw, or the other endpoints are not tried. Port reads Ssl when unset, and Ssl can be null. #2132
                int? port = endpoint is not null
                    && (endpoint.PortOrMinusOne != AmqpTcpEndpoint.UseDefaultPort || endpoint.Ssl is not null)
                    ? endpoint.Port
                    : null;
                WriteConnectionAttemptFailed(loggers.Connection, loggers.ClientProvidedName, endpoint?.HostName, port, exception);
                return loggers.Connection.IsEnabled(LogLevel.Debug);
            }

            [LoggerMessage(EventId = 114, EventName = "ConnectionAttemptFailed", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} could not connect to {Host}:{Port}")]
            private static partial void WriteConnectionAttemptFailed(ILogger logger, string clientProvidedName, string? host, int? port,
                Exception exception);
        }
    }
}
