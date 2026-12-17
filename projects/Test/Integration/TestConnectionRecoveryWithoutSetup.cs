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
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Impl;
using Xunit;
using Xunit.Abstractions;

namespace Test.Integration
{
    public class TestConnectionRecoveryWithoutSetup : TestConnectionRecoveryBase
    {
        public TestConnectionRecoveryWithoutSetup(ITestOutputHelper output) : base(output)
        {
        }

        public override Task InitializeAsync()
        {
            // NB: nothing to do here since each test creates its own factory,
            // connections and channels
            Assert.Null(_connFactory);
            Assert.Null(_conn);
            Assert.Null(_channel);
            return Task.CompletedTask;
        }

        [Fact]
        public async Task TestBasicConnectionRecoveryWithHostnameList()
        {
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync(new List<string> { "127.0.0.1", "localhost" });
            Assert.True(c.IsOpen);
            await CloseAndWaitForRecoveryAsync(c);
            Assert.True(c.IsOpen);
            await c.CloseAsync();
        }

        [Fact]
        public async Task TestBasicConnectionRecoveryWithHostnameListAndUnreachableHosts()
        {
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync(new List<string> { "191.72.44.22", "127.0.0.1", "localhost" });
            Assert.True(c.IsOpen);
            await CloseAndWaitForRecoveryAsync(c);
            Assert.True(c.IsOpen);
            await c.CloseAsync();
        }

        [Fact]
        public async Task TestBasicConnectionRecoveryWithEndpointList()
        {
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync(
                new List<AmqpTcpEndpoint>
                {
                    new AmqpTcpEndpoint("127.0.0.1"),
                    new AmqpTcpEndpoint("localhost")
                });
            Assert.True(c.IsOpen);
            await CloseAndWaitForRecoveryAsync(c);
            Assert.True(c.IsOpen);
            await c.CloseAsync();
        }

        [Fact]
        public async Task TestBasicConnectionRecoveryWithEndpointListAndUnreachableHosts()
        {
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync(
                new List<AmqpTcpEndpoint>
                {
                    new AmqpTcpEndpoint("191.72.44.22"),
                    new AmqpTcpEndpoint("127.0.0.1"),
                    new AmqpTcpEndpoint("localhost")
                });
            Assert.True(c.IsOpen);
            await CloseAndWaitForRecoveryAsync(c);
            Assert.True(c.IsOpen);
            await c.CloseAsync();
        }

        [Fact]
        public async Task TestConsumerWorkServiceRecovery()
        {
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync();
            await using (IChannel ch = await c.CreateChannelAsync())
            {
                string q = (await ch.QueueDeclareAsync(GenerateQueueName(),
                    false, true, false)).QueueName;
                var cons = new AsyncEventingBasicConsumer(ch);
                await ch.BasicConsumeAsync(q, true, cons);
                await AssertConsumerCountAsync(ch, q, 1);

                await CloseAndWaitForRecoveryAsync(c);

                Assert.True(ch.IsOpen);
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                cons.ReceivedAsync += (s, args) =>
                {
                    tcs.SetResult(true);
                    return Task.CompletedTask;
                };

                await ch.BasicPublishAsync("", q, _encoding.GetBytes("msg"));
                await WaitAsync(tcs, "received event");

                await ch.QueueDeleteAsync(q);
                await ch.CloseAsync();
            }

            await c.CloseAsync();
        }

