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
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Impl;
using RabbitMQ.Client.Logging;
using Xunit;
using Xunit.Abstractions;
using QueueDeclareOk = RabbitMQ.Client.QueueDeclareOk;

namespace Test.SequentialIntegration
{
    public class TestConnectionRecovery : SequentialIntegrationFixture
    {
        private readonly string _queueName;

        public TestConnectionRecovery(ITestOutputHelper output) : base(output)
        {
            _queueName = $"{nameof(TestConnectionRecovery)}-{Guid.NewGuid()}";
        }

        protected override void DisposeAssertions()
        {
            /*
             * Note: don't do anything since these tests can cause callback
             * exceptions during recovery, due to recovery taking longer than
             * the recovery interval. There may be connection exceptions that happen
             * that are OK.
             */
        }

        public override async Task DisposeAsync()
        {
            ConnectionFactory cf = CreateConnectionFactory();
            cf.ClientProvidedName += "-TearDown";
            await using (IConnection conn = await cf.CreateConnectionAsync())
            {
                await using (IChannel ch = await conn.CreateChannelAsync())
                {
                    await ch.QueueDeleteAsync(_queueName);
                    await ch.CloseAsync();
                }
                await conn.CloseAsync();
            }

            await base.DisposeAsync();
        }

        [Fact]
        public async Task TestBasicChannelRecoveryOnServerRestart()
        {
            Assert.True(_channel.IsOpen);
            await RestartServerAndWaitForRecoveryAsync();
            Assert.True(_channel.IsOpen);
        }

        // https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1086
        [Fact]
        public async Task TestChannelAfterDispose_GH1086()
        {
            TaskCompletionSource<bool> sawChannelShutdownTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task _channel_ChannelShutdownAsync(object sender, ShutdownEventArgs e)
            {
                sawChannelShutdownTcs.TrySetResult(true);
                return Task.CompletedTask;
            }

            _channel.ChannelShutdownAsync += _channel_ChannelShutdownAsync;

            Assert.True(_channel.IsOpen);

            string queueName = GenerateQueueName();
            RabbitMQ.Client.QueueDeclareOk queueDeclareOk = await _channel.QueueDeclareAsync(queue: queueName, exclusive: true, autoDelete: false);
            Assert.Equal(queueName, queueDeclareOk.QueueName);

            byte[] body = GetRandomBody(64);

            await RestartServerAndWaitForRecoveryAsync();

            Task publishTask = Task.Run(async () =>
            {
                while (false == sawChannelShutdownTcs.Task.IsCompleted)
                {
                    try
                    {
                        await _channel.BasicPublishAsync(exchange: "", routingKey: queueName, body: body, mandatory: true);
                        await Task.Delay(TimeSpan.FromSeconds(1));
                    }
                    catch (Exception ex)
                    {
                        _output.WriteLine($"{_testDisplayName} caught exception: {ex}");
                        break;
                    }
                }
            });

            await Task.WhenAny(sawChannelShutdownTcs.Task, publishTask);

            bool sawChannelShutdown = await sawChannelShutdownTcs.Task;
            Assert.True(sawChannelShutdown);

            // This is false because the channel has been recovered
            Assert.False(_channel.IsClosed);

            await _channel.CloseAsync();
            await _channel.DisposeAsync();
            Assert.True(_channel.IsClosed);
            _channel = null;

            await publishTask;
        }

        [Fact]
        public async Task TestBlockedListenersRecovery()
        {
            try
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _conn.ConnectionBlockedAsync += (c, reason) =>
                {
                    tcs.SetResult(true);
                    return Task.CompletedTask;
                };
                await CloseAndWaitForRecoveryAsync();
                await CloseAndWaitForRecoveryAsync();
                await BlockAndPublishAsync();
                await WaitAsync(tcs, "connection blocked");
            }
            finally
            {
                // NOTE: must unblock so that close succeeds on test tear-down
                await UnblockAsync();
            }
        }

        [Fact]
        public Task TestClientNamedQueueRecoveryOnServerRestart()
        {
            string s = "dotnet-client.test.recovery.q1";
            return WithTemporaryExclusiveQueueAsync(_channel, async (m, q) =>
            {
                await RestartServerAndWaitForRecoveryAsync();
                await AssertQueueRecoveryAsync(m, q, true);
                await _channel.QueueDeleteAsync(q);
            }, s);
        }

