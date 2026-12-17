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
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Impl;
using Xunit;
using Xunit.Abstractions;

namespace Test.SequentialIntegration
{
    public class TestTracingDefects : SequentialIntegrationFixture
    {
        public TestTracingDefects(ITestOutputHelper output) : base(output)
        {
        }

        [Fact]
        public async Task ADeliverySpanIsNotAChildOfTheSpanThatCreatedTheChannel_GH2154()
        {
            using var appSource = new ActivitySource("Test.GH2154");
            using var appRecorder = new ActivityRecorder(appSource.Name, "create channel") { VerifyParent = false };
            using var deliverRecorder = new ActivityRecorder(RabbitMQActivitySource.SubscriberSourceName, "deliver")
            { VerifyParent = false };
            string queueName = GenerateQueueName();

            ConnectionFactory cf = CreateConnectionFactory();
            cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false };
            await using IConnection conn = await cf.CreateConnectionAsync();
            IChannel ch;
            using (Activity creating = appSource.StartActivity("create channel"))
            {
                Assert.NotNull(creating);
                ch = await conn.CreateChannelAsync();
            }

            await using (ch)
            {
                await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);
                var consumer = new AsyncEventingBasicConsumer(ch);
                var receivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                consumer.ReceivedAsync += (_, _) =>
                {
                    receivedTcs.TrySetResult(true);
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer);
                // The publisher source has no listener here, so the message carries no trace context.
                await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("hi"));
                await receivedTcs.Task.WaitAsync(WaitSpan);
                Assert.True(await receivedTcs.Task);
            }

            Activity deliver = deliverRecorder.VerifyActivityRecordedOnce();
            Assert.Null(deliver.ParentId);
        }

        [Fact]
        public async Task AThrowingPropagatorDoesNotStopADeliveryOrAFetch_GH2154()
        {
            using var deliverRecorder = new ActivityRecorder(RabbitMQActivitySource.SubscriberSourceName, "deliver")
            { VerifyParent = false };
            string queueName = GenerateQueueName();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false, Propagator = new ThrowingPropagator() };
            await using IConnection conn = await cf.CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync();
            await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);

            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("fetched"));
            BasicGetResult fetched = await ch.BasicGetAsync(queueName, autoAck: true);
            Assert.NotNull(fetched);

            var consumer = new AsyncEventingBasicConsumer(ch);
            var receivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            consumer.ReceivedAsync += (_, _) =>
            {
                receivedTcs.TrySetResult(true);
                return Task.CompletedTask;
            };
            await ch.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer);
            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("delivered"));
            await receivedTcs.Task.WaitAsync(WaitSpan);
            Assert.True(await receivedTcs.Task);
            // The deliver span stops after the callback returns; closing waits for the dispatcher.
            await ch.CloseAsync();
            deliverRecorder.VerifyActivityRecordedOnce();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnExtractedParentIsRemote_GH2154(bool connectionPropagator)
        {
            using var scope = new TracingConfigurationScope();
            PinDefaultProcessWideOptions();
            using var publishRecorder = new ActivityRecorder(RabbitMQActivitySource.PublisherSourceName, "publish")
            { VerifyParent = false };
            using var deliverRecorder = new ActivityRecorder(RabbitMQActivitySource.SubscriberSourceName, "deliver")
            { VerifyParent = false };
            string queueName = GenerateQueueName();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.TracingOptions = new ConnectionTracingOptions
            {
                UseRoutingKeyAsOperationName = false,
                UsePublisherAsParent = true,
                Propagator = connectionPropagator ? DistributedContextPropagator.CreateDefaultPropagator() : null,
            };
            await using IConnection conn = await cf.CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync();
            await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);
            var consumer = new AsyncEventingBasicConsumer(ch);
            var receivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            consumer.ReceivedAsync += (_, _) =>
            {
                receivedTcs.TrySetResult(true);
                return Task.CompletedTask;
            };
            await ch.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer);
            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("hi"));
            await receivedTcs.Task.WaitAsync(WaitSpan);
            Assert.True(await receivedTcs.Task);
            await ch.CloseAsync();

            Activity deliver = deliverRecorder.VerifyActivityRecordedOnce();
            Assert.Equal(publishRecorder.VerifyActivityRecordedOnce().SpanId, deliver.ParentSpanId);
            // A context read from a message came from another process; ParentBased samplers depend on this.
            Assert.True(deliver.HasRemoteParent);
            Assert.True(deliver.Links.Single().Context.IsRemote);
        }

        [Fact]
        public async Task TheProcessWidePropagatorSeesADeliveryWithoutTraceHeaders_GH2154()
        {
            using var scope = new TracingConfigurationScope();
            PinDefaultProcessWideOptions();
            DistributedContextPropagator original = DistributedContextPropagator.Current;
            var counting = new CountingPropagator(original);
            DistributedContextPropagator.Current = counting;
            try
            {
                using var deliverRecorder = new ActivityRecorder(RabbitMQActivitySource.SubscriberSourceName, "deliver")
                { VerifyParent = false };
                string queueName = GenerateQueueName();
                ConnectionFactory cf = CreateConnectionFactory();
                cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false };
                await using IConnection conn = await cf.CreateConnectionAsync();
                await using IChannel ch = await conn.CreateChannelAsync();
                await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);
                var consumer = new AsyncEventingBasicConsumer(ch);
                var receivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                consumer.ReceivedAsync += (_, ea) =>
                {
                    receivedTcs.TrySetResult(ea.BasicProperties.Headers is null);
                    return Task.CompletedTask;
                };
                await ch.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer);
                // No publisher listener, so the message has no headers at all.
                await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("hi"));
                await receivedTcs.Task.WaitAsync(WaitSpan);
                Assert.True(await receivedTcs.Task);

                Assert.Equal(1, counting.Extractions);
            }
            finally
            {
                DistributedContextPropagator.Current = original;
            }
        }

        [Fact]
        public async Task AFetchReplacesTheCallersBaggageWithTheMessages_GH2154()
        {
            using var scope = new TracingConfigurationScope();
            PinDefaultProcessWideOptions();
            DistributedContextPropagator original = DistributedContextPropagator.Current;
            DistributedContextPropagator.Current = new OpenTelemetryPropagator();
            try
            {
                using var fetchRecorder = new ActivityRecorder(RabbitMQActivitySource.SubscriberSourceName, "fetch")
                { VerifyParent = false };
                string queueName = GenerateQueueName();
                ConnectionFactory cf = CreateConnectionFactory();
                cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false };
                await using IConnection conn = await cf.CreateConnectionAsync();
                await using IChannel ch = await conn.CreateChannelAsync();
                await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);
                await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("hi"));

                Baggage.SetBaggage("tenant", "acme");
                BasicGetResult fetched = await ch.BasicGetAsync(queueName, autoAck: true);

                // The same rule as AddRabbitMQInstrumentation(): a fetch takes the message's baggage, none here. #2212.
                Assert.NotNull(fetched);
                Assert.Null(fetched.BasicProperties.Headers);
                Assert.Null(Baggage.GetBaggage("tenant"));
                fetchRecorder.VerifyActivityRecordedOnce();
            }
            finally
            {
                Baggage.ClearBaggage();
                DistributedContextPropagator.Current = original;
            }
        }

        [Fact]
        public void AThrowingOpenTelemetryPropagatorLeavesNoBaggage_GH2154()
        {
            TextMapPropagator original = Propagators.DefaultTextMapPropagator;
            Sdk.SetDefaultTextMapPropagator(new ThrowingTextMapPropagator());
            try
            {
                Baggage.SetBaggage("tenant", "alice");
                var carrier = new Dictionary<string, object>();

                Assert.Throws<InvalidOperationException>(() => new OpenTelemetryPropagator().ExtractTraceIdAndState(carrier,
                    (object c, string name, out string value, out IEnumerable<string> values) => { value = null; values = null; },
                    out _, out _));

                Assert.Null(Baggage.GetBaggage("tenant"));
            }
            finally
            {
                Baggage.ClearBaggage();
                Sdk.SetDefaultTextMapPropagator(original);
            }
        }

        [Fact]
        public async Task CreatingAChannelKeepsTheCallersStoppedActivity_GH2154()
        {
            using var appSource = new ActivitySource("Test.GH2154.Stopped");
            using var appRecorder = new ActivityRecorder(appSource.Name, "request") { VerifyParent = false };
            ConnectionFactory cf = CreateConnectionFactory();
            cf.AutomaticRecoveryEnabled = false;
            await using IConnection conn = await cf.CreateConnectionAsync();

            var stopped = new SemaphoreSlim(0);
            Activity request = appSource.StartActivity("request");
            Assert.NotNull(request);
            // The forked flow keeps the span as Activity.Current after the outer flow stops it.
            Task<Activity> forked = Task.Run(async () =>
            {
                await stopped.WaitAsync();
                await using IChannel ch = await conn.CreateChannelAsync();
                return Activity.Current;
            });
            request.Stop();
            stopped.Release();

            // Non-generic WaitAsync: on net472 the generic overload does not exist and the result is lost.
            await forked.WaitAsync(WaitSpan);
            Assert.Same(request, await forked);
        }

