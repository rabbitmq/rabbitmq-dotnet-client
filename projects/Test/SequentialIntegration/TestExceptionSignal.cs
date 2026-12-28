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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Impl;
using RabbitMQ.Client.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Test.SequentialIntegration
{
    public class TestExceptionSignal
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);
        private readonly ITestOutputHelper _output;

        public TestExceptionSignal(ITestOutputHelper output)
        {
            _output = output;
        }

        [Theory]
        // signal, spans, minimum level of the logger (null: no LoggerFactory)
        [InlineData("SpanEvent", false, LogLevel.Trace)]
        [InlineData("Log", false, LogLevel.Trace)]
        [InlineData("SpanEventAndLog", false, LogLevel.Trace)]
        [InlineData("SpanEvent", true, LogLevel.Trace)]
        [InlineData("Log", true, LogLevel.Trace)]
        [InlineData("SpanEventAndLog", true, LogLevel.Trace)]
        [InlineData("Log", true, LogLevel.Critical)]
        [InlineData("Log", true, null)]
        public async Task EveryFailureIsLoggedOnceAndTheSignalDecidesTheSpanException_GH1992(string signalName,
            bool withSpans, LogLevel? minimumLevel)
        {
            var signal = (ExceptionSignal)Enum.Parse(typeof(ExceptionSignal), signalName);
            var stopped = new ConcurrentQueue<Activity>();
            using ActivityListener listener = withSpans ? Listen(stopped.Enqueue) : null;
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = minimumLevel is null
                ? null
                : FakeLogging.CreateFactory(logs, minimumLevel.Value);

            ExceptionSignal previous = RabbitMQActivitySource.ExceptionSignal;
            RabbitMQActivitySource.ExceptionSignal = signal;
            try
            {
                await FailToConnectAsync(loggerFactory);
                await FailToConsumeAndPublishAsync(loggerFactory);
                await FailOneRecoveryAttemptAsync(loggerFactory);
            }
            finally
            {
                RabbitMQActivitySource.ExceptionSignal = previous;
            }

            bool isLogged = minimumLevel == LogLevel.Trace;
            FakeLogRecord[] failures = logs.GetSnapshot().Where(IsFailure).ToArray();
            if (isLogged)
            {
                Assert.Equal(new[]
                {
                    (113, "rabbitmq.client.connection.exception", LogLevel.Warning, 1),
                    (114, "ConnectionAttemptFailed", LogLevel.Debug, 2),
                    (204, "ConnectionRecoveryFailed", LogLevel.Warning, 1),
                    (320, "messaging.send.exception", LogLevel.Debug, 1),
                    (320, "messaging.send.exception", LogLevel.Warning, 1),
                    (430, "messaging.process.exception", LogLevel.Error, 1)
                }, failures.GroupBy(r => (r.Id.Id, r.Id.Name, r.Level))
                    .Select(g => (g.Key.Id, g.Key.Name, g.Key.Level, g.Count()))
                    .OrderBy(g => g.Id).ThenBy(g => g.Level));
                Assert.Equal(failures.Length, failures.Select(r => r.Exception).Distinct().Count());
                Assert.All(failures, r => r.AssertCategoryMatchesId());
            }
            else
            {
                Assert.Empty(failures);
            }

            Activity[] failed = stopped.Where(a => a.Status == ActivityStatusCode.Error).ToArray();
            Assert.Equal(withSpans ? 7 : 0, failed.Length);
            foreach (Activity activity in failed)
            {
                _output.WriteLine($"{activity.OperationName}: {activity.Events.Count()} events");
                Assert.NotNull(activity.GetTagItem("error.type"));
                bool spanEvent = signal != ExceptionSignal.Log || !isLogged;
                Assert.Equal(spanEvent ? 1 : 0, activity.Events.Count(e => e.Name == "exception"));
            }

            if (withSpans && isLogged)
            {
                // Each record is written with its own failing span current.
                Assert.Equal(failed.Select(a => a.SpanId.ToHexString()).OrderBy(id => id),
                    failures.Select(r => r.SpanId()).OrderBy(id => id));
            }
            else
            {
                Assert.All(failures, r => Assert.Null(r.SpanId()));
            }
        }

        [Fact]
        public async Task ClosedChannelIsLoggedOnceAndItsFailedPublishesAtDebug_GH357()
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            var factory = new ConnectionFactory { LoggerFactory = loggerFactory, ClientProvidedName = "orders" };
            await using IConnection connection = await factory.CreateConnectionAsync();
            await using IChannel channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));

            for (int i = 0; i < 3; i++)
            {
                await Assert.ThrowsAnyAsync<Exception>(async () =>
                    await channel.BasicPublishAsync("no-such-exchange", "key", Encoding.UTF8.GetBytes("message")));
            }

            FakeLogRecord closed = Assert.Single(logs.GetSnapshot(), r => r.Id.Name == "ChannelClosedByBroker");
            Assert.Equal(LogLevel.Warning, closed.Level);
            Assert.StartsWith($"The broker closed channel #1 of connection #{closed.Field("ConnectionNumber")} (orders): 404 NOT_FOUND",
                closed.Message);
            Assert.Equal("60", closed.Field("ClassId"));
            Assert.Equal("40", closed.Field("MethodId"));
            FakeLogRecord[] publishes = logs.GetSnapshot().Where(r => r.Id.Name == "messaging.send.exception").ToArray();
            Assert.Equal(3, publishes.Length);
            Assert.All(publishes, r => Assert.Equal(LogLevel.Debug, r.Level));
            Assert.All(publishes, r => Assert.Equal(
                $"Publishing to exchange 'no-such-exchange' with routing key 'key' on channel #1 of connection #{closed.Field("ConnectionNumber")} (orders) failed",
                r.Message));
        }

        [Fact]
        public async Task CallerAndShutdownCancellationAreNotLogged_GH1992()
        {
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);

            await CancelPublishAsync(loggerFactory);
            await CancelConnectAsync(loggerFactory);
            await CloseChannelWithDeliveryInFlightAsync(loggerFactory);

            Assert.DoesNotContain(logs.GetSnapshot(), IsFailure);
        }

        [Fact]
        public async Task TracingFailuresAreLoggedUnderTheTracingCategory_GH357()
        {
            using ActivityListener listener = Listen(_ => { });
            using var throwing = new ActivityListener
            {
                ShouldListenTo = source => source.Name.StartsWith("RabbitMQ.Client.", StringComparison.Ordinal),
                ActivityStarted = _ => throw new InvalidOperationException("listener failure")
            };
            ActivitySource.AddActivityListener(throwing);
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);

            await FailToConnectAsync(loggerFactory);

            FakeLogRecord[] records = logs.GetSnapshot().Where(r => r.Id.Name == "ActivityStartFailed").ToArray();
            Assert.NotEmpty(records);
            Assert.All(records, r => r.AssertCategoryMatchesId());
        }

        private static bool IsFailure(FakeLogRecord record) =>
            record.Id.Name.EndsWith(".exception", StringComparison.Ordinal)
            || record.Id.Name is "ConnectionAttemptFailed" or "ConnectionRecoveryFailed";

        private static ActivityListener Listen(Action<Activity> stopped)
        {
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name.StartsWith("RabbitMQ.Client.", StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = stopped
            };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }

        private static async Task FailToConnectAsync(ILoggerFactory loggerFactory)
        {
            var factory = new ConnectionFactory { LoggerFactory = loggerFactory, Port = 1 };

            await Assert.ThrowsAsync<BrokerUnreachableException>(() => factory.CreateConnectionAsync());
        }

        private static async Task FailToConsumeAndPublishAsync(ILoggerFactory loggerFactory)
        {
            var factory = new ConnectionFactory { LoggerFactory = loggerFactory };
            await using IConnection connection = await factory.CreateConnectionAsync();
            await using IChannel channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
            QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
            var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.CallbackExceptionAsync += (_, _) =>
            {
                reported.TrySetResult(true);
                return Task.CompletedTask;
            };
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, _) => throw new InvalidOperationException("consumer failure");
            await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer);
            await channel.BasicPublishAsync("", queue.QueueName, Encoding.UTF8.GetBytes("message"));
            await reported.Task.WaitAsync(s_timeout);

            // The first fails on the confirmation, the second on the send to the closed channel.
            await Assert.ThrowsAsync<PublishReturnException>(async () =>
                await channel.BasicPublishAsync("", "no-such-queue", mandatory: true, Encoding.UTF8.GetBytes("message")));
            await channel.CloseAsync();
            await Assert.ThrowsAsync<AlreadyClosedException>(async () =>
                await channel.BasicPublishAsync("", "no-such-queue", Encoding.UTF8.GetBytes("message")));
        }

        private async Task FailOneRecoveryAttemptAsync(ILoggerFactory loggerFactory)
        {
            var factory = new ConnectionFactory { LoggerFactory = loggerFactory, NetworkRecoveryInterval = TimeSpan.FromSeconds(1) };
            var resolver = new FailingOnceResolver();
            string name = Guid.NewGuid().ToString();
            await using IConnection connection = await factory.CreateConnectionAsync(resolver, name);
            var recovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.RecoverySucceededAsync += (_, _) =>
            {
                recovered.TrySetResult(true);
                return Task.CompletedTask;
            };
            resolver.FailNext = true;

            await new Util(_output).CloseConnectionAsync(name);
            await recovered.Task.WaitAsync(s_timeout);
        }

        private static async Task CancelPublishAsync(ILoggerFactory loggerFactory)
        {
            using var cts = new CancellationTokenSource();
            // Cancels once the publish is under way: its span starts inside the guarded region.
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.PublisherSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = _ => cts.Cancel()
            };
            ActivitySource.AddActivityListener(listener);
            var factory = new ConnectionFactory { LoggerFactory = loggerFactory };
            await using IConnection connection = await factory.CreateConnectionAsync();
            await using IChannel channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await channel.BasicPublishAsync("", "no-such-queue", Encoding.UTF8.GetBytes("message"), cts.Token));
            Assert.True(cts.IsCancellationRequested);
        }

        private static async Task CancelConnectAsync(ILoggerFactory loggerFactory)
        {
            // Accepts the socket and never answers, so the cancellation arrives during the handshake.
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                var factory = new ConnectionFactory
                {
                    LoggerFactory = loggerFactory,
                    HostName = IPAddress.Loopback.ToString(),
                    Port = ((IPEndPoint)server.LocalEndpoint).Port
                };
                using var cts = new CancellationTokenSource();
                Task<IConnection> connect = factory.CreateConnectionAsync(cts.Token);
                using TcpClient peer = await server.AcceptTcpClientAsync();
                cts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
            }
            finally
            {
                server.Stop();
            }
        }

        private static async Task CloseChannelWithDeliveryInFlightAsync(ILoggerFactory loggerFactory)
        {
            var factory = new ConnectionFactory { LoggerFactory = loggerFactory };
            await using IConnection connection = await factory.CreateConnectionAsync();
            await using IChannel channel = await connection.CreateChannelAsync();
            QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
            var consumer = new ParkedConsumer(channel);
            await channel.BasicConsumeAsync(queue.QueueName, autoAck: true, consumer);
            await channel.BasicPublishAsync("", queue.QueueName, Encoding.UTF8.GetBytes("message"));
            await consumer.InFlight.Task.WaitAsync(s_timeout);

            await channel.CloseAsync();
        }

        // AsyncEventingBasicConsumer swallows the cancellation before the dispatcher sees it.
        private sealed class ParkedConsumer : AsyncDefaultBasicConsumer
        {
            public ParkedConsumer(IChannel channel) : base(channel)
            {
            }

            public TaskCompletionSource<bool> InFlight { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override async Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag,
                bool redelivered, string exchange, string routingKey, IReadOnlyBasicProperties properties,
                ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
            {
                InFlight.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }

        private sealed class FailingOnceResolver : IEndpointResolver
        {
            public bool FailNext { get; set; }

            public IEnumerable<AmqpTcpEndpoint> All()
            {
                if (FailNext)
                {
                    FailNext = false;
                    return new[] { new AmqpTcpEndpoint("localhost", 1) };
                }

                return new[] { new AmqpTcpEndpoint("localhost") };
            }
        }
    }
}
