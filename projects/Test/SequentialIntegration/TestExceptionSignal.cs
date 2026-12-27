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
using System.Text;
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
        [InlineData("SpanEvent")]
        [InlineData("Log")]
        [InlineData("SpanEventAndLog")]
        public async Task EveryFailingOperationFollowsTheExceptionSignal(string signalName)
        {
            var signal = (ExceptionSignal)Enum.Parse(typeof(ExceptionSignal), signalName);
            var stopped = new ConcurrentQueue<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name.StartsWith("RabbitMQ.Client.", StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = stopped.Enqueue
            };
            ActivitySource.AddActivityListener(listener);
            var records = new ConcurrentQueue<(string Name, Activity Activity)>();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(new FakeLogCollector(), eventId =>
            {
                if (IsSpanRecord(eventId.Name))
                {
                    records.Enqueue((eventId.Name, Activity.Current));
                }
            });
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

            Activity[] failed = stopped.Where(a => a.Status == ActivityStatusCode.Error).ToArray();
            foreach (string name in new[] { "tcp connection attempt", "connection attempt", "deliver", "publish" })
            {
                Assert.Contains(failed, a => a.OperationName.StartsWith(name, StringComparison.Ordinal)
                    || (string)a.GetTagItem("messaging.operation.name") == name);
            }

            foreach (Activity activity in failed)
            {
                _output.WriteLine($"{activity.OperationName}: {activity.Events.Count()} events");
                Assert.NotNull(activity.GetTagItem("error.type"));
                Assert.Equal(signal == ExceptionSignal.Log ? 0 : 1, activity.Events.Count(e => e.Name == "exception"));
                if (signal != ExceptionSignal.SpanEvent)
                {
                    // Written with the failing span current, and only once.
                    Assert.Single(records, r => ReferenceEquals(r.Activity, activity));
                }
            }

            if (signal == ExceptionSignal.SpanEvent)
            {
                // Only the recovery record, which exists without the opt-in.
                (string Name, Activity Activity) record = Assert.Single(records);
                Assert.Equal("ConnectionRecoveryFailed", record.Name);
            }
            else
            {
                Assert.Equal(failed.Length, records.Count);
                Assert.Contains(records, r => r.Name == "messaging.send.exception");
                Assert.Contains(records, r => r.Name == "messaging.process.exception");
                Assert.Contains(records, r => r.Name == "rabbitmq.client.connection.exception");
                Assert.Single(records, r => r.Name == "ConnectionRecoveryFailed");
            }
        }

        private static bool IsSpanRecord(string eventName) =>
            eventName.EndsWith(".exception", StringComparison.Ordinal)
            || eventName == "ConnectionRecoveryFailed";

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

            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await channel.BasicPublishAsync(Guid.NewGuid().ToString(), "key", Encoding.UTF8.GetBytes("message")));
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
