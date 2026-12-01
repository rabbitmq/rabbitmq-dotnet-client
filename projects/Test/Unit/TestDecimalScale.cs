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
using System.Buffers.Binary;
using System.Globalization;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    public class TestDecimalScale
    {
        [Theory]
        [InlineData(29, 16u, "2E-28")]
        [InlineData(29, 14u, "1E-28")]
        [InlineData(29, 0x8000_0010u, "-2E-28")]
        [InlineData(30, 123_456_789u, "1234568E-28")]
        [InlineData(37, 0x7FFF_FFFFu, "2E-28")]
        [InlineData(38, 0x7FFF_FFFFu, "0")]
        [InlineData(255, 0x7FFF_FFFFu, "0")]
        [InlineData(29, 25u, "2E-28")]
        [InlineData(29, 35u, "4E-28")]
        [InlineData(29, 5u, "0")]
        public void ADecimalFinerThanSystemDecimalIsRounded_GH2188(byte scale, uint mantissa, string expected)
        {
            byte[] field = new byte[6];
            field[0] = (byte)'D';
            field[1] = scale;
            BinaryPrimitives.WriteUInt32BigEndian(field.AsSpan(2), mantissa);

            object value = WireFormatting.ReadFieldValue(field, out int bytesRead);

            Assert.Equal(6, bytesRead);
            Assert.Equal(decimal.Parse(expected, NumberStyles.Float, CultureInfo.InvariantCulture), Assert.IsType<decimal>(value));
        }

        [Theory]
        [InlineData(29, 0x8000_0004u)]
        [InlineData(40, 0xFFFF_FFFFu)]
        public void ANegativeDecimalThatRoundsToZeroIsPlainZero_GH2188(byte scale, uint mantissa)
        {
            byte[] field = new byte[6];
            field[0] = (byte)'D';
            field[1] = scale;
            BinaryPrimitives.WriteUInt32BigEndian(field.AsSpan(2), mantissa);

            // Bits, not value: a negative zero compares equal to 0m but keeps its sign on the wire.
            Assert.Equal(decimal.GetBits(0m), decimal.GetBits((decimal)WireFormatting.ReadFieldValue(field, out _)));
        }

        [Fact]
        public void ADecimalAtTheMaximumScaleIsExact_GH2188()
        {
            byte[] field = { (byte)'D', 28, 0, 0, 0, 7 };

            Assert.Equal(7E-28m, WireFormatting.ReadFieldValue(field, out _));
        }
    }
}