#pragma warning disable CS0618 // pins the process-wide extractor that other test classes replace
        private static void PinDefaultProcessWideOptions() => RabbitMQActivitySource.TracingOptions = new RabbitMQTracingOptions();
#pragma warning restore CS0618

        private sealed class ThrowingTextMapPropagator : TextMapPropagator
        {
            public override ISet<string> Fields { get; } = new HashSet<string> { "traceparent" };

            public override PropagationContext Extract<T>(PropagationContext context, T carrier,
                Func<T, string, IEnumerable<string>> getter) => throw new InvalidOperationException("propagator bug");

            public override void Inject<T>(PropagationContext context, T carrier, Action<T, string, string> setter)
            {
            }
        }

        private sealed class ThrowingPropagator : DistributedContextPropagator
        {
            public override IReadOnlyCollection<string> Fields { get; } = new[] { "traceparent" };

            public override void Inject(Activity activity, object carrier, PropagatorSetterCallback setter)
            {
            }

            public override void ExtractTraceIdAndState(object carrier, PropagatorGetterCallback getter,
                out string traceId, out string traceState)
                => throw new InvalidOperationException("propagator bug");

            public override IEnumerable<KeyValuePair<string, string>> ExtractBaggage(object carrier, PropagatorGetterCallback getter)
                => throw new InvalidOperationException("propagator bug");
        }

        private sealed class ThrowingInjectPropagator : DistributedContextPropagator
        {
            private int _injections;

            public int Injections => Volatile.Read(ref _injections);

            public override IReadOnlyCollection<string> Fields { get; } = new[] { "traceparent" };

            public override void Inject(Activity activity, object carrier, PropagatorSetterCallback setter)
            {
                Interlocked.Increment(ref _injections);
                throw new InvalidOperationException("propagator bug");
            }

            public override void ExtractTraceIdAndState(object carrier, PropagatorGetterCallback getter,
                out string traceId, out string traceState)
            {
                traceId = null;
                traceState = null;
            }

            public override IEnumerable<KeyValuePair<string, string>> ExtractBaggage(object carrier, PropagatorGetterCallback getter)
                => null;
        }

        private sealed class CountingPropagator : DistributedContextPropagator
        {
            private readonly DistributedContextPropagator _inner;

            public CountingPropagator(DistributedContextPropagator inner) => _inner = inner;

            public int Extractions { get; private set; }

            public override IReadOnlyCollection<string> Fields => _inner.Fields;

            public override void Inject(Activity activity, object carrier, PropagatorSetterCallback setter)
                => _inner.Inject(activity, carrier, setter);

            public override void ExtractTraceIdAndState(object carrier, PropagatorGetterCallback getter,
                out string traceId, out string traceState)
            {
                Extractions++;
                _inner.ExtractTraceIdAndState(carrier, getter, out traceId, out traceState);
            }

            public override IEnumerable<KeyValuePair<string, string>> ExtractBaggage(object carrier, PropagatorGetterCallback getter)
                => _inner.ExtractBaggage(carrier, getter);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AThrowingActivityStartedDoesNotStopADeliveryOrAFetch_GH2198(bool throwOnSample)
        {
            using ActivityListener throwing = CreateThrowingStartListener(throwOnSample);
            string queueName = GenerateQueueName();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false };
            await using IConnection conn = await cf.CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync();
            await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);

            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("fetched"));
            BasicGetResult fetched = await ch.BasicGetAsync(queueName, autoAck: true);
            Assert.NotNull(fetched);

            var consumer = new AsyncEventingBasicConsumer(ch);
            var receivedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Activity callbackCurrent = null;
            consumer.ReceivedAsync += (_, _) =>
            {
                callbackCurrent = Activity.Current;
                receivedTcs.TrySetResult(true);
                return Task.CompletedTask;
            };
            await ch.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer);
            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("delivered"));
            await receivedTcs.Task.WaitAsync(WaitSpan);
            Assert.True(await receivedTcs.Task);
            // A span left Current by the failed start would parent every later delivery on this loop.
            Assert.Null(callbackCurrent);
            Assert.True(conn.IsOpen);
            Assert.True(ch.IsOpen);
        }

        [Fact]
        public async Task AThrowingActivityStoppedDoesNotReparentLaterDeliveries_GH2198()
        {
            var stoppedOnce = new SemaphoreSlim(0, 1);
            int thrown = 0;
            using var throwing = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.SubscriberSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "deliver" && Interlocked.Exchange(ref thrown, 1) == 0)
                    {
                        stoppedOnce.Release();
                        throw new InvalidOperationException("ActivityStopped bug");
                    }
                },
            };
            ActivitySource.AddActivityListener(throwing);

            string queueName = GenerateQueueName();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false };
            await using IConnection conn = await cf.CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync();
            await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);

            var consumer = new AsyncEventingBasicConsumer(ch);
            var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Activity secondDeliverCurrent = null;
            int count = 0;
            consumer.ReceivedAsync += (_, _) =>
            {
                int n = Interlocked.Increment(ref count);
                if (n == 2)
                {
                    secondDeliverCurrent = Activity.Current;
                    received.TrySetResult(2);
                }

                return Task.CompletedTask;
            };
            await ch.BasicConsumeAsync(queueName, autoAck: true, consumer: consumer);
            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("first"));
            Assert.True(await stoppedOnce.WaitAsync(WaitSpan), "the listener never threw, so this test checks nothing");
            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("second"));
            await received.Task.WaitAsync(WaitSpan);
            Assert.Equal(2, await received.Task);
            Assert.NotNull(secondDeliverCurrent);
            Assert.Equal("deliver", secondDeliverCurrent.OperationName);
            Assert.Null(secondDeliverCurrent.ParentId);
        }

        [Fact]
        public async Task AFailedSpanStartKeepsTheCallersSpanAsParentOfLaterSpans_GH2198()
        {
            using var app = new ActivitySource("Test.GH2198");
            var tcpParents = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.ConnectionSourceName || source.Name == app.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity =>
                {
                    if (activity.OperationName == "connection attempt")
                    {
                        throw new InvalidOperationException("ActivityStarted bug");
                    }

                    if (activity.OperationName == "tcp connection attempt")
                    {
                        lock (tcpParents)
                        {
                            tcpParents.Add(activity.Parent?.OperationName);
                        }
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);

            using (Activity request = app.StartActivity("request"))
            {
                Assert.NotNull(request);
                // The tcp span starts in the same flow as the failed one, so it sees what the failure left Current.
                await using IConnection conn = await CreateConnectionFactory().CreateConnectionAsync();
            }

            Assert.Equal(new[] { "request" }, tcpParents);
        }

        [Fact]
        public async Task AThrowingInjectorDoesNotFailAPublish_GH2199()
        {
            using var publishRecorder = new ActivityRecorder(RabbitMQActivitySource.PublisherSourceName, "publish")
            { VerifyParent = false };
            var propagator = new ThrowingInjectPropagator();
            string queueName = GenerateQueueName();
            ConnectionFactory cf = CreateConnectionFactory();
            cf.TracingOptions = new ConnectionTracingOptions { UseRoutingKeyAsOperationName = false, Propagator = propagator };
            await using IConnection conn = await cf.CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync();
            await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);

            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("hi"));

            Assert.True(propagator.Injections > 0, "the injector never ran, so this test checks nothing");
            BasicGetResult fetched = await ch.BasicGetAsync(queueName, autoAck: true);
            Assert.NotNull(fetched);
            publishRecorder.VerifyActivityRecordedOnce();
        }

        [Fact]
        public async Task AThrowingActivityStoppedDoesNotFailAConfirmedPublish_GH2218()
        {
            int thrown = 0;
            using var throwing = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.PublisherSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _ =>
                {
                    Interlocked.Increment(ref thrown);
                    throw new InvalidOperationException("ActivityStopped bug");
                },
            };
            ActivitySource.AddActivityListener(throwing);

            string queueName = GenerateQueueName();
            await using IConnection conn = await CreateConnectionFactory().CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
            await ch.QueueDeclareAsync(queueName, durable: false, exclusive: true, autoDelete: false);

            // A throw here fails a publish the broker already confirmed, so a retry duplicates it.
            await ch.BasicPublishAsync("", queueName, Encoding.UTF8.GetBytes("hi"));

            Assert.True(Volatile.Read(ref thrown) > 0, "the listener never threw, so this test checks nothing");
            BasicGetResult fetched = await ch.BasicGetAsync(queueName, autoAck: true);
            Assert.NotNull(fetched);
        }

        [Fact]
        public async Task AThrowingActivityStoppedDoesNotFailAConnectionOrItsRecovery_GH2218()
        {
            var stopped = new List<string>();
            using var throwing = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.ConnectionSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (stopped)
                    {
                        stopped.Add(activity.OperationName);
                    }

                    throw new InvalidOperationException("ActivityStopped bug");
                },
            };
            ActivitySource.AddActivityListener(throwing);

            ConnectionFactory cf = CreateConnectionFactory();
            cf.AutomaticRecoveryEnabled = true;
            cf.NetworkRecoveryInterval = TimeSpan.FromMilliseconds(500);
            await using IConnection conn = await cf.CreateConnectionAsync();
            Assert.True(conn.IsOpen);

            await CloseAndWaitForRecoveryAsync((AutorecoveringConnection)conn);
            Assert.True(conn.IsOpen);
            lock (stopped)
            {
                // Two of each: the first connection and the recovery.
                Assert.Equal(2, stopped.Count(n => n == "connection attempt"));
                Assert.Equal(2, stopped.Count(n => n == "tcp connection attempt"));
            }
        }

        [Fact]
        public async Task AThrowingExceptionRecorderDoesNotReplaceTheConnectionFailure_GH2218()
        {
            int thrown = 0;
            var stopped = new List<Activity>();
            using var throwing = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.ConnectionSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ExceptionRecorder = (Activity _, Exception _, ref TagList _) =>
                {
                    Interlocked.Increment(ref thrown);
                    throw new InvalidOperationException("ExceptionRecorder bug");
                },
                ActivityStopped = activity =>
                {
                    lock (stopped)
                    {
                        stopped.Add(activity);
                    }
                },
            };
            ActivitySource.AddActivityListener(throwing);

            ConnectionFactory cf = CreateConnectionFactory();
            var unreachable = new AmqpTcpEndpoint("localhost", 1234);
            await Assert.ThrowsAsync<BrokerUnreachableException>(
                () => cf.CreateConnectionAsync(new List<AmqpTcpEndpoint> { unreachable }));

            Assert.True(Volatile.Read(ref thrown) > 0, "the recorder never threw, so this test checks nothing");
            lock (stopped)
            {
                Activity connectionActivity = Assert.Single(stopped, a => a.OperationName == "connection attempt");
                // The remaining error signals still reach the span.
                connectionActivity.IsInError();
                connectionActivity.HasTag("error.type", typeof(BrokerUnreachableException).FullName);
            }
        }

        private static ActivityListener CreateThrowingStartListener(bool throwOnSample)
        {
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.SubscriberSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                {
                    if (throwOnSample)
                    {
                        throw new InvalidOperationException("Sample bug");
                    }

                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ =>
                {
                    if (false == throwOnSample)
                    {
                        throw new InvalidOperationException("ActivityStarted bug");
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }

#pragma warning disable CS0618 // the process-wide options are the only ones a running publish can see change
        [Fact]
        public async Task APublishSpanCarriesBothSizeAttributesOrNeither_GH2154()
        {
            using var scope = new TracingConfigurationScope();
            var options = new RabbitMQTracingOptions { IncludeMessageSizes = true, UseRoutingKeyAsOperationName = false };
            RabbitMQActivitySource.TracingOptions = options;

            var finished = new List<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RabbitMQActivitySource.PublisherSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                // Flips the setting after the publish span resolved it and before its frames are written.
                ActivityStarted = _ => options.IncludeMessageSizes = false,
                ActivityStopped = finished.Add,
            };
            ActivitySource.AddActivityListener(listener);

            await using IConnection conn = await CreateConnectionFactory().CreateConnectionAsync();
            await using IChannel ch = await conn.CreateChannelAsync();
            await ch.BasicPublishAsync("", GenerateQueueName(), Encoding.UTF8.GetBytes("hi"));

            Activity publish = Assert.Single(finished, a => a.OperationName == "publish");
            publish.HasTag(RabbitMQActivitySource.MessagingBodySize, 2);
            publish.HasTag(RabbitMQActivitySource.MessagingEnvelopeSize);
        }
#pragma warning restore CS0618
    }
}