        [Fact]
        public async Task TestConsumerRecoveryOnClientNamedQueueWithOneRecovery()
        {
            string q0 = GenerateQueueName();
            // connection #1
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync();
            await using (IChannel ch = await c.CreateChannelAsync())
            {
                string q1 = (await ch.QueueDeclareAsync(q0, false, true, false)).QueueName;
                Assert.Equal(q0, q1);

                var cons = new AsyncEventingBasicConsumer(ch);
                await ch.BasicConsumeAsync(q1, true, cons);
                await AssertConsumerCountAsync(ch, q1, 1);

                bool queueNameChangeAfterRecoveryCalled = false;
                c.QueueNameChangedAfterRecoveryAsync += (source, ea) =>
                {
                    queueNameChangeAfterRecoveryCalled = true;
                    return Task.CompletedTask;
                };

                // connection #2
                await CloseAndWaitForRecoveryAsync(c);
                await AssertConsumerCountAsync(ch, q1, 1);
                Assert.False(queueNameChangeAfterRecoveryCalled);

                // connection #3
                await CloseAndWaitForRecoveryAsync(c);
                await AssertConsumerCountAsync(ch, q1, 1);
                Assert.False(queueNameChangeAfterRecoveryCalled);

                // connection #4
                await CloseAndWaitForRecoveryAsync(c);
                await AssertConsumerCountAsync(ch, q1, 1);
                Assert.False(queueNameChangeAfterRecoveryCalled);

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                cons.ReceivedAsync += (s, args) =>
                {
                    tcs.SetResult(true);
                    return Task.CompletedTask;
                };

                await ch.BasicPublishAsync("", q1, _encoding.GetBytes("msg"));
                await WaitAsync(tcs, "received event");

                await ch.QueueDeleteAsync(q1);
                await ch.CloseAsync();
            }

            await c.CloseAsync();
        }

        [Fact]
        public async Task TestConsumerRecoveryWithServerNamedQueue()
        {
            // https://github.com/rabbitmq/rabbitmq-dotnet-client/issues/1238
            await using AutorecoveringConnection c = await CreateAutorecoveringConnectionAsync();
            await using (IChannel ch = await c.CreateChannelAsync())
            {
                RabbitMQ.Client.QueueDeclareOk queueDeclareResult =
                    await ch.QueueDeclareAsync(queue: string.Empty, durable: false, exclusive: true, autoDelete: true, arguments: null);
                string qname = queueDeclareResult.QueueName;
                Assert.False(string.IsNullOrEmpty(qname));

                var cons = new AsyncEventingBasicConsumer(ch);
                await ch.BasicConsumeAsync(string.Empty, true, cons);
                await AssertConsumerCountAsync(ch, qname, 1);

                bool queueNameBeforeIsEqual = false;
                bool queueNameChangeAfterRecoveryCalled = false;
                string qnameAfterRecovery = null;
                c.QueueNameChangedAfterRecoveryAsync += (source, ea) =>
                {
                    queueNameChangeAfterRecoveryCalled = true;
                    queueNameBeforeIsEqual = qname.Equals(ea.NameBefore);
                    qnameAfterRecovery = ea.NameAfter;
                    return Task.CompletedTask;
                };

                await CloseAndWaitForRecoveryAsync(c);

                await AssertConsumerCountAsync(ch, qnameAfterRecovery, 1);
                Assert.True(queueNameChangeAfterRecoveryCalled);
                Assert.True(queueNameBeforeIsEqual);

                await ch.CloseAsync();
            }

            await c.CloseAsync();
        }

