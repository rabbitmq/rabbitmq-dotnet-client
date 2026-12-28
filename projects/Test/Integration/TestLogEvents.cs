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
using System.Diagnostics.Tracing;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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

namespace Test.Integration
{
    public class TestLogEvents : IDisposable
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

        private readonly Util _util;
        private readonly FakeLogCollector _logs = new FakeLogCollector();
        private readonly ILoggerFactory _loggerFactory;
        private readonly ClientEvents _clientEvents = new ClientEvents();
        private readonly string _name = Guid.NewGuid().ToString();

        public TestLogEvents(ITestOutputHelper output)
        {
            _util = new Util(output);
            _loggerFactory = FakeLogging.CreateFactory(_logs);
        }

        public void Dispose()
        {
            _clientEvents.Dispose();
            _loggerFactory.Dispose();
            _util.Dispose();
        }

        [Fact]
        public async Task ABrokerCancelledConsumerIsLogged_GH357()
        {
            await using IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
            await using IChannel channel = await connection.CreateChannelAsync();
            QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
            string consumerTag = await channel.BasicConsumeAsync(queue.QueueName, true, new AsyncEventingBasicConsumer(channel));

            await channel.QueueDeleteAsync(queue.QueueName);
            await _logs.WaitForAsync("ConsumerCancelledByBroker", s_timeout);

            FakeLogRecord record = Single("ConsumerCancelledByBroker", LogLevel.Warning);
            Assert.Equal(consumerTag, record.Field("ConsumerTag"));
            AssertChannelFields(record, channel);
        }

        [Fact]
        public async Task TheApplicationsOwnCancelAndChannelCloseAreNotLogged_GH357()
        {
            IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
            await using (connection)
            {
                await using IChannel channel = await connection.CreateChannelAsync();
                QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
                string consumerTag = await channel.BasicConsumeAsync(queue.QueueName, true, new AsyncEventingBasicConsumer(channel));
                await channel.BasicCancelAsync(consumerTag);
                await channel.CloseAsync();
                await connection.CloseAsync();
            }

            Assert.Equal(new[] { "ConnectionEstablished", "ConnectionClosed" }, _logs.GetSnapshot().Select(r => r.Id.Name));
        }

        [Fact]
        public async Task AThrowingConsumerIsLoggedWithItsDelivery_GH357()
        {
            await using IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
            await using IChannel channel = await connection.CreateChannelAsync();
            QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
            await channel.BasicPublishAsync("", queue.QueueName, new byte[1]);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, _) => throw new InvalidOperationException("consumer failed");

            string consumerTag = await channel.BasicConsumeAsync(queue.QueueName, true, consumer);
            await _logs.WaitForAsync("messaging.process.exception", s_timeout);

