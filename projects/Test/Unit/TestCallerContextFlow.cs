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
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.ConsumerDispatching;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    public class TestCallerContextFlow
    {
        private static readonly AsyncLocal<string> s_callerValue = new AsyncLocal<string>();

        [Theory]
        [InlineData((ushort)1)]
        [InlineData((ushort)2)]
        public async Task DispatchLoopsDoNotSeeTheCreatorsAsyncLocalValue_GH2197(ushort concurrency)
        {
            var consumer = new ContextRecordingConsumer();
            s_callerValue.Value = "dispatcher creator";
            var dispatcher = new AsyncConsumerDispatcher(null, concurrency);
            s_callerValue.Value = null;
            try
            {
                await dispatcher.HandleBasicConsumeOkAsync(consumer, "tag", CancellationToken.None);
                Task seen = consumer.SeenValue;
                Assert.Same(seen, await Task.WhenAny(seen, Task.Delay(TimeSpan.FromSeconds(10))));
                Assert.Null(await consumer.SeenValue);
            }
            finally
            {
                // Completes the work-channel writer so the reader loops exit. See TestConsumerDispatchConcurrency.
                await dispatcher.ShutdownAsync(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "test over"));
                dispatcher.Dispose();
            }
        }

        [Fact]
        public async Task SuppressStartsTasksWithoutTheCallersAsyncLocalValue_GH2196()
        {
            s_callerValue.Value = "caller";
            Task<string> seen;
            using (ExecutionContextFlow.Suppress())
            {
                seen = Task.Run(() => s_callerValue.Value);
            }

            Assert.Null(await seen);
            Assert.Equal("caller", s_callerValue.Value);
            Assert.False(ExecutionContext.IsFlowSuppressed());
        }

        [Fact]
        public void SuppressWhenFlowIsAlreadySuppressedDoesNotThrowOrRestoreFlow_GH2196()
        {
            // Only the net472 run discriminates: .NET 8 allows a nested SuppressFlow, .NET Framework throws.
            AsyncFlowControl outer = ExecutionContext.SuppressFlow();
            try
            {
                using (ExecutionContextFlow.Suppress())
                {
                    Assert.True(ExecutionContext.IsFlowSuppressed());
                }

                Assert.True(ExecutionContext.IsFlowSuppressed());
            }
            finally
            {
                outer.Undo();
            }
        }

        private sealed class ContextRecordingConsumer : IAsyncBasicConsumer
        {
            private readonly TaskCompletionSource<string> _seen =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<string> SeenValue => _seen.Task;

            public IChannel Channel => null;

            public Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
                => Task.CompletedTask;

            public Task HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken = default)
                => Task.CompletedTask;

            public Task HandleBasicConsumeOkAsync(string consumerTag, CancellationToken cancellationToken = default)
            {
                _seen.TrySetResult(s_callerValue.Value);
                return Task.CompletedTask;
            }

            public Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered,
                string exchange, string routingKey, IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body,
                CancellationToken cancellationToken = default)
                => Task.CompletedTask;

            public Task HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason)
                => Task.CompletedTask;
        }
    }
}
