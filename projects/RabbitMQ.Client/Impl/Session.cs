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

using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Framing;

namespace RabbitMQ.Client.Impl
{
    ///<summary>Normal ISession implementation used during normal channel operation.</summary>
    internal class Session : SessionBase
    {
        private const int ChannelCloseNone = 0;
        private const int ChannelCloseSent = 1;
        private const int ChannelCloseOkReceived = 2;

        private readonly SessionManager? _sessionManager;
        private readonly CommandAssembler _assembler;
        private int _channelCloseState;

        public Session(Connection connection, ushort channelNumber, uint maxBodyLength, SessionManager? sessionManager = null)
            : base(connection, channelNumber)
        {
            _sessionManager = sessionManager;
            _assembler = new CommandAssembler(maxBodyLength);
        }

        internal bool IsAwaitingCloseOk => Volatile.Read(ref _channelCloseState) == ChannelCloseSent;

        public override ValueTask TransmitAsync<T>(in T cmd, CancellationToken cancellationToken)
        {
            if (cmd.ProtocolCommandId == ProtocolCommandId.ChannelClose && IsOpen)
            {
                return TransmitChannelCloseAsync(in cmd, cancellationToken);
            }

            return base.TransmitAsync(in cmd, cancellationToken);
        }

        public override Task HandleFrameAsync(InboundFrame frame, CancellationToken cancellationToken)
        {
            IncomingCommand? cmd = _assembler.HandleFrame(frame);
            if (cmd is null)
            {
                return Task.CompletedTask;
            }

            if (cmd.CommandId == ProtocolCommandId.ChannelCloseOk)
            {
                Volatile.Write(ref _channelCloseState, ChannelCloseOkReceived);
            }

            return CommandReceived!.Invoke(cmd, cancellationToken);
        }

        private ValueTask TransmitChannelCloseAsync<T>(in T cmd, CancellationToken cancellationToken)
            where T : struct, IOutgoingAmqpMethod
        {
            // Mark before writing so a crossing broker channel.close on the receive loop observes it. #2217.
            Interlocked.CompareExchange(ref _channelCloseState, ChannelCloseSent, ChannelCloseNone);
            try
            {
                ValueTask writeTask = base.TransmitAsync(in cmd, cancellationToken);
                if (writeTask.IsCompletedSuccessfully)
                {
                    return default;
                }

                return AwaitChannelCloseWriteAsync(writeTask);
            }
            catch
            {
                ClearAwaitingCloseOk();
                throw;
            }
        }

        private async ValueTask AwaitChannelCloseWriteAsync(ValueTask writeTask)
        {
            try
            {
                await writeTask.ConfigureAwait(false);
            }
            catch
            {
                ClearAwaitingCloseOk();
                throw;
            }
        }

        private void ClearAwaitingCloseOk()
        {
            if (Interlocked.CompareExchange(ref _channelCloseState, ChannelCloseNone, ChannelCloseSent) == ChannelCloseSent)
            {
                _sessionManager?.ReleaseAwaitingCloseOk(ChannelNumber);
            }
        }
    }
}
