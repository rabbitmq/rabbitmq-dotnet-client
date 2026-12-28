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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
        public void WithoutLoggerFactoryTheLoggerIsNullLogger_GH357()
        {
            Assert.Null(new ConnectionFactory().LoggerFactory);
            RabbitMqLoggers loggers = new CreateChannelOptions(false, false).Loggers;
            Assert.Same(RabbitMqLoggers.Null, loggers);
            Assert.All(new[] { loggers.Connection, loggers.Recovery, loggers.Channel, loggers.Consumer, loggers.Tracing },
                logger => Assert.Same(NullLogger.Instance, logger));
        }

        // Users filter on these. Once released, add new ones, never change or reuse one.
        [Fact]
        public void EventIdsAndNamesAreStable_GH357()
        {
            // LogLevel.None: the level is an argument.
            var expected = new (int, string, LogLevel)[]
            {
                (100, "ConnectionEstablished", LogLevel.Information),
                (101, "ConnectionBlocked", LogLevel.Warning),
                (102, "ConnectionUnblocked", LogLevel.Information),
                (103, "HeartbeatMissed", LogLevel.None),
                (104, "ConnectionClosedByBroker", LogLevel.Warning),
                (105, "ConnectionFailed", LogLevel.None),
                (106, "LateChannelCloseReceived", LogLevel.Debug),
                (107, "LateChannelCloseOkReceived", LogLevel.Debug),
                (108, "LateFrameDiscarded", LogLevel.Debug),
                (109, "ConnectionReestablished", LogLevel.Information),
                (110, "HeartbeatTimedOut", LogLevel.Error),
                (111, "SocketClosedUnexpectedly", LogLevel.None),
                (112, "ProtocolError", LogLevel.Error),
                (113, "rabbitmq.client.connection.exception", LogLevel.Warning),
                (114, "ConnectionAttemptFailed", LogLevel.Debug),
                (115, "ConnectionClosed", LogLevel.Information),
                (120, "SocketWriteLoopFailed", LogLevel.Error),
                (130, "BodyOwnerDisposeFailed", LogLevel.Error),
                (200, "RecoveryStarted", LogLevel.Information),
                (201, "RecoverySucceeded", LogLevel.Information),
                (203, "RecoveryCancelled", LogLevel.Information),
                (204, "ConnectionRecoveryFailed", LogLevel.Warning),
                (205, "RecoveryAttemptFailed", LogLevel.None),
                (206, "RecoveryCleanupFailed", LogLevel.Warning),
                (207, "RecoveryLoopFailed", LogLevel.Error),
                (208, "RecoveryStopTimedOut", LogLevel.Warning),
                (209, "TopologyRecoveryFailed", LogLevel.Warning),
                (210, "TopologyRecoveryAbandoned", LogLevel.Debug),
                (211, "TopologyEntitySkipped", LogLevel.Error),
                (212, "RecoveryNotStarted", LogLevel.Warning),
                (300, "ChannelDisposeFailed", LogLevel.Warning),
                (301, "ChannelDeregistrationFailed", LogLevel.Warning),
                (302, "ChannelClosedByBroker", LogLevel.Warning),
                (320, "messaging.send.exception", LogLevel.None),
                (330, "OperationTimedOut", LogLevel.None),
                (400, "ConsumerCallbackUnhandled", LogLevel.Debug),
                (402, "DeliveryUnhandled", LogLevel.Warning),
                (403, "ConsumerCancelledByBroker", LogLevel.Warning),
                (404, "CancelOkFailed", LogLevel.Error),
                (410, "ConsumerWorkDiscarded", LogLevel.Warning),
                (430, "messaging.process.exception", LogLevel.Error),
                (500, "TracingContextExtractorFailed", LogLevel.Error),
                (501, "ActivityStartFailed", LogLevel.Error),
                (502, "ActivityStopFailed", LogLevel.Error)
            };

            LoggerMessageAttribute[] actual = s_logMethods
                .Select(m => m.GetCustomAttribute<LoggerMessageAttribute>()!)
                .OrderBy(a => a.EventId)
                .ToArray();

            Assert.Equal(expected, actual.Select(a => (a.EventId, a.EventName!, a.Level)));
            Assert.Equal(expected.Length, actual.Select(a => a.EventName).Distinct().Count());
        }

        // The notation described in docs/logging.md.
        [Fact]
        public void MessagesNameConnectionsChannelsAndNamesAlike_GH357()
        {
            string[] quoted = { "ConsumerTag", "EntityName", "Exchange", "RoutingKey" };
            Assert.All(s_logMethods, method =>
            {
                string message = method.GetCustomAttribute<LoggerMessageAttribute>()!.Message;

                bool hasChannelAndConnection = message.Contains("{ChannelNumber}") && message.Contains("{ConnectionNumber}");
                string rest = Regex.Replace(message,
                    hasChannelAndConnection ? @"[Cc]hannel #\{ChannelNumber\} of (?=connection #)" : @"[Cc]hannel #\{ChannelNumber\}",
                    string.Empty);
                rest = Regex.Replace(rest, @"[Cc]onnection #\{ConnectionNumber\} \(\{ClientProvidedName\}\)", string.Empty);
                Assert.DoesNotContain("{ChannelNumber}", rest);
                Assert.DoesNotContain("{ConnectionNumber}", rest);
                Assert.DoesNotContain("{ClientProvidedName}", rest);
                Assert.DoesNotContain("#", rest);

                Assert.All(Regex.Matches(message, @"('?)\{(\w+)\}('?)").Cast<Match>(), placeholder =>
                {
                    string expected = quoted.Contains(placeholder.Groups[2].Value) ? "'" : string.Empty;
                    Assert.Equal(expected, placeholder.Groups[1].Value);
                    Assert.Equal(expected, placeholder.Groups[3].Value);
                });

                Assert.Equal(method.GetParameters().Any(p => p.Name == "clientProvidedName"),
                    method.GetParameters().Any(p => p.Name == "connectionNumber"));
            });

            Assert.All(s_logMethods.SelectMany(m => m.GetParameters()).GroupBy(p => p.Name), field =>
                Assert.Single(field.Select(p => Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType).Distinct()));
        }

        [Fact]
        public void LogMessagesKeepTheExceptionInstanceOutOfTheMessage_GH357()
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
        public void EventSourceEventsAreUnchangedWithAndWithoutLogger_GH357(bool withLogger)
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            RabbitMqLoggers loggers = withLogger ? new RabbitMqLoggers(loggerFactory, "name") : RabbitMqLoggers.Null;
            string text = Guid.NewGuid().ToString("N");
            var exception = new InvalidOperationException(text);

            // In this order, IsEnabled(Informational, ...) is false although the first listener gets the event.
            using var everything = new ClientEventListener(EventLevel.LogAlways);
            using var warnings = new ClientEventListener(EventLevel.Warning);

            Connection.Log.LateChannelCloseReceived(loggers, 4321);
            Connection.Log.LateFrameDiscarded(loggers, FrameType.FrameHeader, 4322);
            FallbackConsumer.Log.ConsumerCallbackUnhandled(loggers, 1, "HandleBasicConsumeOkAsync", "basic.consume-ok", text);
            FallbackConsumer.Log.DeliveryUnhandled(loggers, 1, text, 1);
            AutorecoveringConnection.Log.RecoveryStarted(loggers, 1);
            AutorecoveringConnection.Log.RecoveryAborted();
            AutorecoveringConnection.Log.RecoveryAttemptCancelled();
            AutorecoveringConnection.Log.TopologyRecoveryException(exception);
            AutorecoveringConnection.Log.TopologyRecoveryAbandoned(loggers, "queue", "q", exception);
            AutorecoveringConnection.Log.TopologyEntitySkipped(loggers, "queue", "q", text, exception);
            AutorecoveringConnection.Log.ConnectionRecoveryFailed(loggers, 1, TimeSpan.Zero, isClosing: true, exception);
            AutorecoveringConnection.Log.RecoveryAttemptFailed(loggers, LogLevel.Debug, 1, TimeSpan.Zero, exception);
            Connection.Log.Failed(loggers, "Unexpected exception while closing: ", exception);
            Connection.Log.SocketClosedFollowUp(loggers, "follow-up", exception);

            (int, EventLevel, string)[] expected =
            {
                (1, EventLevel.Informational, "Received channel.close for channel 4321 after its session was removed; sending channel.close-ok."),
                (1, EventLevel.Informational, "Discarding frame type FrameHeader for channel 4322 after its session was removed."),
                (1, EventLevel.Informational, $"Unhandled HandleBasicConsumeOkAsync for tag {text}"),
                (1, EventLevel.Informational, $"Unhandled HandleBasicDeliverAsync for tag {text}"),
                (1, EventLevel.Informational, "Performing automatic recovery"),
                (2, EventLevel.Warning, "Connection delegate was manually closed. Aborted recovery."),
                (1, EventLevel.Informational, "Connection recovery cancelled because the connection is closing."),
                (3, EventLevel.Error, "Topology recovery exception"),
                (1, EventLevel.Informational, $"Recovery of a topology entity was abandoned because the connection is closing: {text}"),
                (1, EventLevel.Informational, $"Will not retry recovery because of {text}: it's not a known problem with connectivity, ignoring it"),
                (3, EventLevel.Error, "Connection recovery exception."),
                (3, EventLevel.Error, "Exception when recovering connection. Will try again after retry interval."),
                (3, EventLevel.Error, "Unexpected exception while closing: "),
                (3, EventLevel.Error, "follow-up")
            };
            (int, EventLevel, string)[] written = everything.Events
                .Select(e => (e.EventId, e.Level, (string)e.Payload![0]!))
                .ToArray();
            Assert.All(expected, e => Assert.Contains(e, written));
            Assert.Equal(5, everything.Events.Count(e => e.EventId == 3
                && Equals(((IDictionary<string, object?>)e.Payload![1]!)["Message"], text)));
            // Four of the calls above write to the event source only.
            Assert.Equal(withLogger ? expected.Length - 4 : 0, logs.Count);
        }

        [Fact]
        public void UnhandledDeliveryIsAWarning_GH357()
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            IAsyncBasicConsumer consumer = new FallbackConsumer(new RabbitMqLoggers(loggerFactory, "orders"), channel: null);

            consumer.HandleBasicDeliverAsync("tag", 7, false, "exchange", "key", new BasicProperties(), default);

            FakeLogRecord entry = Assert.Single(logs.GetSnapshot());
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Equal("DeliveryUnhandled", entry.Id.Name);
            Assert.Equal("tag", entry.Field("ConsumerTag"));
        }

        [Theory]
        [InlineData(null, "SpanEvent")]
        [InlineData("", "SpanEvent")]
        [InlineData("log", "SpanEvent")]
        [InlineData("logs,logs/dup", "SpanEvent")]
        [InlineData("logs", "Log")]
        [InlineData("LOGS", "Log")]
        [InlineData("logs/dup", "SpanEventAndLog")]
        public void ExceptionSignalOptInIsParsed_GH1992(string? value, string expected)
        {
            Assert.Equal(expected, RabbitMQActivitySource.ParseExceptionSignal(value).ToString());
        }

        [Theory]
        [InlineData("SpanEvent", true, true)]
        [InlineData("Log", true, false)]
        [InlineData("Log", false, true)]
        [InlineData("SpanEventAndLog", true, true)]
        public void SpanErrorFollowsTheExceptionSignal_GH1992(string signal, bool isLogged, bool spanEvent)
        {
            using var spans = new Spans();
            Activity activity = spans.Start("publish");
            var exception = new InvalidOperationException("boom");

            WithSignal(signal, () => activity.SetActivityError(exception, isLogged));

            AssertError(activity, exception, spanEvent);
        }

        [Fact]
        public async Task FailedEndpointAttemptIsLoggedAtDebug_GH357()
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            var resolver = new DefaultEndpointResolver(new[] { new AmqpTcpEndpoint("host.example", 1234) });

            await Assert.ThrowsAsync<AggregateException>(() => resolver.SelectOneAsync<int>(
                (_, _) => throw new InvalidOperationException(), new RabbitMqLoggers(loggerFactory, "orders"), default));

            FakeLogRecord entry = Assert.Single(logs.GetSnapshot());
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Equal("ConnectionAttemptFailed", entry.Id.Name);
            Assert.Equal("orders", entry.Field("ClientProvidedName"));
            Assert.Equal("host.example", entry.Field("Host"));
            Assert.Equal("1234", entry.Field("Port"));
            entry.AssertCategoryMatchesId();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABadEndpointDoesNotStopTheNextAttempt_GH2132(bool nullSslInsteadOfNullEndpoint)
        {
            var bad = nullSslInsteadOfNullEndpoint
                ? new AmqpTcpEndpoint("host.example", -1, null!)
                : null;
            var resolver = new DefaultEndpointResolver(new[] { bad!, new AmqpTcpEndpoint("good.example") });

            string connected = await resolver.SelectOneAsync(
                (endpoint, _) => Task.FromResult(endpoint!.Ssl.Enabled ? "" : endpoint.HostName),
                RabbitMqLoggers.Null, default);

            Assert.Equal("good.example", connected);
        }

        [Fact]
        public async Task CancelledEndpointAttemptIsNotLogged_GH357()
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            var resolver = new DefaultEndpointResolver(new[] { new AmqpTcpEndpoint("host.example", 1234) });
            using var cts = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.SelectOneAsync<int>((_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            }, new RabbitMqLoggers(loggerFactory, "orders"), cts.Token));

            Assert.Empty(logs.GetSnapshot());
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
            public ClientEventListener(EventLevel level) => EnableEvents(RabbitMqClientEventSource.Log, level);

            public System.Collections.Concurrent.ConcurrentQueue<EventWrittenEventArgs> Events { get; } = new();

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.Payload is { Count: > 0 })
                {
                    Events.Enqueue(eventData);
                }
            }
        }
    }
}
