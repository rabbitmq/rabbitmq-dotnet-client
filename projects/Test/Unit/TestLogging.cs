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
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.ConsumerDispatching;
using RabbitMQ.Client.Impl;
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
                [502] = "ActivityStopFailed",
                [510] = "messaging.send.exception",
                [511] = "messaging.process.exception",
                [512] = "rabbitmq.client.connection.exception"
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

        [Theory]
        [InlineData(null, "SpanEvent")]
        [InlineData("", "SpanEvent")]
        [InlineData("log", "SpanEvent")]
        [InlineData("logs,logs/dup", "SpanEvent")]
        [InlineData("logs", "Log")]
        [InlineData("LOGS", "Log")]
        [InlineData("logs/dup", "SpanEventAndLog")]
        public void ExceptionSignalOptInIsParsed(string? value, string expected)
        {
            Assert.Equal(expected, RabbitMQActivitySource.ParseExceptionSignal(value).ToString());
        }

        [Theory]
        // signal, minimum level of the logger (null: no logger), span event, log record
        [InlineData("SpanEvent", LogLevel.Trace, true, false)]
        [InlineData("Log", LogLevel.Trace, false, true)]
        [InlineData("SpanEventAndLog", LogLevel.Trace, true, true)]
        [InlineData("Log", null, true, false)]
        [InlineData("SpanEventAndLog", null, true, false)]
        [InlineData("Log", LogLevel.Error, true, false)]
        [InlineData("SpanEventAndLog", LogLevel.Error, true, false)]
        public void SpanErrorFollowsTheExceptionSignal(string signal, LogLevel? minimumLevel, bool spanEvent,
            bool logRecord)
        {
            var logs = new FakeLogCollector();
            Activity? loggedIn = null;
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs, _ => loggedIn = Activity.Current,
                minimumLevel ?? LogLevel.Trace);
            ILogger logger = minimumLevel is null ? NullLogger.Instance : loggerFactory.CreateLogger("RabbitMQ.Client");

            // A publish record is a Warning, so an Error minimum disables it.
            using var spans = new Spans();
            Activity activity = spans.Start("publish");
            var exception = new InvalidOperationException("boom");
            WithSignal(signal, () => activity.SetActivityError(exception, logger, SpanExceptionRecord.Send));

            AssertError(activity, exception, spanEvent);
            Assert.Equal(logRecord ? 1 : 0, logs.Count);
            if (logRecord)
            {
                Assert.Same(exception, logs.LatestRecord.Exception);
                Assert.Same(activity, loggedIn);
            }
        }

        [Theory]
        [InlineData("Send", LogLevel.Warning, "messaging.send.exception")]
        [InlineData("Process", LogLevel.Error, "messaging.process.exception")]
        [InlineData("Connection", LogLevel.Warning, "rabbitmq.client.connection.exception")]
        public void SpanErrorRecordFollowsTheMessagingConventions(string name, LogLevel level, string eventName)
        {
            var record = (SpanExceptionRecord)typeof(SpanExceptionRecord).GetField(name)!.GetValue(null)!;
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            using var spans = new Spans();
            Activity activity = spans.Start(name);

            WithSignal("Log", () => activity.SetActivityError(new InvalidOperationException(),
                loggerFactory.CreateLogger("RabbitMQ.Client"), record));

            FakeLogRecord entry = Assert.Single(logs.GetSnapshot());
            Assert.Equal(level, entry.Level);
            Assert.Equal(level, record.Level);
            Assert.Equal(eventName, entry.Id.Name);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SpanErrorRecordIsWrittenWithTheFailingSpanCurrent(bool hasCurrent)
        {
            var loggedIn = new List<Activity?>();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(new FakeLogCollector(),
                _ => loggedIn.Add(Activity.Current));
            using var spans = new Spans();
            Activity failing = spans.Start("failing");
            Activity.Current = null;
            Activity? current = hasCurrent ? spans.Start("current") : null;

            WithSignal("Log", () => failing.SetActivityError(new InvalidOperationException(),
                loggerFactory.CreateLogger("RabbitMQ.Client"), SpanExceptionRecord.Send));

            Assert.Same(failing, Assert.Single(loggedIn));
            Assert.Same(current, Activity.Current);
        }

        [Theory]
        [InlineData("SpanEvent", true, true)]
        [InlineData("Log", true, false)]
        [InlineData("Log", false, true)]
        [InlineData("SpanEventAndLog", true, true)]
        public void AlreadyLoggedExceptionIsNotLoggedAgain(string signal, bool isLogged, bool spanEvent)
        {
            using var spans = new Spans();
            Activity activity = spans.Start("recovery");
            var exception = new InvalidOperationException("boom");

            WithSignal(signal, () => activity.SetActivityError(exception, isLogged));

            AssertError(activity, exception, spanEvent);
        }

        private static void AssertError(Activity activity, Exception exception, bool spanEvent)
        {
            Assert.Equal(spanEvent ? 1 : 0, activity.Events.Count(e => e.Name == "exception"));
            Assert.Equal(ActivityStatusCode.Error, activity.Status);
            Assert.Equal(exception.Message, activity.StatusDescription);
            Assert.Equal(exception.GetType().FullName, activity.GetTagItem("error.type"));
        }

        private static void WithSignal(string signal, Action action)
        {
            ExceptionSignal previous = RabbitMQActivitySource.ExceptionSignal;
            RabbitMQActivitySource.ExceptionSignal = (ExceptionSignal)Enum.Parse(typeof(ExceptionSignal), signal);
            try
            {
                action();
            }
            finally
            {
                RabbitMQActivitySource.ExceptionSignal = previous;
            }
        }

        private sealed class Spans : IDisposable
        {
            private readonly ActivitySource _source = new ActivitySource(Guid.NewGuid().ToString());
            private readonly ActivityListener _listener;
            private readonly List<Activity> _activities = new List<Activity>();

            public Spans()
            {
                _listener = new ActivityListener
                {
                    ShouldListenTo = source => ReferenceEquals(source, _source),
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
                };
                ActivitySource.AddActivityListener(_listener);
            }

            public Activity Start(string name)
            {
                Activity activity = _source.StartActivity(name)!;
                _activities.Add(activity);
                return activity;
            }

            public void Dispose()
            {
                for (int i = _activities.Count - 1; i >= 0; i--)
                {
                    _activities[i].Dispose();
                }

                _listener.Dispose();
                _source.Dispose();
            }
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
