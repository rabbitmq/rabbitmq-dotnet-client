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
using RabbitMQ.Client.Events;
using Xunit;

namespace Test.Unit
{
    // Lifecycle callbacks run in parallel when ConsumerDispatchConcurrency is above 1. #2016.
    public class TestConsumerStateConcurrency
    {
        private const int Iterations = 20_000;

        [Fact]
        public void ConcurrentRegistrationsKeepEveryTag_GH2016()
        {
            const int tagCount = 64;
            for (int i = 0; i < Iterations / tagCount; i++)
            {
                var consumer = new AsyncDefaultBasicConsumer(channel: null);

                Parallel.For(0, tagCount, t => consumer.HandleBasicConsumeOkAsync($"tag-{t}", CancellationToken.None));

                Assert.Equal(tagCount, consumer.ConsumerTags.Length);
            }
        }

        [Fact]
        public async Task ARegistrationRacingAShutdownNeverReadsAsHealthy_GH2016()
        {
            var reason = new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.ConnectionForced, "test");
            for (int i = 0; i < Iterations; i++)
            {
                var consumer = new AsyncDefaultBasicConsumer(channel: null);
                using var dispatcherToken = new CancellationTokenSource();
                using var start = new Barrier(2);

                // As the dispatcher does: the token is cancelled before the shutdown work item runs.
                Task registration = Task.Run(() =>
                {
                    Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(30)));
                    return consumer.HandleBasicConsumeOkAsync("tag", dispatcherToken.Token);
                });
                Task shutdown = Task.Run(() =>
                {
                    Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(30)));
                    dispatcherToken.Cancel();
                    return consumer.HandleChannelShutdownAsync(this, reason);
                });
                await Task.WhenAll(registration, shutdown);

                Assert.Same(reason, consumer.ShutdownReason);
                Assert.False(consumer.IsRunning);
                Assert.Empty(consumer.ConsumerTags);
            }
        }
    }
}
