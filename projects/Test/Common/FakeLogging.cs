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
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace Test
{
    public static class FakeLogging
    {
        // Activity tracking records the current span as a scope on each record.
        public static ILoggerFactory CreateFactory(FakeLogCollector logs, LogLevel minimumLevel = LogLevel.Trace)
        {
            return LoggerFactory.Create(builder => builder
                .AddProvider(new FakeLoggerProvider(logs))
                .SetMinimumLevel(minimumLevel)
                .Configure(o => o.ActivityTrackingOptions = ActivityTrackingOptions.SpanId | ActivityTrackingOptions.TraceId));
        }

        public static int CountOf(this FakeLogCollector logs, string eventName) =>
            logs.GetSnapshot().Count(r => r.Id.Name == eventName);

        public static async Task WaitForAsync(this FakeLogCollector logs, string eventName, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (logs.CountOf(eventName) == 0)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"{eventName} was not logged");
                }

                await Task.Delay(50);
            }
        }

        // Event ID ranges and categories line up, see docs/logging.md.
        public static void AssertCategoryMatchesId(this FakeLogRecord record)
        {
            string[] areas = { "Connection", "Recovery", "Channel", "Consumer", "Tracing" };
            Assert.Equal($"RabbitMQ.Client.{areas[record.Id.Id / 100 - 1]}", record.Category);
        }

        public static object Field(this FakeLogRecord record, string name) =>
            record.StructuredState.Single(p => p.Key == name).Value;

        public static string SpanId(this FakeLogRecord record) =>
            record.Scopes.OfType<IEnumerable<KeyValuePair<string, object>>>()
                .SelectMany(scope => scope)
                .Where(p => p.Key == "SpanId")
                .Select(p => p.Value.ToString())
                .SingleOrDefault();
    }
}
