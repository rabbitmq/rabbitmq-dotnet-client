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
            public static void RecoveryStarted(RabbitMqLoggers loggers, int attempt)
            {
                ESLog.Info("Performing automatic recovery");
                WriteRecoveryStarted(loggers.Recovery, attempt, loggers.ConnectionNumber, loggers.ClientProvidedName);
            }

            [LoggerMessage(EventId = 200, EventName = "RecoveryStarted", Level = LogLevel.Information,
                Message = "Starting recovery attempt {Attempt} of connection #{ConnectionNumber} ({ClientProvidedName})")]
            private static partial void WriteRecoveryStarted(ILogger logger, int attempt, int connectionNumber,
            string clientProvidedName);

            public static void RecoverySucceeded(RabbitMqLoggers loggers, int attempt, int skippedEntityCount)
            {
                ESLog.Info("Connection recovery completed");
                WriteRecoverySucceeded(loggers.Recovery, loggers.ConnectionNumber, loggers.ClientProvidedName,
                    attempt, skippedEntityCount);
            }

            [LoggerMessage(EventId = 201, EventName = "RecoverySucceeded", Level = LogLevel.Information,
                Message = "Recovery of connection #{ConnectionNumber} ({ClientProvidedName}) completed on attempt {Attempt}; skipped topology entities: {SkippedEntityCount}")]
            private static partial void WriteRecoverySucceeded(ILogger logger, int connectionNumber,
            string clientProvidedName, int attempt,
                int skippedEntityCount);

            // Event 203 is written once per cancelled recovery, wherever the cancellation lands.
            public static void RecoveryAborted() => ESLog.Warn("Connection delegate was manually closed. Aborted recovery.");

            public static void RecoveryAttemptCancelled() =>
                ESLog.Info("Connection recovery cancelled because the connection is closing.");

            public static void RecoveryCancelled(RabbitMqLoggers loggers) =>
                WriteRecoveryCancelled(loggers.Recovery, loggers.ConnectionNumber, loggers.ClientProvidedName);

            [LoggerMessage(EventId = 203, EventName = "RecoveryCancelled", Level = LogLevel.Information,
                Message = "Stopped recovery of connection #{ConnectionNumber} ({ClientProvidedName}) because it is closing")]
            private static partial void WriteRecoveryCancelled(ILogger logger, int connectionNumber,
            string clientProvidedName);

            public static void ConnectionRecoveryFailed(RabbitMqLoggers loggers, int attempt, TimeSpan retryDelay,
                bool isClosing, Exception exception)
            {
                ESLog.Error("Connection recovery exception.", exception);
                if (false == isClosing)
                {
                    WriteConnectionRecoveryFailed(loggers.Recovery, attempt, loggers.ConnectionNumber,
                        loggers.ClientProvidedName,
                        (long)retryDelay.TotalMilliseconds, exception);
                }
            }

            [LoggerMessage(EventId = 204, EventName = "ConnectionRecoveryFailed", Level = LogLevel.Warning,
                Message = "Recovery attempt {Attempt} of connection #{ConnectionNumber} ({ClientProvidedName}) could not reconnect; retrying in {RetryDelayMs} ms")]
            private static partial void WriteConnectionRecoveryFailed(ILogger logger, int attempt,
            int connectionNumber, string clientProvidedName,
                long retryDelayMs, Exception exception);

            public static void RecoveryAttemptFailed(RabbitMqLoggers loggers, LogLevel level, int attempt, TimeSpan retryDelay,
                Exception exception)
            {
                ESLog.Error("Exception when recovering connection. Will try again after retry interval.", exception);
                WriteRecoveryAttemptFailed(loggers.Recovery, level, attempt, loggers.ConnectionNumber,
                    loggers.ClientProvidedName,
                    (long)retryDelay.TotalMilliseconds, exception);
            }

            [LoggerMessage(EventId = 205, EventName = "RecoveryAttemptFailed",
                Message = "Recovery attempt {Attempt} of connection #{ConnectionNumber} ({ClientProvidedName}) reconnected but could not restore it; retrying in {RetryDelayMs} ms")]
            private static partial void WriteRecoveryAttemptFailed(ILogger logger, LogLevel level, int attempt,
                int connectionNumber, string clientProvidedName, long retryDelayMs, Exception exception);

            public static void RecoveryCleanupFailed(RabbitMqLoggers loggers, Exception exception)
            {
                ESLog.Warn("Exception when aborting previous auto recovery connection.");
                WriteRecoveryCleanupFailed(loggers.Recovery, loggers.ConnectionNumber, loggers.ClientProvidedName,
                    exception);
            }

            [LoggerMessage(EventId = 206, EventName = "RecoveryCleanupFailed", Level = LogLevel.Warning,
                Message = "Could not close the connection opened by a failed recovery attempt of connection #{ConnectionNumber} ({ClientProvidedName})")]
            private static partial void WriteRecoveryCleanupFailed(ILogger logger, int connectionNumber,
            string clientProvidedName, Exception exception);

            public static void RecoveryLoopFailed(RabbitMqLoggers loggers, Exception exception)
            {
                ESLog.Error("Main recovery loop threw unexpected exception.", exception);
                WriteRecoveryLoopFailed(loggers.Recovery, loggers.ConnectionNumber, loggers.ClientProvidedName,
                    exception);
            }

            [LoggerMessage(EventId = 207, EventName = "RecoveryLoopFailed", Level = LogLevel.Error,
                Message = "Recovery of connection #{ConnectionNumber} ({ClientProvidedName}) stopped because of an unexpected error")]
            private static partial void WriteRecoveryLoopFailed(ILogger logger, int connectionNumber,
            string clientProvidedName, Exception exception);

            public static void RecoveryStopTimedOut(RabbitMqLoggers loggers)
            {
                ESLog.Warn("Timeout while trying to stop background AutorecoveringConnection recovery loop.");
                WriteRecoveryStopTimedOut(loggers.Recovery, loggers.ConnectionNumber, loggers.ClientProvidedName);
            }

            [LoggerMessage(EventId = 208, EventName = "RecoveryStopTimedOut", Level = LogLevel.Warning,
                Message = "Timed out waiting for recovery of connection #{ConnectionNumber} ({ClientProvidedName}) to stop")]
            private static partial void WriteRecoveryStopTimedOut(ILogger logger, int connectionNumber,
            string clientProvidedName);

            // Events 209 to 211 name the outcome; the event source also writes this for every failed entity.
            public static void TopologyRecoveryException(Exception exception) =>
                ESLog.Error("Topology recovery exception", exception);

            public static void TopologyRecoveryFailed(RabbitMqLoggers loggers, string entityKind, string entityName,
                Exception exception) =>
                WriteTopologyRecoveryFailed(loggers.Recovery, entityKind, entityName, loggers.ConnectionNumber,
                loggers.ClientProvidedName, exception);

            [LoggerMessage(EventId = 209, EventName = "TopologyRecoveryFailed", Level = LogLevel.Warning,
                Message = "Could not recover {EntityKind} '{EntityName}' of connection #{ConnectionNumber} ({ClientProvidedName}); recovery will be retried")]
            private static partial void WriteTopologyRecoveryFailed(ILogger logger, string entityKind, string entityName,
                int connectionNumber, string clientProvidedName, Exception exception);

            public static void TopologyRecoveryAbandoned(RabbitMqLoggers loggers, string entityKind, string entityName,
                Exception exception)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Recovery of a topology entity was abandoned because the connection is closing: {exception.Message}");
                }
                TopologyRetryAbandoned(loggers, entityKind, entityName, exception);
            }

            public static void TopologyRetryAbandoned(RabbitMqLoggers loggers, string entityKind, string entityName,
                Exception exception) =>
                WriteTopologyRecoveryAbandoned(loggers.Recovery, entityKind, entityName, loggers.ConnectionNumber,
                loggers.ClientProvidedName, exception);

            [LoggerMessage(EventId = 210, EventName = "TopologyRecoveryAbandoned", Level = LogLevel.Debug,
                Message = "Stopped recovering {EntityKind} '{EntityName}' of connection #{ConnectionNumber} ({ClientProvidedName}) because the connection is closing")]
            private static partial void WriteTopologyRecoveryAbandoned(ILogger logger, string entityKind, string entityName,
                int connectionNumber, string clientProvidedName, Exception exception);

            public static void TopologyEntitySkipped(RabbitMqLoggers loggers, string entityKind, string entityName,
                string? exceptionType, Exception exception)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Will not retry recovery because of {exceptionType}: it's not a known problem with connectivity, ignoring it");
                }
                WriteTopologyEntitySkipped(loggers.Recovery, entityKind, entityName, loggers.ConnectionNumber,
                    loggers.ClientProvidedName, exception);
            }

            [LoggerMessage(EventId = 211, EventName = "TopologyEntitySkipped", Level = LogLevel.Error,
                Message = "Could not recover {EntityKind} '{EntityName}' of connection #{ConnectionNumber} ({ClientProvidedName}); skipped it, and recovery continues without it")]
            private static partial void WriteTopologyEntitySkipped(ILogger logger, string entityKind, string entityName,
                int connectionNumber, string clientProvidedName, Exception exception);

            public static void RecoveryNotStarted(RabbitMqLoggers loggers, ushort replyCode, string replyText) =>
                WriteRecoveryNotStarted(loggers.Recovery, loggers.ConnectionNumber, loggers.ClientProvidedName,
                replyCode, replyText);

            [LoggerMessage(EventId = 212, EventName = "RecoveryNotStarted", Level = LogLevel.Warning,
                Message = "Automatic recovery will not start for connection #{ConnectionNumber} ({ClientProvidedName}), which was closed with {ReplyCode} {ReplyText}")]
            private static partial void WriteRecoveryNotStarted(ILogger logger, int connectionNumber,
            string clientProvidedName, ushort replyCode,
                string replyText);
        }
    }
}
