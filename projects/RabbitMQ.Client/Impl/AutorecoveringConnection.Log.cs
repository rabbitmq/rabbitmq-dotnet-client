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
    internal sealed partial class AutorecoveringConnection
    {
        // 2xx: recovery. IDs are unique across the client, see TestLogging.EventIdsAndNamesAreStable.
        internal static partial class Log
        {
            [LoggerMessage(EventId = 200, EventName = "RecoveryStarted", Level = LogLevel.Information,
                Message = "Performing automatic recovery of connection {ClientProvidedName}")]
            public static partial void RecoveryStarted(ILogger logger, string clientProvidedName);

            [LoggerMessage(EventId = 201, EventName = "RecoverySucceeded", Level = LogLevel.Information,
                Message = "Recovery of connection {ClientProvidedName} completed")]
            public static partial void RecoverySucceeded(ILogger logger, string clientProvidedName);

            [LoggerMessage(EventId = 202, EventName = "RecoveryAborted", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} delegate was manually closed. Aborted recovery")]
            public static partial void RecoveryAborted(ILogger logger, string clientProvidedName);

            [LoggerMessage(EventId = 203, EventName = "RecoveryCancelled", Level = LogLevel.Information,
                Message = "Recovery of connection {ClientProvidedName} cancelled because the connection is closing")]
            public static partial void RecoveryCancelled(ILogger logger, string clientProvidedName);

            [LoggerMessage(EventId = 204, EventName = "ConnectionRecoveryFailed", Level = LogLevel.Error,
                Message = "Connection recovery exception")]
            public static partial void ConnectionRecoveryFailed(ILogger logger, Exception exception);

            [LoggerMessage(EventId = 205, EventName = "RecoveryAttemptFailed", Level = LogLevel.Error,
                Message = "Exception when recovering connection {ClientProvidedName}. Will try again after retry interval")]
            public static partial void RecoveryAttemptFailed(ILogger logger, string clientProvidedName, Exception exception);

            [LoggerMessage(EventId = 206, EventName = "RecoveryCleanupFailed", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} threw when aborting the previous auto recovery connection")]
            public static partial void RecoveryCleanupFailed(ILogger logger, string clientProvidedName, Exception exception);

            [LoggerMessage(EventId = 207, EventName = "RecoveryLoopFailed", Level = LogLevel.Error,
                Message = "Main recovery loop of connection {ClientProvidedName} threw unexpected exception")]
            public static partial void RecoveryLoopFailed(ILogger logger, string clientProvidedName, Exception exception);

            [LoggerMessage(EventId = 208, EventName = "RecoveryStopTimedOut", Level = LogLevel.Warning,
                Message = "Timeout while trying to stop the background recovery loop of connection {ClientProvidedName}")]
            public static partial void RecoveryStopTimedOut(ILogger logger, string clientProvidedName);

            [LoggerMessage(EventId = 209, EventName = "TopologyRecoveryFailed", Level = LogLevel.Error,
                Message = "Topology recovery exception on connection {ClientProvidedName}")]
            public static partial void TopologyRecoveryFailed(ILogger logger, string clientProvidedName, Exception exception);

            [LoggerMessage(EventId = 210, EventName = "TopologyRecoveryAbandoned", Level = LogLevel.Information,
                Message = "Recovery of a topology entity on connection {ClientProvidedName} was abandoned because the connection is closing")]
            public static partial void TopologyRecoveryAbandoned(ILogger logger, string clientProvidedName, Exception exception);

            [LoggerMessage(EventId = 211, EventName = "TopologyRecoveryNotRetried", Level = LogLevel.Information,
                Message = "Will not retry recovery on connection {ClientProvidedName} because of {ExceptionType}: it's not a known problem with connectivity, ignoring it")]
            public static partial void TopologyRecoveryNotRetried(ILogger logger, string clientProvidedName, string? exceptionType, Exception exception);
        }
    }
}