        [Fact]
        public async Task TestCreateChannelOnClosedAutorecoveringConnectionDoesNotHang()
        {
            // we don't want this to recover quickly in this test
            await using AutorecoveringConnection conn = await CreateAutorecoveringConnectionAsync(TimeSpan.FromSeconds(20));
            try
            {
                await conn.CloseAsync();
                await WaitForShutdownAsync(conn);
                Assert.False(conn.IsOpen);
                await conn.CreateChannelAsync();
                Assert.Fail("Expected an exception");
            }
            catch (AlreadyClosedException)
            {
                // expected
            }
            finally
            {
                await conn.CloseAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryConsumerFilter()
        {
            string exchange = GenerateExchangeName();
            string queueWithRecoveredConsumer = GenerateQueueName();
            string queueWithIgnoredConsumer = GenerateQueueName();
            const string binding1 = "recovered.binding.1";
            const string binding2 = "recovered.binding.2";

            var filter = new TopologyRecoveryFilter
            {
                ConsumerFilter = consumer => !consumer.ConsumerTag.Contains("filtered")
            };

            var connectionRecoveryTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryFilterAsync(filter);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                connectionRecoveryTcs.SetResult(true);
                return Task.CompletedTask;
            };
            conn.ConnectionRecoveryErrorAsync += (source, ea) =>
            {
                connectionRecoveryTcs.SetException(ea.Exception);
                return Task.CompletedTask;
            };
            conn.CallbackExceptionAsync += (source, ea) =>
            {
                connectionRecoveryTcs.SetException(ea.Exception);
                return Task.CompletedTask;
            };

            await using (IChannel ch = await conn.CreateChannelAsync(_createChannelOptions))
            {
                await ch.ExchangeDeclareAsync(exchange, "direct");
                await ch.QueueDeclareAsync(queueWithRecoveredConsumer, false, true, false);
                await ch.QueueDeclareAsync(queueWithIgnoredConsumer, false, true, false);
                await ch.QueueBindAsync(queueWithRecoveredConsumer, exchange, binding1);
                await ch.QueueBindAsync(queueWithIgnoredConsumer, exchange, binding2);
                await ch.QueuePurgeAsync(queueWithRecoveredConsumer);
                await ch.QueuePurgeAsync(queueWithIgnoredConsumer);

                var consumerRecoveryTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var consumerToRecover = new AsyncEventingBasicConsumer(ch);
                consumerToRecover.ReceivedAsync += (source, ea) =>
                {
                    consumerRecoveryTcs.SetResult(true);
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queueWithRecoveredConsumer, true, "recovered.consumer", consumerToRecover);

                var ignoredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var consumerToIgnore = new AsyncEventingBasicConsumer(ch);
                consumerToIgnore.ReceivedAsync += (source, ea) =>
                {
                    ignoredTcs.SetResult(true);
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queueWithIgnoredConsumer, true, "filtered.consumer", consumerToIgnore);

                try
                {
                    await CloseAndWaitForRecoveryAsync(conn);
                    await WaitAsync(connectionRecoveryTcs, "recovery succeeded");

                    Assert.True(ch.IsOpen);
                    await ch.BasicPublishAsync(exchange, binding1, _encoding.GetBytes("test message"));
                    await ch.BasicPublishAsync(exchange, binding2, _encoding.GetBytes("test message"));

                    await consumerRecoveryTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(await consumerRecoveryTcs.Task);

                    bool sawTimeout = false;
                    try
                    {
                        await ignoredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException)
                    {
                        sawTimeout = true;
                    }
                    Assert.True(sawTimeout);

                    await ch.BasicConsumeAsync(queueWithIgnoredConsumer, true, "filtered.consumer", consumerToIgnore);

                    await AssertNoConnectionShutdownAsync(conn, ch, () =>
                        Assert.ThrowsAsync<InvalidOperationException>(() =>
                            ch.BasicConsumeAsync(queueWithRecoveredConsumer, true, "recovered.consumer", consumerToRecover)));
                }
                finally
                {
                    await ch.CloseAsync();
                }
            }

            await conn.CloseAsync();
        }

        [Fact]
        public async Task TestRecoveryWithTopologyDisabled()
        {
            string queueName = GenerateQueueName();
            await using AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryDisabledAsync();
            await using (IChannel ch = await conn.CreateChannelAsync())
            {
                try
                {
                    await ch.QueueDeleteAsync(queueName);
                    await ch.QueueDeclareAsync(queue: queueName,
                        durable: false, exclusive: true, autoDelete: false, arguments: null);
                    await ch.QueueDeclareAsync(queue: queueName,
                        passive: true, durable: false, exclusive: true, autoDelete: false, arguments: null);

                    Assert.True(ch.IsOpen);
                    await CloseAndWaitForRecoveryAsync(conn);

                    Assert.True(ch.IsOpen);
                    await ch.QueueDeclareAsync(queue: queueName, passive: true, durable: false, exclusive: true, autoDelete: false, arguments: null);

                    Assert.Fail("Expected an exception");
                }
                catch (OperationInterruptedException)
                {
                    // expected
                }
                finally
                {
                    await ch.CloseAsync();
                }
            }

            await conn.CloseAsync();
        }

        [Fact]
        public async Task ARecoveryAttemptThatFailsBeforeOpeningClosesItsFrameHandler_GH2177()
        {
            // GetStream runs once per frame handler, so this skips sockets whose connect failed.
            var sockets = new ConcurrentQueue<CloseRecordingTcpClient>();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.AutomaticRecoveryEnabled = true;
            cf.NetworkRecoveryInterval = RecoveryInterval;
            var clientProperties = new FailingClientProperties(cf.ClientProperties);
            cf.ClientProperties = clientProperties;
            cf.SocketFactory = family => new CloseRecordingTcpClient(new Socket(family, SocketType.Stream, ProtocolType.Tcp), sockets);

            var recoveryError = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using IConnection conn = await cf.CreateConnectionAsync();
            conn.ConnectionRecoveryErrorAsync += (_, ea) =>
            {
                recoveryError.TrySetResult(ea.Exception is InvalidOperationException);
                return Task.CompletedTask;
            };

            // The recovery attempt's Connection constructor copies these, so it throws after its frame handler is created.
            clientProperties.Fail = true;
            await CloseConnectionAsync(conn);

            Assert.True(await Task.WhenAny(recoveryError.Task, Task.Delay(WaitSpan)) == recoveryError.Task,
                "no recovery attempt failed");
            Assert.True(await recoveryError.Task);
            CloseRecordingTcpClient[] opened = sockets.ToArray();
            Assert.True(opened.Length >= 2);
            Assert.True(opened[1].Closed, "the failed recovery attempt left its socket open");
        }

        private sealed class CloseRecordingTcpClient : TcpClientAdapter
        {
            private readonly ConcurrentQueue<CloseRecordingTcpClient> _frameHandlerSockets;
            private volatile bool _closed;

            public CloseRecordingTcpClient(Socket socket, ConcurrentQueue<CloseRecordingTcpClient> frameHandlerSockets) : base(socket)
            {
                _frameHandlerSockets = frameHandlerSockets;
            }

            public bool Closed => _closed;

            public override NetworkStream GetStream()
            {
                _frameHandlerSockets.Enqueue(this);
                return base.GetStream();
            }

            public override void Close()
            {
                _closed = true;
                base.Close();
            }
        }

        private sealed class FailingClientProperties : IDictionary<string, object>
        {
            private readonly Dictionary<string, object> _inner;

            public FailingClientProperties(IDictionary<string, object> source)
            {
                _inner = new Dictionary<string, object>(source);
            }

            public volatile bool Fail;

            private Dictionary<string, object> Inner =>
                Fail ? throw new InvalidOperationException("client properties unavailable") : _inner;

            public object this[string key] { get => Inner[key]; set => Inner[key] = value; }
            public ICollection<string> Keys => Inner.Keys;
            public ICollection<object> Values => Inner.Values;
            public int Count => Inner.Count;
            public bool IsReadOnly => false;
            public void Add(string key, object value) => Inner.Add(key, value);
            public void Add(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)Inner).Add(item);
            public void Clear() => Inner.Clear();
            public bool Contains(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)Inner).Contains(item);
            public bool ContainsKey(string key) => Inner.ContainsKey(key);
            public void CopyTo(KeyValuePair<string, object>[] array, int arrayIndex) =>
                ((ICollection<KeyValuePair<string, object>>)Inner).CopyTo(array, arrayIndex);
            public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => Inner.GetEnumerator();
            public bool Remove(string key) => Inner.Remove(key);
            public bool Remove(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)Inner).Remove(item);
            public bool TryGetValue(string key, out object value) => Inner.TryGetValue(key, out value);
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
