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
using System.Threading;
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
    public class TestConnectionTopologyRecovery : TestConnectionRecoveryBase
    {
        public TestConnectionTopologyRecovery(ITestOutputHelper output) : base(output)
        {
        }

        [Fact]
        public async Task TestRecoverTopologyOnDisposedChannel()
        {
            string x = GenerateExchangeName();
            string q = GenerateQueueName();
            const string rk = "routing-key";

            await using (IChannel ch = await _conn.CreateChannelAsync())
            {
                await ch.ExchangeDeclareAsync(exchange: x, type: "fanout");
                await ch.QueueDeclareAsync(q, false, true, false);
                await ch.QueueBindAsync(q, x, rk);
                await ch.CloseAsync();
            }

            var cons = new AsyncEventingBasicConsumer(_channel);
            await _channel.BasicConsumeAsync(q, true, cons);
            await AssertConsumerCountAsync(_channel, q, 1);

            await CloseAndWaitForRecoveryAsync();
            await AssertConsumerCountAsync(_channel, q, 1);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cons.ReceivedAsync += (s, args) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };

            await _channel.BasicPublishAsync("", q, _messageBody);
            await WaitAsync(tcs, "received event");

            await _channel.QueueUnbindAsync(q, x, rk);
            await _channel.ExchangeDeleteAsync(x);
            await _channel.QueueDeleteAsync(q);
        }

        [Fact]
        public async Task TestTopologyRecoveryQueueFilter()
        {
            string queueToRecover = GenerateQueueName();
            string queueToIgnore = GenerateQueueName() + "-filtered.queue";

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var filter = new TopologyRecoveryFilter
            {
                QueueFilter = queue => !queue.Name.Contains("filtered")
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryFilterAsync(filter);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };

            IChannel ch = await conn.CreateChannelAsync(_createChannelOptions);

            await ch.QueueDeclareAsync(queueToRecover, true, false, false);
            await ch.QueueDeclareAsync(queueToIgnore, true, false, false);

            await _channel.QueueDeleteAsync(queueToRecover);
            await _channel.QueueDeleteAsync(queueToIgnore);

            await CloseAndWaitForRecoveryAsync(conn);
            await WaitAsync(tcs, "recovery succeeded");

            Assert.True(ch.IsOpen);
            await AssertQueueRecoveryAsync(ch, queueToRecover, false);

            try
            {
                await AssertQueueRecoveryAsync(ch, queueToIgnore, false);
                Assert.Fail("Expected an exception");
            }
            catch (OperationInterruptedException e)
            {
                IntegrationFixture.AssertShutdownError(e.ShutdownReason, 404);
            }
            finally
            {
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryExchangeFilter()
        {
            string exchangeToRecover = GenerateExchangeName();
            string exchangeToIgnore = GenerateExchangeName() + "-filtered.exchange";

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var filter = new TopologyRecoveryFilter
            {
                ExchangeFilter = exchange => exchange.Type == "topic" && !exchange.Name.Contains("filtered")
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryFilterAsync(filter);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };

            IChannel ch = await conn.CreateChannelAsync(_createChannelOptions);

            try
            {
                await ch.ExchangeDeclareAsync(exchangeToRecover, "topic", false, true);
                await ch.ExchangeDeclareAsync(exchangeToIgnore, "direct", false, true);

                await _channel.ExchangeDeleteAsync(exchangeToRecover);
                await _channel.ExchangeDeleteAsync(exchangeToIgnore);

                await CloseAndWaitForRecoveryAsync(conn);
                await WaitAsync(tcs, "recovery succeeded");

                Assert.True(ch.IsOpen);
                await AssertExchangeRecoveryAsync(ch, exchangeToRecover);
                await AssertExchangeRecoveryAsync(ch, exchangeToIgnore);
                Assert.Fail("Expected an exception");
            }
            catch (OperationInterruptedException e)
            {
                AssertShutdownError(e.ShutdownReason, 404);
            }
            finally
            {
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryBindingFilter()
        {
            string exchange = GenerateExchangeName();
            string queueWithRecoveredBinding = GenerateQueueName();
            string queueWithIgnoredBinding = GenerateQueueName();
            const string bindingToRecover = "recovered.binding";
            const string bindingToIgnore = "filtered.binding";

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var filter = new TopologyRecoveryFilter
            {
                BindingFilter = binding => !binding.RoutingKey.Contains("filtered")
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryFilterAsync(filter);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };

            IChannel ch = await conn.CreateChannelAsync();

            try
            {
                await ch.ExchangeDeclareAsync(exchange, "direct");
                await ch.QueueDeclareAsync(queueWithRecoveredBinding, true, false, false);
                await ch.QueueDeclareAsync(queueWithIgnoredBinding, true, false, false);
                await ch.QueueBindAsync(queueWithRecoveredBinding, exchange, bindingToRecover);
                await ch.QueueBindAsync(queueWithIgnoredBinding, exchange, bindingToIgnore);
                await ch.QueuePurgeAsync(queueWithRecoveredBinding);
                await ch.QueuePurgeAsync(queueWithIgnoredBinding);

                await _channel.QueueUnbindAsync(queueWithRecoveredBinding, exchange, bindingToRecover);
                await _channel.QueueUnbindAsync(queueWithIgnoredBinding, exchange, bindingToIgnore);

                await CloseAndWaitForRecoveryAsync(conn);
                await WaitAsync(tcs, "recovery succeeded");

                Assert.True(ch.IsOpen);
                Assert.True(await SendAndConsumeMessageAsync(_conn, queueWithRecoveredBinding, exchange, bindingToRecover));
                PublishException ex = await Assert.ThrowsAnyAsync<PublishException>(() =>
                    SendAndConsumeMessageAsync(_conn, queueWithIgnoredBinding, exchange, bindingToIgnore));
                Assert.Equal((ulong)1, ex.PublishSequenceNumber);
            }
            finally
            {
                await ch.ExchangeDeleteAsync(exchange);
                await ch.QueueDeleteAsync(queueWithRecoveredBinding);
                await ch.QueueDeleteAsync(queueWithIgnoredBinding);
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryDefaultFilterRecoversAllEntities()
        {
            string exchange = GenerateExchangeName();
            string queue1 = GenerateQueueName();
            string queue2 = GenerateQueueName();
            const string binding1 = "recovered.binding";
            const string binding2 = "filtered.binding";

            var connectionRecoveryTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var filter = new TopologyRecoveryFilter();
            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryFilterAsync(filter);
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

            IChannel ch = await conn.CreateChannelAsync(_createChannelOptions);
            try
            {

                await ch.ExchangeDeclareAsync(exchange, "direct");
                await ch.QueueDeclareAsync(queue1, true, false, false);
                await ch.QueueDeclareAsync(queue2, true, false, false);
                await ch.QueueBindAsync(queue1, exchange, binding1);
                await ch.QueueBindAsync(queue2, exchange, binding2);
                await ch.QueuePurgeAsync(queue1);
                await ch.QueuePurgeAsync(queue2);

                var consumerReceivedTcs1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var consumer1 = new AsyncEventingBasicConsumer(ch);
                consumer1.ReceivedAsync += (source, ea) =>
                {
                    consumerReceivedTcs1.SetResult(true);
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queue1, true, "recovered.consumer", consumer1);

                var consumerReceivedTcs2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var consumer2 = new AsyncEventingBasicConsumer(ch);
                consumer2.ReceivedAsync += (source, ea) =>
                {
                    consumerReceivedTcs2.SetResult(true);
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queue2, true, "filtered.consumer", consumer2);

                await _channel.ExchangeDeleteAsync(exchange);
                await _channel.QueueDeleteAsync(queue1);
                await _channel.QueueDeleteAsync(queue2);

                await CloseAndWaitForRecoveryAsync(conn);
                await WaitAsync(connectionRecoveryTcs, "recovery succeeded");

                Assert.True(ch.IsOpen);
                await AssertExchangeRecoveryAsync(ch, exchange);
                await ch.QueueDeclarePassiveAsync(queue1);
                await ch.QueueDeclarePassiveAsync(queue2);

                var pt1 = ch.BasicPublishAsync(exchange, binding1, true, _encoding.GetBytes("test message"));
                var pt2 = ch.BasicPublishAsync(exchange, binding2, true, _encoding.GetBytes("test message"));
                await Task.WhenAll(pt1.AsTask(), pt2.AsTask()).WaitAsync(WaitSpan);

                await Task.WhenAll(consumerReceivedTcs1.Task, consumerReceivedTcs2.Task).WaitAsync(WaitSpan);
                Assert.True(await consumerReceivedTcs1.Task);
                Assert.True(await consumerReceivedTcs2.Task);
            }
            finally
            {
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryQueueExceptionHandler()
        {
            string queueToRecoverWithException = GenerateQueueName() + "-recovery.exception.queue";
            string queueToRecoverSuccessfully = GenerateQueueName() + "-successfully.recovered.queue";

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var changedQueueArguments = new Dictionary<string, object>
            {
                { Headers.XMaxPriority, 20 }
            };

            var exceptionHandler = new TopologyRecoveryExceptionHandler
            {
                QueueRecoveryExceptionCondition = (rq, ex) =>
                {
                    return rq.Name.Contains("exception")
                        && ex is OperationInterruptedException operationInterruptedException
                        && operationInterruptedException.ShutdownReason.ReplyCode == Constants.PreconditionFailed;
                },
                QueueRecoveryExceptionHandlerAsync = async (rq, ex, connection) =>
                {
                    await using IChannel channel = await connection.CreateChannelAsync();
                    await channel.QueueDeclareAsync(rq.Name, true, false, false,
                        noWait: false, arguments: changedQueueArguments);
                    await channel.CloseAsync();
                }
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryExceptionHandlerAsync(exceptionHandler);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };
            IChannel ch = await conn.CreateChannelAsync(_createChannelOptions);

            await ch.QueueDeclareAsync(queueToRecoverWithException, true, false, false);
            await ch.QueueDeclareAsync(queueToRecoverSuccessfully, true, false, false);

            await _channel.QueueDeleteAsync(queueToRecoverSuccessfully);
            await _channel.QueueDeleteAsync(queueToRecoverWithException);
            await _channel.QueueDeclareAsync(queueToRecoverWithException, true, false, false,
                noWait: false, arguments: changedQueueArguments);

            try
            {
                await CloseAndWaitForRecoveryAsync(conn);
                await WaitAsync(tcs, "recovery succeeded");

                Assert.True(ch.IsOpen);
                await AssertQueueRecoveryAsync(ch, queueToRecoverSuccessfully, false);
                await AssertQueueRecoveryAsync(ch, queueToRecoverWithException, false, changedQueueArguments);
            }
            finally
            {
                await _channel.QueueDeleteAsync(queueToRecoverWithException);
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryExchangeExceptionHandler()
        {
            string exchangeToRecoverWithException = GenerateExchangeName() + "-recovery.exception.exchange";
            string exchangeToRecoverSuccessfully = GenerateExchangeName() + "-successfully.recovered.exchange";

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var exceptionHandler = new TopologyRecoveryExceptionHandler
            {
                ExchangeRecoveryExceptionCondition = (re, ex) =>
                {
                    return re.Name.Contains("exception")
                        && ex is OperationInterruptedException operationInterruptedException
                        && operationInterruptedException.ShutdownReason.ReplyCode == Constants.PreconditionFailed;
                },
                ExchangeRecoveryExceptionHandlerAsync = async (re, ex, connection) =>
                {
                    await using IChannel channel = await connection.CreateChannelAsync();
                    await channel.ExchangeDeclareAsync(re.Name, "topic", false, false);
                    await channel.CloseAsync();
                }
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryExceptionHandlerAsync(exceptionHandler);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                tcs.SetResult(true);
                return Task.CompletedTask;
            };

            IChannel ch = await conn.CreateChannelAsync();
            await ch.ExchangeDeclareAsync(exchangeToRecoverWithException, "direct", false, false);
            await ch.ExchangeDeclareAsync(exchangeToRecoverSuccessfully, "direct", false, false);

            await _channel.ExchangeDeleteAsync(exchangeToRecoverSuccessfully);
            await _channel.ExchangeDeleteAsync(exchangeToRecoverWithException);
            await _channel.ExchangeDeclareAsync(exchangeToRecoverWithException, "topic", false, false);

            try
            {
                await CloseAndWaitForRecoveryAsync(conn);
                await WaitAsync(tcs, "recovery succeeded");

                Assert.True(_channel.IsOpen);
                await AssertExchangeRecoveryAsync(_channel, exchangeToRecoverSuccessfully);
                await AssertExchangeRecoveryAsync(_channel, exchangeToRecoverWithException);
            }
            finally
            {
                await _channel.ExchangeDeleteAsync(exchangeToRecoverWithException);

                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task AnExchangeRecoveryHandlerThatRecordsAnExchangeDoesNotAbortRecovery_GH2182()
        {
            string failing = GenerateExchangeName() + "-recovery.exception.exchange";
            string addedByHandler = GenerateExchangeName() + "-added.by.handler";
            string deletedByHandler = GenerateExchangeName() + "-deleted.by.handler";
            string replacedByHandler = GenerateExchangeName() + "-replaced.by.handler";

            var succeeded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int recoveryErrors = 0;

            var exceptionHandler = new TopologyRecoveryExceptionHandler
            {
                ExchangeRecoveryExceptionCondition = (re, ex) => re.Name == failing,
                // Adding a record invalidated the live enumeration on every target framework.
                ExchangeRecoveryExceptionHandlerAsync = async (re, ex, connection) =>
                {
                    await using IChannel channel = await connection.CreateChannelAsync();
                    await channel.ExchangeDeclareAsync(re.Name, "topic", false, false);
                    await channel.ExchangeDeclareAsync(addedByHandler, "direct", false, false);
                    await channel.ExchangeDeleteAsync(deletedByHandler);
                    await channel.ExchangeDeleteAsync(replacedByHandler);
                    await channel.ExchangeDeclareAsync(replacedByHandler, "topic", false, false);
                    await channel.CloseAsync();
                }
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryExceptionHandlerAsync(exceptionHandler);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                succeeded.TrySetResult(true);
                return Task.CompletedTask;
            };
            conn.ConnectionRecoveryErrorAsync += (source, ea) =>
            {
                Interlocked.Increment(ref recoveryErrors);
                return Task.CompletedTask;
            };

            IChannel ch = await conn.CreateChannelAsync();
            await ch.ExchangeDeclareAsync(failing, "direct", false, false);
            await ch.ExchangeDeclareAsync(deletedByHandler, "direct", false, false);
            await ch.ExchangeDeclareAsync(replacedByHandler, "direct", false, false);
            await _channel.ExchangeDeleteAsync(failing);
            await _channel.ExchangeDeclareAsync(failing, "topic", false, false);

            try
            {
                await CloseAndWaitForRecoveryAsync(conn);
                await WaitAsync(succeeded, "recovery succeeded");

                Assert.Equal(0, Volatile.Read(ref recoveryErrors));
                await AssertExchangeRecoveryAsync(_channel, addedByHandler);
                // Recovery declares the replaced record; the stale direct one would have failed against topic.
                await _channel.ExchangeDeclareAsync(replacedByHandler, "topic", false, false);
                // Recovery must skip an entry the handler removed rather than declare it again.
                await using IChannel probe = await _conn.CreateChannelAsync();
                await Assert.ThrowsAsync<OperationInterruptedException>(() => probe.ExchangeDeclarePassiveAsync(deletedByHandler));
            }
            finally
            {
                await _channel.ExchangeDeleteAsync(failing);
                await _channel.ExchangeDeleteAsync(addedByHandler);
                await _channel.ExchangeDeleteAsync(deletedByHandler);
                await _channel.ExchangeDeleteAsync(replacedByHandler);
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestTopologyRecoveryBindingExceptionHandler()
        {
            string exchange = GenerateExchangeName();
            string queueWithExceptionBinding = GenerateQueueName();
            const string bindingToRecoverWithException = "recovery.exception.binding";

            var connectionRecoveryTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var exceptionHandler = new TopologyRecoveryExceptionHandler
            {
                BindingRecoveryExceptionCondition = (b, ex) =>
                {
                    return b.RoutingKey.Contains("exception")
                        && ex is OperationInterruptedException operationInterruptedException
                        && operationInterruptedException.ShutdownReason.ReplyCode == Constants.NotFound;
                },
                BindingRecoveryExceptionHandlerAsync = async (b, ex, connection) =>
                {
                    await using IChannel channel = await connection.CreateChannelAsync();
                    await channel.QueueDeclareAsync(queueWithExceptionBinding, true, false, false);
                    await channel.QueueBindAsync(queueWithExceptionBinding, exchange, bindingToRecoverWithException);
                    await channel.CloseAsync();
                }
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryExceptionHandlerAsync(exceptionHandler);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                connectionRecoveryTcs.SetResult(true);
                return Task.CompletedTask;
            };
            IChannel ch = await conn.CreateChannelAsync();

            const string queueWithRecoveredBinding = "successfully.recovered.queue";
            const string bindingToRecoverSuccessfully = "successfully.recovered.binding";

            await _channel.QueueDeclareAsync(queueWithExceptionBinding, true, false, false);

            await ch.ExchangeDeclareAsync(exchange, "direct");
            await ch.QueueDeclareAsync(queueWithRecoveredBinding, true, false, false);
            await ch.QueueBindAsync(queueWithRecoveredBinding, exchange, bindingToRecoverSuccessfully);
            await ch.QueueBindAsync(queueWithExceptionBinding, exchange, bindingToRecoverWithException);
            await ch.QueuePurgeAsync(queueWithRecoveredBinding);
            await ch.QueuePurgeAsync(queueWithExceptionBinding);

            await _channel.QueueUnbindAsync(queueWithRecoveredBinding, exchange, bindingToRecoverSuccessfully);
            await _channel.QueueUnbindAsync(queueWithExceptionBinding, exchange, bindingToRecoverWithException);
            await _channel.QueueDeleteAsync(queueWithExceptionBinding);

            await CloseAndWaitForRecoveryAsync(conn);
            await WaitAsync(connectionRecoveryTcs, "recovery succeeded");

            Assert.True(ch.IsOpen);
            Assert.True(await SendAndConsumeMessageAsync(conn, queueWithRecoveredBinding, exchange, bindingToRecoverSuccessfully));
            Assert.True(await SendAndConsumeMessageAsync(conn, queueWithExceptionBinding, exchange, bindingToRecoverWithException));

            await ch.CloseAsync();
            await conn.CloseAsync();
            await ch.DisposeAsync();
            await conn.DisposeAsync();
        }

        [Fact]
        public async Task TestTopologyRecoveryConsumerExceptionHandler()
        {
            string queueWithExceptionConsumer = GenerateQueueName() + "-recovery.exception.queue";

            var connectionRecoveryTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var exceptionHandler = new TopologyRecoveryExceptionHandler
            {
                ConsumerRecoveryExceptionCondition = (c, ex) =>
                {
                    return c.ConsumerTag.Contains("exception")
                        && ex is OperationInterruptedException operationInterruptedException
                        && operationInterruptedException.ShutdownReason.ReplyCode == Constants.NotFound;
                },
                ConsumerRecoveryExceptionHandlerAsync = async (c, ex, connection) =>
                {
                    await using IChannel channel = await connection.CreateChannelAsync();
                    await channel.QueueDeclareAsync(queueWithExceptionConsumer, true, false, false);
                    await channel.CloseAsync();

                    // So topology recovery runs again. This time he missing queue should exist, making
                    // it possible to recover the consumer successfully.
                    throw ex;
                }
            };

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionWithTopologyRecoveryExceptionHandlerAsync(exceptionHandler);
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                connectionRecoveryTcs.SetResult(true);
                return Task.CompletedTask;
            };
            IChannel ch = await conn.CreateChannelAsync();
            try
            {
                // Note: no need to enable publisher confirmations as they are
                // automatically enabled for channels

                await _channel.QueueDeclareAsync(queueWithExceptionConsumer, true, false, false);
                await _channel.QueuePurgeAsync(queueWithExceptionConsumer);

                var recoveredConsumerReceivedTcs = new ManualResetEventSlim(false);
                var consumerToRecover = new AsyncEventingBasicConsumer(ch);
                consumerToRecover.ReceivedAsync += (source, ea) =>
                {
                    recoveredConsumerReceivedTcs.Set();
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queueWithExceptionConsumer, true, "exception.consumer", consumerToRecover);

                await _channel.QueueDeleteAsync(queueWithExceptionConsumer);

                await CloseAndWaitForShutdownAsync(conn);
                await WaitAsync(connectionRecoveryTcs, TimeSpan.FromSeconds(20), "recovery succeeded");

                Assert.True(ch.IsOpen);

                await ch.BasicPublishAsync("", queueWithExceptionConsumer, _encoding.GetBytes("test message"));

                Assert.True(recoveredConsumerReceivedTcs.Wait(TimeSpan.FromSeconds(5)));

                await AssertNoConnectionShutdownAsync(conn, ch, () =>
                    Assert.ThrowsAsync<InvalidOperationException>(() =>
                        ch.BasicConsumeAsync(queueWithExceptionConsumer, true, "exception.consumer", consumerToRecover)));
            }
            finally
            {
                await ch.CloseAsync();
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
            }
        }

        [Fact]
        public async Task TestConnectionRecoveryErrorIsRaisedWhenTopologyRecoveryFails_GH2014()
        {
            string queueName = GenerateQueueName();
            var conflictingArguments = new Dictionary<string, object>
            {
                { Headers.XMaxPriority, 20 }
            };

            Exception recoveryError = null;
            var errorTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            AutorecoveringConnection conn = await CreateAutorecoveringConnectionAsync();
            conn.ConnectionRecoveryErrorAsync += (source, ea) =>
            {
                // A transient reconnect failure raises this too; wait for the topology one.
                if (ea.Exception is TopologyRecoveryException)
                {
                    Interlocked.CompareExchange(ref recoveryError, ea.Exception, null);
                    errorTcs.TrySetResult(true);
                }
                return Task.CompletedTask;
            };
            conn.RecoverySucceededAsync += (source, ea) =>
            {
                recoveredTcs.TrySetResult(true);
                return Task.CompletedTask;
            };

            IChannel ch = await conn.CreateChannelAsync(_createChannelOptions);
            try
            {
                await ch.QueueDeclareAsync(queueName, true, false, false);

                // Recovery's re-declare now fails with 406, which fails the attempt and retries it.
                await _channel.QueueDeleteAsync(queueName);
                await _channel.QueueDeclareAsync(queueName, true, false, false,
                    noWait: false, arguments: conflictingArguments);

                await CloseConnectionAsync(conn);

                await WaitAsync(errorTcs, "ConnectionRecoveryErrorAsync for the failed queue recovery");
                Assert.Contains(queueName, recoveryError.Message);

                await _channel.QueueDeleteAsync(queueName);
                await WaitAsync(recoveredTcs, "recovery succeeded after the conflict was removed");
            }
            finally
            {
                // Stop recovery first, or an attempt in flight can re-create the queue after the delete.
                await conn.CloseAsync();
                await ch.DisposeAsync();
                await conn.DisposeAsync();
                await _channel.QueueDeleteAsync(queueName);
            }
        }
    }
}
