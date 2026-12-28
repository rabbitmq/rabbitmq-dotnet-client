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

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class Connection
    {
        // 1xx: connections. IDs are unique across the client, see TestLogging.EventIdsAndNamesAreStable.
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

            [LoggerMessage(EventId = 105, EventName = "ConnectionCloseFailed", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} closing or failed: {Reason}")]
            public static partial void CloseFailed(ILogger logger, string clientProvidedName, string reason, Exception? exception);

            [LoggerMessage(EventId = 106, EventName = "LateChannelCloseReceived", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} received channel.close for channel {ChannelNumber} after its session was removed; sending channel.close-ok")]
            public static partial void LateChannelCloseReceived(ILogger logger, string clientProvidedName, int channelNumber);

            [LoggerMessage(EventId = 107, EventName = "LateChannelCloseOkReceived", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} received late channel.close-ok for channel {ChannelNumber}; releasing reserved channel number")]
            public static partial void LateChannelCloseOkReceived(ILogger logger, string clientProvidedName, int channelNumber);

            [LoggerMessage(EventId = 108, EventName = "LateFrameDiscarded", Level = LogLevel.Debug,
                Message = "Connection {ClientProvidedName} discarded frame type {FrameType} for channel {ChannelNumber} after its session was removed")]
            public static partial void LateFrameDiscarded(ILogger logger, string clientProvidedName, FrameType frameType, int channelNumber);

            [LoggerMessage(EventId = 109, EventName = "ConnectionReestablished", Level = LogLevel.Information,
                Message = "Connection {ClientProvidedName} re-established to {Host}:{Port} by automatic recovery")]
            public static partial void Reestablished(ILogger logger, string clientProvidedName, string host, int port);
        }
    }
}
