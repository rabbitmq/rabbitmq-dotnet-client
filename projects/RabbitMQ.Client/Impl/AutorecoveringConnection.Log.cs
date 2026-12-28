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
    internal sealed partial class AutorecoveringConnection
    {
        // 2xx: recovery. IDs are unique across the client, see TestLogging.EventIdsAndNamesAreStable.
        internal static partial class Log
        {
            public static void RecoveryStarted(ILogger logger, string clientProvidedName)
            {
                ESLog.Info("Performing automatic recovery");
                WriteRecoveryStarted(logger, clientProvidedName);
            }

            [LoggerMessage(EventId = 200, EventName = "RecoveryStarted", Level = LogLevel.Information,
                Message = "Performing automatic recovery of connection {ClientProvidedName}")]
            private static partial void WriteRecoveryStarted(ILogger logger, string clientProvidedName);

            public static void RecoverySucceeded(ILogger logger, string clientProvidedName)
            {
                ESLog.Info("Connection recovery completed");
                WriteRecoverySucceeded(logger, clientProvidedName);
            }

            [LoggerMessage(EventId = 201, EventName = "RecoverySucceeded", Level = LogLevel.Information,
                Message = "Recovery of connection {ClientProvidedName} completed")]
            private static partial void WriteRecoverySucceeded(ILogger logger, string clientProvidedName);

            public static void RecoveryAborted(ILogger logger, string clientProvidedName)
            {
                ESLog.Warn("Connection delegate was manually closed. Aborted recovery.");
                WriteRecoveryAborted(logger, clientProvidedName);
            }

            [LoggerMessage(EventId = 202, EventName = "RecoveryAborted", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} delegate was manually closed. Aborted recovery")]
            private static partial void WriteRecoveryAborted(ILogger logger, string clientProvidedName);

            public static void RecoveryCancelled(ILogger logger, string clientProvidedName)
            {
                ESLog.Info("Connection recovery cancelled because the connection is closing.");
                WriteRecoveryCancelled(logger, clientProvidedName);
            }

            [LoggerMessage(EventId = 203, EventName = "RecoveryCancelled", Level = LogLevel.Information,
                Message = "Recovery of connection {ClientProvidedName} cancelled because the connection is closing")]
            private static partial void WriteRecoveryCancelled(ILogger logger, string clientProvidedName);

            public static void ConnectionRecoveryFailed(ILogger logger, string clientProvidedName, Exception exception)
            {
                ESLog.Error("Connection recovery exception.", exception);
                WriteConnectionRecoveryFailed(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 204, EventName = "ConnectionRecoveryFailed", Level = LogLevel.Error,
                Message = "Connection {ClientProvidedName} recovery exception")]
            private static partial void WriteConnectionRecoveryFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static void RecoveryAttemptFailed(ILogger logger, string clientProvidedName, Exception exception)
            {
                ESLog.Error("Exception when recovering connection. Will try again after retry interval.", exception);
                WriteRecoveryAttemptFailed(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 205, EventName = "RecoveryAttemptFailed", Level = LogLevel.Error,
                Message = "Exception when recovering connection {ClientProvidedName}. Will try again after retry interval")]
            private static partial void WriteRecoveryAttemptFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static void RecoveryCleanupFailed(ILogger logger, string clientProvidedName, Exception exception)
            {
                ESLog.Warn("Exception when aborting previous auto recovery connection.");
                WriteRecoveryCleanupFailed(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 206, EventName = "RecoveryCleanupFailed", Level = LogLevel.Warning,
                Message = "Connection {ClientProvidedName} threw when aborting the previous auto recovery connection")]
            private static partial void WriteRecoveryCleanupFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static void RecoveryLoopFailed(ILogger logger, string clientProvidedName, Exception exception)
            {
                ESLog.Error("Main recovery loop threw unexpected exception.", exception);
                WriteRecoveryLoopFailed(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 207, EventName = "RecoveryLoopFailed", Level = LogLevel.Error,
                Message = "Main recovery loop of connection {ClientProvidedName} threw unexpected exception")]
            private static partial void WriteRecoveryLoopFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static void RecoveryStopTimedOut(ILogger logger, string clientProvidedName)
            {
                ESLog.Warn("Timeout while trying to stop background AutorecoveringConnection recovery loop.");
                WriteRecoveryStopTimedOut(logger, clientProvidedName);
            }

            [LoggerMessage(EventId = 208, EventName = "RecoveryStopTimedOut", Level = LogLevel.Warning,
                Message = "Timeout while trying to stop the background recovery loop of connection {ClientProvidedName}")]
            private static partial void WriteRecoveryStopTimedOut(ILogger logger, string clientProvidedName);

            public static void TopologyRecoveryFailed(ILogger logger, string clientProvidedName, Exception exception)
            {
                ESLog.Error("Topology recovery exception", exception);
                WriteTopologyRecoveryFailed(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 209, EventName = "TopologyRecoveryFailed", Level = LogLevel.Error,
                Message = "Topology recovery exception on connection {ClientProvidedName}")]
            private static partial void WriteTopologyRecoveryFailed(ILogger logger, string clientProvidedName, Exception exception);

            public static void TopologyRecoveryAbandoned(ILogger logger, string clientProvidedName, Exception exception)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Recovery of a topology entity was abandoned because the connection is closing: {exception.Message}");
                }
                WriteTopologyRecoveryAbandoned(logger, clientProvidedName, exception);
            }

            [LoggerMessage(EventId = 210, EventName = "TopologyRecoveryAbandoned", Level = LogLevel.Information,
                Message = "Recovery of a topology entity on connection {ClientProvidedName} was abandoned because the connection is closing")]
            private static partial void WriteTopologyRecoveryAbandoned(ILogger logger, string clientProvidedName, Exception exception);

            public static void TopologyRecoveryNotRetried(ILogger logger, string clientProvidedName, string? exceptionType, Exception exception)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Will not retry recovery because of {exceptionType}: it's not a known problem with connectivity, ignoring it");
                }
                WriteTopologyRecoveryNotRetried(logger, clientProvidedName, exceptionType, exception);
            }

            [LoggerMessage(EventId = 211, EventName = "TopologyRecoveryNotRetried", Level = LogLevel.Information,
                Message = "Will not retry recovery on connection {ClientProvidedName} because of {ExceptionType}: it's not a known problem with connectivity, ignoring it")]
            private static partial void WriteTopologyRecoveryNotRetried(ILogger logger, string clientProvidedName, string? exceptionType, Exception exception);
        }
    }
}
