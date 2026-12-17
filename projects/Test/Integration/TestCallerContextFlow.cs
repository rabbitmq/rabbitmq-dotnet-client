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


using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Impl;
using Xunit;
using Xunit.Abstractions;

namespace Test.Integration
{
    public class TestCallerContextFlow : TestConnectionRecoveryBase
    {
        private static readonly AsyncLocal<string> s_callerValue = new AsyncLocal<string>();

        public TestCallerContextFlow(ITestOutputHelper output) : base(output)
        {
        }

        [Fact]
        public async Task BasicReturnHandlerDoesNotSeeTheConnectionCreatorsAsyncLocalValue_GH2196()
        {
            s_callerValue.Value = "connection creator";
            IConnection conn = await CreateConnectionFactory().CreateConnectionAsync();
            s_callerValue.Value = null;

            await using (conn)
            {
                await using IChannel ch = await conn.CreateChannelAsync();
                var seenTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                ch.BasicReturnAsync += (_, _) =>
                {
                    seenTcs.TrySetResult(s_callerValue.Value);
                    return Task.CompletedTask;
                };
                await ch.BasicPublishAsync(string.Empty, GenerateQueueName(), mandatory: true,
                    basicProperties: new BasicProperties(), body: Encoding.UTF8.GetBytes("hi"));

                await seenTcs.Task.WaitAsync(WaitSpan);
                Assert.Null(await seenTcs.Task);
            }
        }

        [Fact]
        public async Task RecoveryHandlerDoesNotSeeTheConnectionCreatorsAsyncLocalValue_GH2196()
        {
            s_callerValue.Value = "connection creator";
            var conn = (AutorecoveringConnection)await CreateConnectionFactory().CreateConnectionAsync();
            s_callerValue.Value = null;

            await using (conn)
            {
                string seen = "not called";
                conn.RecoverySucceededAsync += (_, _) =>
                {
                    seen = s_callerValue.Value;
                    return Task.CompletedTask;
                };
                await CloseAndWaitForRecoveryAsync(conn);

                Assert.Null(seen);
            }
        }
    }
}
