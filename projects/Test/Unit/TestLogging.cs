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

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.ConsumerDispatching;
using RabbitMQ.Client.Logging;
using Xunit;

namespace Test.Unit
{
    public class TestLogging
    {
        private static readonly MethodInfo[] s_logMethods = typeof(ConnectionFactory).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<LoggerMessageAttribute>() != null)
            .ToArray();

        [Fact]
        public void WithoutLoggerFactoryTheLoggerIsNullLogger()
        {
            Assert.Null(new ConnectionFactory().LoggerFactory);
            Assert.Same(NullLogger.Instance, new CreateChannelOptions(false, false).Logger);
        }

        // Users filter on these. Add new ones, never change or reuse one.
        [Fact]
        public void EventIdsAndNamesAreStable()
        {
            var expected = new Dictionary<int, string>
            {
                [100] = "ConnectionEstablished",
                [101] = "ConnectionBlocked",
                [102] = "ConnectionUnblocked",
                [103] = "HeartbeatMissed",
                [104] = "ConnectionClosedByBroker",
                [105] = "ConnectionCloseFailed",
                [106] = "LateChannelCloseReceived",
                [107] = "LateChannelCloseOkReceived",
                [108] = "LateFrameDiscarded",
                [120] = "SocketWriteLoopFailed",
                [130] = "BodyOwnerDisposeFailed",
                [200] = "RecoveryStarted",
                [201] = "RecoverySucceeded",
                [202] = "RecoveryAborted",
                [203] = "RecoveryCancelled",
                [204] = "ConnectionRecoveryFailed",
                [205] = "RecoveryAttemptFailed",
                [206] = "RecoveryCleanupFailed",
                [207] = "RecoveryLoopFailed",
                [208] = "RecoveryStopTimedOut",
                [209] = "TopologyRecoveryFailed",
                [210] = "TopologyRecoveryAbandoned",
                [211] = "TopologyRecoveryNotRetried",
                [300] = "ChannelDisposeFailed",
                [301] = "ChannelDeregistrationFailed",
                [310] = "CancelOkFailed",
                [400] = "ConsumerCallbackUnhandled",
                [401] = "ChannelShutdownUnhandled",
                [410] = "ConsumerWorkDiscarded",
                [420] = "ConsumerDispatcherFailed",
                [500] = "TracingContextExtractorFailed",
                [501] = "ActivityStartFailed",
                [502] = "ActivityStopFailed"
            };

            LoggerMessageAttribute[] actual = s_logMethods
                .Select(m => m.GetCustomAttribute<LoggerMessageAttribute>()!)
                .OrderBy(a => a.EventId)
                .ToArray();

            Assert.Equal(expected.Select(e => (e.Key, e.Value)), actual.Select(a => (a.EventId, a.EventName!)));
            Assert.Equal(expected.Count, expected.Values.Distinct().Count());
        }

        [Fact]
        public void LogMessagesKeepTheExceptionInstanceOutOfTheMessage()
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            ILogger logger = loggerFactory.CreateLogger("RabbitMQ.Client");
            var exception = new InvalidOperationException("exception-text");
            MethodInfo[] methods = s_logMethods
                .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(Exception)))
                .ToArray();

            foreach (MethodInfo method in methods)
            {
                object?[] arguments = method.GetParameters()
                    .Select(p => p.ParameterType == typeof(ILogger) ? logger
                        : p.ParameterType == typeof(Exception) ? exception
                        : p.ParameterType == typeof(string) ? (object)"value"
                        : Activator.CreateInstance(p.ParameterType))
                    .ToArray();
                method.Invoke(null, arguments);
            }

            Assert.NotEmpty(methods);
            Assert.Equal(methods.Length, logs.Count);
            Assert.All(logs.GetSnapshot(), entry =>
            {
                Assert.Same(exception, entry.Exception);
                Assert.Equal("RabbitMQ.Client", entry.Category);
                Assert.DoesNotContain("exception-text", entry.Message);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EventSourceEventsAreUnchangedWithAndWithoutLogger(bool withLogger)
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            ILogger logger = withLogger ? loggerFactory.CreateLogger("RabbitMQ.Client") : NullLogger.Instance;
            string consumerTag = Guid.NewGuid().ToString("N");

            using var listener = new ClientEventListener();
            IAsyncBasicConsumer consumer = new FallbackConsumer(logger);
            consumer.HandleBasicConsumeOkAsync(consumerTag);

            EventWrittenEventArgs written = Assert.Single(listener.Events,
                e => e.Payload![0] is string message && message.Contains(consumerTag));
            Assert.Equal(1, written.EventId);
            Assert.Equal(EventLevel.Informational, written.Level);
            Assert.Equal($"Unhandled HandleBasicConsumeOkAsync for tag {consumerTag}", written.Payload![0]);
            Assert.Equal(withLogger ? 1 : 0, logs.CountOf("ConsumerCallbackUnhandled"));
        }

        private sealed class ClientEventListener : EventListener
        {
            public System.Collections.Concurrent.ConcurrentQueue<EventWrittenEventArgs> Events { get; } = new();

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "rabbitmq-client")
                {
                    EnableEvents(eventSource, EventLevel.Verbose);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                // The base constructor can deliver events before the property is assigned.
                if (eventData.Payload is { Count: > 0 })
                {
                    Events?.Enqueue(eventData);
                }
            }
        }
    }
}
