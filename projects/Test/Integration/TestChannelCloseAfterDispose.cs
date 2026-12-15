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
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;
using Xunit.Abstractions;

namespace Test.Integration
{
    public class TestChannelCloseAfterDispose : IntegrationFixture
    {
        public TestChannelCloseAfterDispose(ITestOutputHelper output) : base(output)
        {
        }

        // The broker refuses the noWait delete with channel.close, then answers the dispose's own close
        // with a close-ok that arrives after the session is gone. One attempt can miss the window, so repeat.
        [Fact]
        public Task AFrameAfterDisposeKeepsTheConnectionOpen_GH2206()
        {
            return RunCrossingCloseLoopAsync(afterDisposeAsync: null);
        }

        [Fact]
        public Task NewChannelCreatedRightAfterCrossingCloseStaysOpen_GH2217()
        {
            return RunCrossingCloseLoopAsync(async (closedChannelNumber, survivorQueue) =>
            {
                IChannel ch2 = await _conn.CreateChannelAsync();
                try
                {
                    Assert.NotEqual(closedChannelNumber, ch2.ChannelNumber);
                    Assert.True(ch2.IsOpen);
                    await ch2.QueueDeclarePassiveAsync(survivorQueue);
                }
                finally
                {
                    try
                    {
                        await ch2.DisposeAsync();
                    }
                    catch
                    {
                    }
                }
            });
        }

        private async Task RunCrossingCloseLoopAsync(Func<int, string, Task> afterDisposeAsync)
        {
            string survivorQueue = GenerateQueueName();
            await _channel.QueueDeclareAsync(survivorQueue, false, true, false);

            var unexpectedShutdown = new TaskCompletionSource<ShutdownEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            Task OnConnectionShutdownAsync(object sender, ShutdownEventArgs ea)
            {
                if (ea.Initiator != ShutdownInitiator.Application)
                {
                    unexpectedShutdown.TrySetResult(ea);
                }

                return Task.CompletedTask;
            }

            _conn.ConnectionShutdownAsync += OnConnectionShutdownAsync;
            try
            {
                for (int i = 0; i < 20; i++)
                {
                    string exchange = GenerateExchangeName();
                    string queue = GenerateQueueName();
                    IChannel ch = null;

                    try
                    {
                        ch = await _conn.CreateChannelAsync();
                        int closedChannelNumber = ch.ChannelNumber;
                        await ch.ExchangeDeclareAsync(exchange, ExchangeType.Fanout, false, false);
                        await ch.QueueDeclareAsync(queue, false, true, false);
                        await ch.QueueBindAsync(queue, exchange, string.Empty);

                        await ch.ExchangeDeleteAsync(exchange, ifUnused: true, noWait: true);
                        await ch.DisposeAsync();

                        if (afterDisposeAsync is not null)
                        {
                            await afterDisposeAsync(closedChannelNumber, survivorQueue);
                        }

                        if (unexpectedShutdown.Task.IsCompleted)
                        {
                            Assert.Fail($"connection shut down unexpectedly: {await unexpectedShutdown.Task}");
                        }

                        Assert.True(_conn.IsOpen);
                        Assert.True(_channel.IsOpen);
                        await _channel.QueueDeclarePassiveAsync(survivorQueue);
                    }
                    finally
                    {
                        if (ch is not null)
                        {
                            try
                            {
                                await ch.DisposeAsync();
                            }
                            catch
                            {
                            }
                        }

                        try
                        {
                            await _channel.ExchangeDeleteAsync(exchange);
                        }
                        catch
                        {
                        }

                        try
                        {
                            await _channel.QueueDeleteAsync(queue);
                        }
                        catch
                        {
                        }
                    }
                }

                // The last close-ok can land after the last check inside the loop.
                if (unexpectedShutdown.Task.IsCompleted)
                {
                    Assert.Fail($"connection shut down unexpectedly: {await unexpectedShutdown.Task}");
                }

                await _channel.QueueDeclarePassiveAsync(survivorQueue);
            }
            finally
            {
                _conn.ConnectionShutdownAsync -= OnConnectionShutdownAsync;
            }
        }
    }
}