            FakeLogRecord record = Single("messaging.process.exception", LogLevel.Error);
            Assert.Equal(consumerTag, record.Field("ConsumerTag"));
            Assert.Equal("1", record.Field("DeliveryTag"));
            AssertChannelFields(record, channel);
        }

        [Fact]
        public async Task DiscardedConsumerWorkIsOneRecord_GH357()
        {
            const int messages = 5;
            ConnectionFactory factory = CreateFactory();
            factory.AutomaticRecoveryEnabled = false;
            await using IConnection connection = await factory.CreateConnectionAsync(_name);
            await using IChannel channel = await connection.CreateChannelAsync();
            QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
            for (int i = 0; i < messages; i++)
            {
                await channel.BasicPublishAsync("", queue.QueueName, new byte[1]);
            }

            // Only a dispatcher worker that dies leaves work behind, and the callback exception event never lets one.
            // Without its default exception callback, a throwing handler does.
            FieldInfo wrapper = typeof(Channel).GetField("_callbackExceptionAsyncWrapper",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            wrapper.SetValue(channel, Activator.CreateInstance(wrapper.FieldType));
            channel.CallbackExceptionAsync += (_, _) => throw new InvalidOperationException("handler failed");

            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, _) =>
            {
                started.TrySetResult(true);
                await release.Task;
                throw new InvalidOperationException("consumer failed");
            };
            await channel.BasicConsumeAsync(queue.QueueName, false, consumer);
            await started.Task.WaitAsync(s_timeout);
            while ((await channel.QueueDeclarePassiveAsync(queue.QueueName)).MessageCount > 0)
            {
                await Task.Delay(100);
            }
            await Task.Delay(TimeSpan.FromSeconds(1));
            release.SetResult(true);
            await _logs.WaitForAsync("ConsumerWorkDiscarded", s_timeout);

            FakeLogRecord record = Single("ConsumerWorkDiscarded", LogLevel.Warning);
            Assert.Equal((messages - 1).ToString(), record.Field("DiscardedCount"));
            AssertChannelFields(record, channel);
            Assert.True(_clientEvents.Count("discarding consumer work: Deliver") >= messages - 1);
        }

        [Fact]
        public async Task ASkippedTopologyEntityIsOneError_GH357()
        {
            await using IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
            await using IChannel channel = await connection.CreateChannelAsync();
            QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
            string consumerTag = await channel.BasicConsumeAsync(queue.QueueName, true, "", false, false,
                new Dictionary<string, object> { ["x-priority"] = 1 }, new AsyncEventingBasicConsumer(channel));
            // An argument the client cannot encode is not a connectivity problem, so the consumer is skipped.
            connection.RecoveringConsumerAsync += (_, args) =>
            {
                args.ConsumerArguments!["x-invalid"] = new object();
                return Task.CompletedTask;
            };

            await RecoverAsync(connection);

            FakeLogRecord record = Single("TopologyEntitySkipped", LogLevel.Error);
            Assert.Equal("consumer", record.Field("EntityKind"));
            Assert.Equal(consumerTag, record.Field("EntityName"));
            Assert.Equal(0, _logs.CountOf("TopologyRecoveryFailed"));
            Assert.Equal("1", Single("RecoverySucceeded", LogLevel.Information).Field("SkippedEntityCount"));
            Assert.True(_clientEvents.Count("Topology recovery exception") >= 1);
            Assert.True(_clientEvents.Count("Will not retry recovery because of ") >= 1);
        }

        [Fact]
        public async Task ARetriedTopologyEntityIsOneWarningPerAttempt_GH357()
        {
            string queue = $"log-events-{Guid.NewGuid()}";
            await using IConnection other = await new ConnectionFactory().CreateConnectionAsync();
            await using IChannel otherChannel = await other.CreateChannelAsync();
            try
            {
                await using IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
                await using IChannel channel = await connection.CreateChannelAsync();
                await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
                // Redeclared with other arguments, so that recovery is refused until the queue is deleted.
                await otherChannel.QueueDeleteAsync(queue);
                await otherChannel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                    arguments: new Dictionary<string, object> { ["x-max-length"] = 1 });
                Task recovered = WaitForRecoveryAsync(connection);

                await _util.CloseConnectionAsync(_name);
                await _logs.WaitForAsync("TopologyRecoveryFailed", s_timeout);
                await otherChannel.QueueDeleteAsync(queue);
                await recovered.WaitAsync(s_timeout);

                FakeLogRecord[] retried = Records("TopologyRecoveryFailed");
                Assert.All(retried, r =>
                {
                    Assert.Equal(LogLevel.Warning, r.Level);
                    Assert.Equal("queue", r.Field("EntityKind"));
                    Assert.Equal(queue, r.Field("EntityName"));
                });
                FakeLogRecord[] attempts = Records("RecoveryAttemptFailed");
                Assert.Equal(retried.Length, attempts.Length);
                Assert.All(attempts, r => Assert.Equal(LogLevel.Debug, r.Level));
                Assert.Equal((retried.Length + 1).ToString(),
                    Single("RecoverySucceeded", LogLevel.Information).Field("Attempt"));
                Assert.Equal(0, _logs.CountOf("TopologyEntitySkipped"));
                // A failed attempt drops its connection without that being a close by the application.
                Assert.Equal(0, _logs.CountOf("ConnectionClosed"));
                Assert.True(_clientEvents.Count("Exception when recovering connection.") >= 1);
            }
            finally
            {
                await otherChannel.QueueDeleteAsync(queue);
            }
        }

        [Fact]
        public async Task AttemptsAreCountedPerOutage_GH357()
        {
            var resolver = new SwitchableResolver();
            await using IConnection connection = await CreateFactory().CreateConnectionAsync(resolver, _name);

            resolver.FailuresLeft = 2;
            await RecoverAsync(connection);
            resolver.FailuresLeft = 1;
            await RecoverAsync(connection);

            Assert.Equal(new[] { "1", "2", "3", "1", "2" }, Records("RecoveryStarted").Select(r => r.Field("Attempt")));
            FakeLogRecord[] failed = Records("ConnectionRecoveryFailed");
            Assert.Equal(new[] { "1", "2", "1" }, failed.Select(r => r.Field("Attempt")));
            Assert.All(failed, r =>
            {
                Assert.Equal(LogLevel.Warning, r.Level);
                Assert.Equal("200", r.Field("RetryDelayMs"));
            });
            Assert.Equal(new[] { "3", "2" }, Records("RecoverySucceeded").Select(r => r.Field("Attempt")));
        }

        [Fact]
        public async Task ClosingBetweenAttemptsIsOneRecord_GH357()
        {
            var resolver = new SwitchableResolver();
            ConnectionFactory factory = CreateFactory();
            factory.NetworkRecoveryInterval = TimeSpan.FromSeconds(5);
            await using IConnection connection = await factory.CreateConnectionAsync(resolver, _name);
            resolver.FailuresLeft = int.MaxValue;
            await _util.CloseConnectionAsync(_name);
            await _logs.WaitForAsync("ConnectionRecoveryFailed", s_timeout);

            await connection.CloseAsync();

            Single("RecoveryCancelled", LogLevel.Information);
            Assert.Equal(1, _logs.CountOf("RecoveryStarted"));
            Assert.Equal(1, _logs.CountOf("ConnectionRecoveryFailed"));
            Assert.Equal(0, _logs.CountOf("RecoveryNotStarted"));
            Single("ConnectionClosed", LogLevel.Information);
        }

        [Fact]
        public async Task ClosingDuringAReconnectIsNotAFailedAttempt_GH357()
        {
            // Accepts and never answers, so the close arrives while the reconnect is in progress.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var resolver = new SwitchableResolver();
                await using IConnection connection = await CreateFactory().CreateConnectionAsync(resolver, _name);
                resolver.Replacement = new AmqpTcpEndpoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                await _util.CloseConnectionAsync(_name);
                // Not Task<T>.WaitAsync, which net472 does not have.
                await ((Task)accept).WaitAsync(s_timeout);
                using TcpClient peer = await accept;

                await connection.CloseAsync();

                Single("RecoveryCancelled", LogLevel.Information);
                Assert.Equal(0, _logs.CountOf("ConnectionRecoveryFailed"));
                Assert.Equal(0, _logs.CountOf("RecoveryAttemptFailed"));
                Assert.True(_clientEvents.Count("Connection recovery exception.") >= 1);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task ClosingDuringTopologyRecoveryIsLoggedAtDebug_GH357()
        {
            IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
            await using (connection)
            {
                await using IChannel channel = await connection.CreateChannelAsync();
                QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
                await channel.BasicConsumeAsync(queue.QueueName, true, new AsyncEventingBasicConsumer(channel));
                var closing = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.RecoveringConsumerAsync += (_, _) =>
                {
                    // Not awaited: the close waits for the recovery that runs this handler.
                    closing.TrySetResult(connection.CloseAsync());
                    return Task.CompletedTask;
                };

                await _util.CloseConnectionAsync(_name);
                await ((Task)closing.Task).WaitAsync(s_timeout);
                await await closing.Task;
            }

            Single("TopologyRecoveryAbandoned", LogLevel.Debug);
            Single("RecoveryCancelled", LogLevel.Information);
            Single("ConnectionClosed", LogLevel.Information);
            Assert.Equal(0, _logs.CountOf("TopologyRecoveryFailed"));
            Assert.Equal(0, _logs.CountOf("TopologyEntitySkipped"));
            Assert.Equal(0, _logs.CountOf("RecoveryAttemptFailed"));
        }

        [Fact]
        public async Task ConnectionNumbersTellConnectionsWithOneNameApart_GH357()
        {
            await using IConnection first = await CreateFactory().CreateConnectionAsync(_name);
            await using IConnection second = await CreateFactory().CreateConnectionAsync(_name);
            ConnectionFactory failing = CreateFactory();
            // Nothing listens on port 1.
            failing.Port = 1;
            await Assert.ThrowsAsync<BrokerUnreachableException>(() => failing.CreateConnectionAsync(_name));

            object[] established = Records("ConnectionEstablished").Select(r => r.Field("ConnectionNumber")).ToArray();
            object failed = Single("rabbitmq.client.connection.exception", LogLevel.Warning).Field("ConnectionNumber");
            Assert.Equal(3, established.Append(failed).Distinct().Count());
            Assert.Equal(failed, Single("ConnectionAttemptFailed", LogLevel.Debug).Field("ConnectionNumber"));
            Assert.Equal(0, _logs.CountOf("ConnectionClosed"));
        }

        [Theory]
        [InlineData(true, "Close")]
        [InlineData(true, "Abort")]
        [InlineData(true, "Dispose")]
        [InlineData(false, "Close")]
        [InlineData(false, "Abort")]
        [InlineData(false, "Dispose")]
        public async Task ACloseByTheApplicationIsOneRecord_GH357(bool automaticRecovery, string how)
        {
            ConnectionFactory factory = CreateFactory();
            factory.AutomaticRecoveryEnabled = automaticRecovery;
            IConnection connection = await factory.CreateConnectionAsync(_name);
            await using (connection)
            {
                if (how == "Close")
                {
                    await connection.CloseAsync();
                }
                else if (how == "Abort")
                {
                    await connection.AbortAsync();
                }
            }

            FakeLogRecord closed = Single("ConnectionClosed", LogLevel.Information);
            Assert.Equal(Records("ConnectionEstablished")[0].Field("ConnectionNumber"), closed.Field("ConnectionNumber"));
            Assert.InRange(long.Parse((string)closed.Field("DurationMs")), 0, (long)s_timeout.TotalMilliseconds);
        }

        [Fact]
        public async Task ACloseByTheBrokerIsNotACloseByTheApplication_GH357()
        {
            ConnectionFactory factory = CreateFactory();
            factory.AutomaticRecoveryEnabled = false;
            await using (IConnection connection = await factory.CreateConnectionAsync(_name))
            {
                await _util.CloseConnectionAsync(_name);
                await _logs.WaitForAsync("ConnectionClosedByBroker", s_timeout);
            }

            Assert.Equal(0, _logs.CountOf("ConnectionClosed"));
        }

        [Fact]
        public async Task RecoveryKeepsTheConnectionNumber_GH357()
        {
            IConnection connection = await CreateFactory().CreateConnectionAsync(_name);
            await using (connection)
            {
                await RecoverAsync(connection);
                Assert.Equal(0, _logs.CountOf("ConnectionClosed"));
            }

            object number = Single("ConnectionEstablished", LogLevel.Information).Field("ConnectionNumber");
            Assert.Equal(number, Single("ConnectionReestablished", LogLevel.Information).Field("ConnectionNumber"));
            Assert.Equal(number, Single("RecoverySucceeded", LogLevel.Information).Field("ConnectionNumber"));
            Assert.Equal(number, Single("ConnectionClosed", LogLevel.Information).Field("ConnectionNumber"));
        }

        private ConnectionFactory CreateFactory() => new ConnectionFactory
        {
            LoggerFactory = _loggerFactory,
            NetworkRecoveryInterval = TimeSpan.FromMilliseconds(200)
        };

        private static Task WaitForRecoveryAsync(IConnection connection)
        {
            var recovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.RecoverySucceededAsync += (_, _) =>
            {
                recovered.TrySetResult(true);
                return Task.CompletedTask;
            };
            return recovered.Task;
        }

        private async Task RecoverAsync(IConnection connection)
        {
            Task recovered = WaitForRecoveryAsync(connection);
            await _util.CloseConnectionAsync(_name);
            await recovered.WaitAsync(s_timeout);
        }

        private FakeLogRecord[] Records(string eventName) =>
            _logs.GetSnapshot().Where(r => r.Id.Name == eventName).ToArray();

        private FakeLogRecord Single(string eventName, LogLevel level)
        {
            FakeLogRecord record = Assert.Single(Records(eventName));
            Assert.Equal(level, record.Level);
            Assert.Equal(_name, record.Field("ClientProvidedName"));
            record.AssertCategoryMatchesId();
            return record;
        }

        private static void AssertChannelFields(FakeLogRecord record, IChannel channel) =>
            Assert.Equal(channel.ChannelNumber.ToString(), record.Field("ChannelNumber"));

        private sealed class SwitchableResolver : IEndpointResolver
        {
            public int FailuresLeft { get; set; }

            public AmqpTcpEndpoint Replacement { get; set; }

            public IEnumerable<AmqpTcpEndpoint> All()
            {
                if (FailuresLeft > 0)
                {
                    FailuresLeft--;
                    // Nothing listens on port 1.
                    return new[] { new AmqpTcpEndpoint("127.0.0.1", 1) };
                }

                return new[] { Replacement ?? new AmqpTcpEndpoint() };
            }
        }

        // The event source is process wide, so other tests' events show up here too.
        private sealed class ClientEvents : EventListener
        {
            private readonly ConcurrentQueue<string> _messages = new ConcurrentQueue<string>();

            public ClientEvents() => EnableEvents(RabbitMqClientEventSource.Log, EventLevel.LogAlways);

            public int Count(string prefix) => _messages.Count(m => m.StartsWith(prefix, StringComparison.Ordinal));

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.Payload is { Count: > 0 } payload && payload[0] is string message)
                {
                    _messages?.Enqueue(message);
                }
            }
        }
    }
}