        // rabbitmq/rabbitmq-dotnet-client#43
        [Fact]
        public async Task TestClientNamedTransientAutoDeleteQueueAndBindingRecovery()
        {
            string queueName = GenerateQueueName();
            string exchangeName = GenerateExchangeName();
            try
            {
                await _channel.QueueDeleteAsync(queueName);
                await _channel.ExchangeDeleteAsync(exchangeName);

                await _channel.ExchangeDeclareAsync(exchange: exchangeName, type: "fanout");
                await _channel.QueueDeclareAsync(queue: queueName, durable: false, exclusive: true, autoDelete: true, arguments: null);
                await _channel.QueueBindAsync(queue: queueName, exchange: exchangeName, routingKey: "");

                await RestartServerAndWaitForRecoveryAsync();
                Assert.True(_channel.IsOpen);

                QueueDeclareOk ok0 = await _channel.QueueDeclarePassiveAsync(queue: queueName);
                Assert.Equal(queueName, ok0.QueueName);
                await _channel.QueuePurgeAsync(queueName);
                await _channel.ExchangeDeclarePassiveAsync(exchange: exchangeName);
                await _channel.BasicPublishAsync(exchange: exchangeName, routingKey: "", body: _encoding.GetBytes("msg"));

                QueueDeclareOk ok1 = await _channel.QueueDeclarePassiveAsync(queue: queueName);
                Assert.Equal(1u, ok1.MessageCount);
            }
            finally
            {
                await _channel.QueueDeleteAsync(queueName);
                await _channel.ExchangeDeleteAsync(exchangeName);
            }
        }

        // rabbitmq/rabbitmq-dotnet-client#43
        [Fact]
        public async Task TestServerNamedTransientAutoDeleteQueueAndBindingRecovery()
        {
            string x = "tmp-fanout";
            await _channel.ExchangeDeleteAsync(x);
            await _channel.ExchangeDeclareAsync(exchange: x, type: "fanout");
            string q = (await _channel.QueueDeclareAsync(queue: "", durable: false, exclusive: true, autoDelete: true, arguments: null)).QueueName;
            string nameBefore = q;
            string nameAfter = null;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            ((AutorecoveringConnection)_conn).QueueNameChangedAfterRecoveryAsync += (source, ea) =>
            {
                nameBefore = ea.NameBefore;
                nameAfter = ea.NameAfter;
                tcs.SetResult(true);
                return Task.CompletedTask;
            };

            await _channel.QueueBindAsync(queue: nameBefore, exchange: x, routingKey: "");
            await RestartServerAndWaitForRecoveryAsync();

            await WaitAsync(tcs, "queue name change after recovery");
            Assert.True(_channel.IsOpen);
            Assert.NotEqual(nameBefore, nameAfter);

            await _channel.ExchangeDeclareAsync(exchange: x, type: "fanout");
            await _channel.BasicPublishAsync(exchange: x, routingKey: "", body: _encoding.GetBytes("msg"));

            QueueDeclareOk ok = await _channel.QueueDeclarePassiveAsync(nameAfter);
            Assert.Equal(1u, ok.MessageCount);
            await _channel.QueueDeleteAsync(q);
            await _channel.ExchangeDeleteAsync(x);
        }

        [Fact]
        public async Task TestShutdownEventHandlersRecoveryOnConnectionAfterDelayedServerRestart()
        {
            int counter = 0;
            _conn.ConnectionShutdownAsync += (c, args) =>
            {
                Interlocked.Increment(ref counter);
                return Task.CompletedTask;
            };
            TaskCompletionSource<bool> shutdownLatch = PrepareForShutdown(_conn);
            TaskCompletionSource<bool> recoveryLatch = PrepareForRecovery((AutorecoveringConnection)_conn);

            Assert.True(_conn.IsOpen);

            try
            {
                await StopRabbitMqAsync();
                await Task.Delay(TimeSpan.FromSeconds(7));
            }
            finally
            {
                await StartRabbitMqAsync();
            }

            await WaitAsync(shutdownLatch, WaitSpan, "connection shutdown");
            await WaitAsync(recoveryLatch, WaitSpan, "connection recovery");

            Assert.True(_conn.IsOpen);
            Assert.True(counter >= 1);
        }

