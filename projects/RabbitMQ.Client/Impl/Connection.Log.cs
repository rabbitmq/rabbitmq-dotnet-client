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
                Message = "Connection established to {Host}:{Port}")]
            public static partial void Established(ILogger logger, string host, int port);

            [LoggerMessage(EventId = 101, EventName = "ConnectionBlocked", Level = LogLevel.Warning,
                Message = "Connection blocked by the broker: {Reason}")]
            public static partial void Blocked(ILogger logger, string reason);

            [LoggerMessage(EventId = 102, EventName = "ConnectionUnblocked", Level = LogLevel.Information,
                Message = "Connection unblocked by the broker")]
            public static partial void Unblocked(ILogger logger);

            [LoggerMessage(EventId = 103, EventName = "HeartbeatMissed", Level = LogLevel.Warning,
                Message = "Missed {MissedHeartbeats} consecutive heartbeats")]
            public static partial void HeartbeatMissed(ILogger logger, int missedHeartbeats);

            [LoggerMessage(EventId = 104, EventName = "ConnectionClosedByBroker", Level = LogLevel.Warning,
                Message = "Connection closed by the broker: {ReplyCode} {ReplyText}")]
            public static partial void ClosedByBroker(ILogger logger, ushort replyCode, string replyText);

            [LoggerMessage(EventId = 105, EventName = "ConnectionCloseFailed", Level = LogLevel.Error,
                Message = "Connection closing or failed: {Reason}")]
            public static partial void CloseFailed(ILogger logger, string reason, Exception? exception);

            [LoggerMessage(EventId = 106, EventName = "LateChannelCloseReceived", Level = LogLevel.Information,
                Message = "Received channel.close for channel {ChannelNumber} after its session was removed; sending channel.close-ok")]
            public static partial void LateChannelCloseReceived(ILogger logger, int channelNumber);

            [LoggerMessage(EventId = 107, EventName = "LateChannelCloseOkReceived", Level = LogLevel.Information,
                Message = "Received late channel.close-ok for channel {ChannelNumber}; releasing reserved channel number")]
            public static partial void LateChannelCloseOkReceived(ILogger logger, int channelNumber);

            [LoggerMessage(EventId = 108, EventName = "LateFrameDiscarded", Level = LogLevel.Information,
                Message = "Discarding frame type {FrameType} for channel {ChannelNumber} after its session was removed")]
            public static partial void LateFrameDiscarded(ILogger logger, FrameType frameType, int channelNumber);
        }
    }
}
