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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    public class TestSslHelper
    {
        [Fact]
        public async Task AFailedHandshakeDisposesTheSslStream_GH2191()
        {
            var inner = new EofStream();

            await Assert.ThrowsAnyAsync<Exception>(() =>
                SslHelper.TcpUpgradeAsync(inner, new SslOption("localhost", enabled: true), CancellationToken.None));

            // The SslStream does not leave its inner stream open, so disposing it disposes this one.
            Assert.True(inner.Disposed, "the SslStream was left to the finalizer");
        }

        [Fact]
        public async Task AThrowingDisposeDoesNotReplaceTheHandshakeFailure_GH2191()
        {
            var inner = new EofStream { ThrowOnDispose = true };

            Exception e = await Record.ExceptionAsync(() =>
                SslHelper.TcpUpgradeAsync(inner, new SslOption("localhost", enabled: true), CancellationToken.None));

            Assert.True(inner.Disposed);
            Assert.NotNull(e);
            Assert.IsNotType<ObjectDisposedException>(e);
        }

        // Accepts the ClientHello and then reports end of stream, as a peer that hangs up would.
        private sealed class EofStream : Stream
        {
            public bool Disposed { get; private set; }
            public bool ThrowOnDispose { get; set; }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => 0;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
                if (ThrowOnDispose)
                {
                    throw new ObjectDisposedException(nameof(EofStream));
                }
            }
        }
    }
}
