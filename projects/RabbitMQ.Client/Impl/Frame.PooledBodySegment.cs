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

namespace RabbitMQ.Client.Impl
{
    internal static partial class Framing
    {
        // Copies a body the caller keeps into pooled chunks, so a large message rents no array sized
        // to the whole message (which would land on the LOH) and the write loop can flush between frames.
        // The first segment owns the chain and returns every chunk when disposed.
        private sealed class PooledBodySegment : ReadOnlySequenceSegment<byte>, IDisposable
        {
            internal const int ChunkSize = 64 * 1024;

            private byte[]? _array;

            private PooledBodySegment(byte[] array, int length, long runningIndex)
            {
                _array = array;
                Memory = new ReadOnlyMemory<byte>(array, 0, length);
                RunningIndex = runningIndex;
            }

            internal static ReadOnlySequence<byte> CopyFrom(ReadOnlySequence<byte> body, out IDisposable owner)
            {
                PooledBodySegment first = CopyChunk(ref body, 0);
                PooledBodySegment last = first;
                try
                {
                    while (!body.IsEmpty)
                    {
                        PooledBodySegment next = CopyChunk(ref body, last.RunningIndex + last.Memory.Length);
                        last.Next = next;
                        last = next;
                    }
                }
                catch
                {
                    first.Dispose();
                    throw;
                }

                owner = first;
                return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
            }

            private static PooledBodySegment CopyChunk(ref ReadOnlySequence<byte> body, long runningIndex)
            {
                int length = body.Length > ChunkSize ? ChunkSize : (int)body.Length;
                byte[] array = ArrayPool<byte>.Shared.Rent(ChunkSize);
                ReadOnlySequence<byte> chunk = body.Slice(0, length);
                try
                {
                    chunk.CopyTo(array);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(array);
                    throw;
                }

                body = body.Slice(chunk.End);
                return new PooledBodySegment(array, length, runningIndex);
            }

            public void Dispose()
            {
                for (PooledBodySegment? segment = this; segment is not null; segment = (PooledBodySegment?)segment.Next)
                {
                    byte[]? array = segment._array;
                    segment._array = null;
                    if (array is not null)
                    {
                        ArrayPool<byte>.Shared.Return(array);
                    }
                }
            }
        }
    }
}