        [Fact]
        public async Task TestShutdownEventHandlersRecoveryOnConnectionAfterTwoDelayedServerRestarts_GH1623()
        {
            const int restartCount = 2;
            int counter = 0;
            TimeSpan delaySpan = TimeSpan.FromSeconds(_connFactory.NetworkRecoveryInterval.TotalSeconds * 2);

            AutorecoveringConnection aconn = (AutorecoveringConnection)_conn;

            aconn.ConnectionRecoveryErrorAsync += (c, args) =>
            {
                // Uncomment for debugging
                // _output.WriteLine("[INFO] ConnectionRecoveryError: {0}", args.Exception);
                return Task.CompletedTask;
            };

            aconn.ConnectionShutdownAsync += (c, args) =>
            {
                Interlocked.Increment(ref counter);
                return Task.CompletedTask;
            };

            Assert.True(_conn.IsOpen);

            TaskCompletionSource<bool> recoveryLatch = null;

            for (int i = 0; i < restartCount; i++)
            {
                if (i == (restartCount - 1))
                {
                    recoveryLatch = PrepareForRecovery(aconn);
                }

                try
                {
                    await StopRabbitMqAsync();
                    await Task.Delay(delaySpan);
                }
                finally
                {
                    await StartRabbitMqAsync();
                    // Ensure recovery has a chance to connect!
                    await Task.Delay(delaySpan);
                }
            }

            await WaitAsync(recoveryLatch, WaitSpan, "connection recovery");

            Assert.True(aconn.IsOpen);
            Assert.Equal(restartCount, counter);
        }

        [Fact]
        public async Task TestUnblockedListenersRecovery()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _conn.ConnectionUnblockedAsync += (source, ea) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };
            await CloseAndWaitForRecoveryAsync();
            await CloseAndWaitForRecoveryAsync();
            await BlockAndPublishAsync();
            await UnblockAsync();
            await WaitAsync(tcs, "connection unblocked");
        }

        private const string AbortedRecoveryWarning = "Connection delegate was manually closed. Aborted recovery.";

        [Fact]
        public async Task FailedReconnectDoesNotLogAbortedRecoveryWarning_GH2223()
        {
            using var warnings = new WarningListener();
            var resolver = new SwitchableEndpointResolver();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.NetworkRecoveryInterval = TimeSpan.FromMilliseconds(100);
            // Bounds each attempt if port 1234 drops packets instead of refusing them.
            cf.RequestedConnectionTimeout = TimeSpan.FromSeconds(5);
            AmqpTcpEndpoint reachable = cf.Endpoint;
            resolver.Endpoints = () => new[] { reachable };

            await using (IConnection conn = await cf.CreateConnectionAsync(resolver, cf.ClientProvidedName))
            {
                int failures = 0;
                var twoFailuresTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                conn.ConnectionRecoveryErrorAsync += (_, _) =>
                {
                    if (Interlocked.Increment(ref failures) >= 2)
                    {
                        twoFailuresTcs.TrySetResult(true);
                    }
                    return Task.CompletedTask;
                };

                resolver.Endpoints = () => new[] { new AmqpTcpEndpoint(reachable.HostName, 1234) };
                await CloseConnectionAsync(conn);
                await WaitAsync(twoFailuresTcs, "two failed reconnect attempts");

                // Snapshot before CloseAsync, which may land mid-attempt and log the warning legitimately.
                Assert.DoesNotContain(((AutorecoveringConnection)conn).LogPrefix + AbortedRecoveryWarning, warnings.Messages.ToArray());
                await conn.CloseAsync();
            }
        }

        [Fact]
        public async Task CloseDuringReconnectLogsAbortedRecoveryWarning_GH2223()
        {
            using var warnings = new WarningListener();
            var resolver = new SwitchableEndpointResolver();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.NetworkRecoveryInterval = TimeSpan.FromMilliseconds(100);
            AmqpTcpEndpoint reachable = cf.Endpoint;
            resolver.Endpoints = () => new[] { reachable };

            await using (IConnection conn = await cf.CreateConnectionAsync(resolver, cf.ClientProvidedName))
            {
                var reconnectingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                IEnumerable<AmqpTcpEndpoint> Gated()
                {
                    reconnectingTcs.TrySetResult(true);
                    release.Wait(WaitSpan);
                    yield return reachable;
                }
                resolver.Endpoints = Gated;

                await CloseConnectionAsync(conn);
                await WaitAsync(reconnectingTcs, "reconnect attempt started");

                // CloseAsync cancels the recovery token before its first await.
                Task closeTask = conn.CloseAsync();
                release.Set();
                await closeTask;

                Assert.Contains(((AutorecoveringConnection)conn).LogPrefix + AbortedRecoveryWarning, warnings.Messages.ToArray());
            }
        }

        private sealed class SwitchableEndpointResolver : IEndpointResolver
        {
            public volatile Func<IEnumerable<AmqpTcpEndpoint>> Endpoints;

            public IEnumerable<AmqpTcpEndpoint> All() => Endpoints();
        }

        private sealed class WarningListener : EventListener
        {
            public readonly ConcurrentQueue<string> Messages = new();

            public WarningListener() => EnableEvents(RabbitMqClientEventSource.Log, EventLevel.Warning);

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.Level == EventLevel.Warning && eventData.Payload?.Count > 0
                    && eventData.Payload[0] is string message)
                {
                    Messages.Enqueue(message);
                }
            }
        }
    }
}
