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
using System.Buffers;
using System.Buffers.Binary;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    public class TestInboundFrameSize
    {
        [Theory]
        [InlineData(0x8000_0000u, 0u)]
        [InlineData(0x8000_0000u, 134_217_728u)]
        [InlineData(0xFFFF_FFFFu, 134_217_728u)]
        [InlineData(0x7FFF_FFFFu, 0u)]
        [InlineData(CommandAssembler.MaxArrayOfBytesSize, 0u)]
        public void AFrameSizeAboveTheLimitIsMalformed_GH2189(uint wireSize, uint maxInboundMessageBodySize)
        {
            // Type, channel and size only: the check must fire before any payload is needed.
            byte[] header = new byte[16];
            header[0] = Constants.FrameMethod;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(3), wireSize);
            var buffer = new ReadOnlySequence<byte>(header);

            Assert.Throws<MalformedFrameException>(
                () => InboundFrame.TryReadFrame(ref buffer, maxInboundMessageBodySize, new InboundFrame()));
        }

        [Theory]
        [InlineData(1024u, 134_217_728u)]
        [InlineData(CommandAssembler.MaxArrayOfBytesSize - 1, 0u)]
        public void AFrameSizeWithinTheLimitWaitsForItsPayload_GH2189(uint wireSize, uint maxInboundMessageBodySize)
        {
            byte[] header = new byte[16];
            header[0] = Constants.FrameMethod;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(3), wireSize);
            var buffer = new ReadOnlySequence<byte>(header);

            Assert.False(InboundFrame.TryReadFrame(ref buffer, maxInboundMessageBodySize, new InboundFrame()));
        }
    }
}
