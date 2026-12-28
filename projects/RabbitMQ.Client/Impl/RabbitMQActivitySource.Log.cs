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

namespace RabbitMQ.Client
{
    public static partial class RabbitMQActivitySource
    {
        // 5xx: tracing. IDs are unique across the client, see TestLogging.EventIdsAndNamesAreStable.
        internal static partial class Log
        {
            public static void TracingContextExtractorFailed(ILogger logger, Exception exception)
            {
                ESLog.Error("A tracing context extractor threw; the message is traced without its upstream context.", exception);
                WriteTracingContextExtractorFailed(logger, exception);
            }

            [LoggerMessage(EventId = 500, EventName = "TracingContextExtractorFailed", Level = LogLevel.Error,
                Message = "A tracing context extractor threw; the message is traced without its upstream context")]
            private static partial void WriteTracingContextExtractorFailed(ILogger logger, Exception exception);

            public static void ActivityStartFailed(ILogger logger, Exception exception)
            {
                ESLog.Error("An ActivityListener callback threw while starting a RabbitMQ span; continuing without a span.", exception);
                WriteActivityStartFailed(logger, exception);
            }

            [LoggerMessage(EventId = 501, EventName = "ActivityStartFailed", Level = LogLevel.Error,
                Message = "An ActivityListener callback threw while starting a RabbitMQ span; continuing without a span")]
            private static partial void WriteActivityStartFailed(ILogger logger, Exception exception);

            public static void ActivityStopFailed(ILogger logger, Exception exception)
            {
                ESLog.Error("An ActivityListener callback threw while stopping a RabbitMQ span.", exception);
                WriteActivityStopFailed(logger, exception);
            }

            [LoggerMessage(EventId = 502, EventName = "ActivityStopFailed", Level = LogLevel.Error,
                Message = "An ActivityListener callback threw while stopping a RabbitMQ span")]
            private static partial void WriteActivityStopFailed(ILogger logger, Exception exception);
        }
    }
}
