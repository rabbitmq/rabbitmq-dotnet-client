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
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    /// <summary>
    /// Verifies that <see cref="OutgoingFrame"/> frames a non-contiguous
    /// (multi-segment) body exactly like the contiguous equivalent.
    /// </summary>
    public class TestSegmentedBodyFraming
    {
        private const ushort Channel = 3;
        private static readonly byte[] s_methodAndHeader = { 0x01, 0x02, 0x03, 0x04, 0x05 };

        [Theory]
        // maxBodyPayloadBytes smaller than, equal to, and larger than the segment size
        [InlineData(64, 16, 4)]
        [InlineData(64, 16, 16)]
        [InlineData(64, 16, 64)]
        [InlineData(64, 16, 1000)]
        [InlineData(64, 16, int.MaxValue)]
        // body length that is not a multiple of either the segment or the payload size
        [InlineData(70, 16, 7)]
        [InlineData(70, 7, 16)]
        [InlineData(70, 1, 3)]
        [InlineData(1, 1, 1)]
        public void SegmentedBodyIsByteIdenticalToContiguousBody(int bodyLength, int segmentSize, int maxBodyPayloadBytes)
        {
            byte[] body = GetBody(bodyLength);
            ReadOnlySequence<byte> segmented = ReadOnlySequenceFactory.CreateSegmented(body, segmentSize);

            byte[] contiguousBytes = WriteToArray(CreateFrame(new ReadOnlySequence<byte>(body), maxBodyPayloadBytes));
            byte[] segmentedBytes = WriteToArray(CreateFrame(segmented, maxBodyPayloadBytes));

            Assert.Equal(contiguousBytes, segmentedBytes);
        }

        [Theory]
        [InlineData(64, 16)]
        [InlineData(70, 7)]
        [InlineData(70, 1)]
        public void SegmentedBodyIsMultiSegment(int bodyLength, int segmentSize)
        {
            // Guards the tests above: a single-segment sequence would silently exercise the fast path.
            ReadOnlySequence<byte> segmented = ReadOnlySequenceFactory.CreateSegmented(GetBody(bodyLength), segmentSize);
            Assert.False(segmented.IsSingleSegment);
            Assert.Equal(bodyLength, segmented.Length);
        }

        [Theory]
        [InlineData(64, 16, 4, 16)]  // payload smaller than segment
        [InlineData(64, 16, 16, 4)]  // payload equal to segment
        [InlineData(64, 16, 64, 1)]  // payload covers the whole body
        [InlineData(70, 16, 7, 10)]  // ragged last frame
        [InlineData(70, 16, int.MaxValue, 1)]
        public void SegmentedBodyProducesExpectedBodyFrames(int bodyLength, int segmentSize,
            int maxBodyPayloadBytes, int expectedBodyFrameCount)
        {
            byte[] body = GetBody(bodyLength);
            ReadOnlySequence<byte> segmented = ReadOnlySequenceFactory.CreateSegmented(body, segmentSize);

            byte[] bytes = WriteToArray(CreateFrame(segmented, maxBodyPayloadBytes));

            Assert.Equal(s_methodAndHeader, bytes.AsSpan(0, s_methodAndHeader.Length).ToArray());

            List<byte[]> bodyFrames = ParseBodyFrames(bytes.AsSpan(s_methodAndHeader.Length).ToArray());
            Assert.Equal(expectedBodyFrameCount, bodyFrames.Count);

            // Payloads concatenate back to the original body, and no frame exceeds the payload limit.
            var reassembled = new List<byte>();
            foreach (byte[] payload in bodyFrames)
            {
                Assert.InRange(payload.Length, 1, maxBodyPayloadBytes);
                reassembled.AddRange(payload);
            }
            Assert.Equal(body, reassembled.ToArray());
        }

        [Fact]
        public void SizeMatchesTheNumberOfBytesWritten()
        {
            const int BodyLength = 70;
            const int SegmentSize = 16;
            const int MaxBodyPayloadBytes = 7;

            ReadOnlySequence<byte> segmented =
                ReadOnlySequenceFactory.CreateSegmented(GetBody(BodyLength), SegmentSize);

            OutgoingFrame frame = CreateFrame(segmented, MaxBodyPayloadBytes);
            int size = frame.Size;

            Assert.Equal(size, WriteToArray(frame).Length);
        }

        [Fact]
        public void EmptySequenceProducesNoBodyFrames()
        {
            byte[] bytes = WriteToArray(CreateFrame(ReadOnlySequence<byte>.Empty, 16));
            Assert.Equal(s_methodAndHeader, bytes);
        }

        [Fact]
        public void SequenceOfEmptySegmentsProducesNoBodyFrames()
        {
            ReadOnlySequence<byte> segmented = ReadOnlySequenceFactory.CreateSegmented(
                Array.Empty<byte>(), Array.Empty<byte>(), Array.Empty<byte>());

            Assert.Equal(0, segmented.Length);

            byte[] bytes = WriteToArray(CreateFrame(segmented, 16));
            Assert.Equal(s_methodAndHeader, bytes);
        }

        [Fact]
        public void EmptySegmentsInterleavedWithDataAreSkipped()
        {
            ReadOnlySequence<byte> segmented = ReadOnlySequenceFactory.CreateSegmented(
                new byte[] { 1, 2, 3 },
                Array.Empty<byte>(),
                new byte[] { 4, 5 },
                Array.Empty<byte>(),
                new byte[] { 6 });

            byte[] expectedBody = { 1, 2, 3, 4, 5, 6 };
            Assert.Equal(expectedBody.Length, segmented.Length);

            byte[] contiguousBytes = WriteToArray(CreateFrame(new ReadOnlySequence<byte>(expectedBody), 4));
            byte[] segmentedBytes = WriteToArray(CreateFrame(segmented, 4));

            Assert.Equal(contiguousBytes, segmentedBytes);
        }

        [Fact]
        public void DisposeDisposesTheBodyOwnerAndReturnsThePooledArray()
        {
            var owner = new TrackingDisposable();
            ReadOnlySequence<byte> segmented = ReadOnlySequenceFactory.CreateSegmented(GetBody(64), 16);

            OutgoingFrame frame = CreateFrame(segmented, 16, owner);
            Assert.Equal(0, owner.DisposeCount);

            frame.Dispose();
            Assert.Equal(1, owner.DisposeCount);

            // Disposing twice must not dispose the owner again.
            frame.Dispose();
            Assert.Equal(1, owner.DisposeCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LargeBodyDoesNotHoldEveryFrameInThePipe_GH2166(bool segmented)
        {
            const int MaxBodyPayloadBytes = 131072 - 8; // the broker's default frame_max
            const int BodyLength = 8 * MaxBodyPayloadBytes;
            byte[] body = GetBody(BodyLength);
            ReadOnlySequence<byte> sequence = segmented
                ? ReadOnlySequenceFactory.CreateSegmented(body, 64 * 1024)
                : new ReadOnlySequence<byte>(body);
            Assert.Equal(segmented, !sequence.IsSingleSegment);

            var pool = new PeakTrackingMemoryPool();
            using var stream = new MemoryStream();
            PipeWriter writer = PipeWriter.Create(stream, new StreamPipeWriterOptions(pool: pool, leaveOpen: true));
            await WriteLikeTheWriteLoopAsync(CreateFrame(sequence, MaxBodyPayloadBytes), writer);

            // Without flushes between frames the pipe holds the whole body at once.
            Assert.True(pool.PeakRentedBytes < 2 * (MaxBodyPayloadBytes + 8),
                $"peak rented {pool.PeakRentedBytes} bytes for a {BodyLength} byte body");

            byte[] bytes = stream.ToArray();
            Assert.Equal(s_methodAndHeader, bytes.AsSpan(0, s_methodAndHeader.Length).ToArray());
            List<byte[]> bodyFrames = ParseBodyFrames(bytes.AsSpan(s_methodAndHeader.Length).ToArray());
            Assert.Equal(8, bodyFrames.Count);
            Assert.Equal(body, bodyFrames.SelectMany(f => f).ToArray());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EachWriteNextAfterTheFirstWritesOneBodyFrame_GH2208(bool segmented)
        {
            // The write loop bounds the pipe at its threshold plus one frame only if no call writes more.
            byte[] body = GetBody(70);
            ReadOnlySequence<byte> sequence = segmented
                ? ReadOnlySequenceFactory.CreateSegmented(body, 16)
                : new ReadOnlySequence<byte>(body);
            var pipe = new Pipe();
            OutgoingFrame frame = CreateFrame(sequence, 16);
            var bytesPerCall = new List<int>();
            try
            {
                OutgoingFrame.Cursor cursor = default;
                bool framesRemain;
                do
                {
                    framesRemain = frame.WriteNext(pipe.Writer, ref cursor, out int bytesWritten);
                    bytesPerCall.Add(bytesWritten);
                }
                while (framesRemain);

                Assert.Equal(frame.Size, bytesPerCall.Sum());
            }
            finally
            {
                frame.Dispose();
            }

            Assert.Equal(new[] { s_methodAndHeader.Length, 24, 24, 24, 24, 14 }, bytesPerCall);
        }

        [Fact]
        public async Task WriteLoopSendsALargeBodyAndTheMessagesQueuedAfterItInOrder_GH2208()
        {
            const int MaxBodyPayloadBytes = 131072 - 8;
            byte[] largeBody = GetBody(4 * MaxBodyPayloadBytes);
            var frames = new List<OutgoingFrame>
            {
                CreateFrame(ReadOnlySequenceFactory.CreateSegmented(largeBody, 64 * 1024), MaxBodyPayloadBytes)
            };
            for (int i = 0; i < 16; i++)
            {
                frames.Add(CreateFrame(new ReadOnlySequence<byte>(GetBody(i + 1)), MaxBodyPayloadBytes));
            }

            using var expected = new MemoryStream();
            PipeWriter expectedWriter = PipeWriter.Create(expected, new StreamPipeWriterOptions(leaveOpen: true));
            foreach (OutgoingFrame frame in frames)
            {
                WriteAll(frame, expectedWriter);
            }
            await expectedWriter.CompleteAsync();

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = new AmqpTcpEndpoint(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port);
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                SocketFrameHandler handler = await SocketFrameHandler.CreateAsync(endpoint,
                    ConnectionFactoryBase.DefaultSocketFactory, TimeSpan.FromSeconds(5), CancellationToken.None);
                using TcpClient peer = await accept;
                try
                {
                    foreach (OutgoingFrame frame in frames)
                    {
                        await handler.WriteAsync(frame, CancellationToken.None);
                    }

                    var received = new byte[expected.Length];
                    int count = 0;
                    // Closing the peer is what ends a stuck read on .NET Framework, which ignores the token.
                    using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    using CancellationTokenRegistration closePeer = readTimeout.Token.Register(() => peer.Close());
                    NetworkStream stream = peer.GetStream();
                    while (count < received.Length)
                    {
                        int n = await stream.ReadAsync(received, count, received.Length - count, readTimeout.Token);
                        Assert.True(n > 0, "the peer's connection closed early");
                        count += n;
                    }

                    Assert.Equal(expected.ToArray(), received);
                }
                finally
                {
                    await handler.CloseAsync(CancellationToken.None);
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        private static OutgoingFrame CreateFrame(ReadOnlySequence<byte> body, int maxBodyPayloadBytes,
            IDisposable bodyOwner = null)
        {
            // OutgoingFrame.Dispose returns this array to the shared pool, so it must be rented.
            byte[] methodAndHeader = ArrayPool<byte>.Shared.Rent(s_methodAndHeader.Length);
            s_methodAndHeader.CopyTo(methodAndHeader, 0);

            long bodyLength = body.Length;
            long frameCount = maxBodyPayloadBytes == int.MaxValue
                ? (bodyLength == 0 ? 0 : 1)
                : (bodyLength + maxBodyPayloadBytes - 1) / maxBodyPayloadBytes;
            int totalSize = (int)(s_methodAndHeader.Length + bodyLength + (8 * frameCount));

            return new OutgoingFrame(methodAndHeader, s_methodAndHeader.Length, body, bodyOwner,
                Channel, maxBodyPayloadBytes, totalSize);
        }

        // The write loop's flush policy, applied to one message. Disposes the frame.
        private static async Task WriteLikeTheWriteLoopAsync(OutgoingFrame frame, PipeWriter writer)
        {
            try
            {
                int unflushedBytes = 0;
                OutgoingFrame.Cursor cursor = default;
                bool framesRemain;
                do
                {
                    framesRemain = frame.WriteNext(writer, ref cursor, out int bytesWritten);
                    unflushedBytes += bytesWritten;
                    if (unflushedBytes >= SocketFrameHandler.FlushThresholdBytes)
                    {
                        await writer.FlushAsync();
                        unflushedBytes = 0;
                    }
                }
                while (framesRemain);
                await writer.FlushAsync();
            }
            finally
            {
                frame.Dispose();
            }
        }

        private static void WriteAll(OutgoingFrame frame, IBufferWriter<byte> writer)
        {
            OutgoingFrame.Cursor cursor = default;
            while (frame.WriteNext(writer, ref cursor, out _))
            {
            }
        }

        private static byte[] WriteToArray(OutgoingFrame frame)
        {
            var pipe = new Pipe();
            WriteAll(frame, pipe.Writer);
            pipe.Writer.Complete();

            Assert.True(pipe.Reader.TryRead(out ReadResult result));
            byte[] bytes = result.Buffer.ToArray();
            pipe.Reader.AdvanceTo(result.Buffer.End);
            pipe.Reader.Complete();
            return bytes;
        }

        private static List<byte[]> ParseBodyFrames(byte[] bytes)
        {
            var frames = new List<byte[]>();
            int offset = 0;
            while (offset < bytes.Length)
            {
                Assert.Equal(Constants.FrameBody, bytes[offset]);
                Assert.Equal(0, bytes[offset + 1]);
                Assert.Equal(Channel, bytes[offset + 2]);

                int payloadLength = (bytes[offset + 3] << 24) | (bytes[offset + 4] << 16) |
                                    (bytes[offset + 5] << 8) | bytes[offset + 6];

                byte[] payload = new byte[payloadLength];
                Array.Copy(bytes, offset + 7, payload, 0, payloadLength);
                frames.Add(payload);

                Assert.Equal(Constants.FrameEnd, bytes[offset + 7 + payloadLength]);
                offset += 8 + payloadLength;
            }

            Assert.Equal(bytes.Length, offset);
            return frames;
        }

        private static byte[] GetBody(int length)
        {
            byte[] body = new byte[length];
            for (int i = 0; i < length; i++)
            {
                body[i] = (byte)(i % 251);
            }
            return body;
        }

        [Fact]
        public void BodySegmentWriteToWithExactSizeBufferWriter()
        {
            // Verifies that BodySegment.WriteTo requests enough space for the 8-byte header write.
            // The frame header is 7 bytes but written with a single 64-bit store, so GetSpan must
            // request at least 8 bytes. ExactSizeBufferWriter hands back exactly the requested size
            // over a sentinel guard region, so dropping the +1 from GetSpan(StartPayload + 1) makes
            // the 8-byte store overrun the guard and this test throw.
            byte[] body = GetBody(32);
            var sequence = new ReadOnlySequence<byte>(body);

            var writer = new ExactSizeBufferWriter();
            int bytesWritten = RabbitMQ.Client.Impl.Framing.BodySegment.WriteTo(writer, Channel, sequence);

            Assert.Equal(body.Length + 8, bytesWritten); // 7 header + payload + 1 end marker

            byte[] result = writer.ToArray();
            Assert.Equal(bytesWritten, result.Length);

            // Verify frame structure: type byte, channel, payload length, payload, end marker
            Assert.Equal(Constants.FrameBody, result[0]);
            Assert.Equal(0, result[1]);    // channel high byte
            Assert.Equal(Channel, result[2]); // channel low byte
            int payloadLength = (result[3] << 24) | (result[4] << 16) | (result[5] << 8) | result[6];
            Assert.Equal(body.Length, payloadLength);
            Assert.Equal(body, result.AsSpan(7, body.Length).ToArray());
            Assert.Equal(Constants.FrameEnd, result.Last());
        }

        private sealed class PeakTrackingMemoryPool : MemoryPool<byte>
        {
            private long _rentedBytes;

            public long PeakRentedBytes { get; private set; }

            public override int MaxBufferSize => int.MaxValue;

            public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
            {
                var owner = new Owner(this, new byte[Math.Max(minBufferSize, 4096)]);
                _rentedBytes += owner.Memory.Length;
                PeakRentedBytes = Math.Max(PeakRentedBytes, _rentedBytes);
                return owner;
            }

            protected override void Dispose(bool disposing)
            {
            }

            private sealed class Owner : IMemoryOwner<byte>
            {
                private PeakTrackingMemoryPool _pool;
                private readonly byte[] _array;

                public Owner(PeakTrackingMemoryPool pool, byte[] array)
                {
                    _pool = pool;
                    _array = array;
                }

                public Memory<byte> Memory => _array;

                public void Dispose()
                {
                    if (_pool is not null)
                    {
                        _pool._rentedBytes -= _array.Length;
                        _pool = null;
                    }
                }
            }
        }

        /// <summary>
        /// An <see cref="IBufferWriter{T}"/> that returns exactly the requested number of bytes,
        /// exercising the contract that callers must not write beyond what they asked for.
        /// </summary>
#nullable enable
        private sealed class ExactSizeBufferWriter : IBufferWriter<byte>
        {
            // Each rented buffer exposes exactly the requested size but is backed by GuardLength
            // extra sentinel bytes. A write past the requested size lands in the guard region and
            // is caught on the next Advance/flush, so a caller that under-requests (for example,
            // dropping the +1 from GetSpan(StartPayload + 1)) fails loudly instead of silently
            // writing past the span.
            private const int GuardLength = 4;
            private const byte GuardByte = 0xAB;

            private readonly List<byte[]> _segments = new();
            private byte[]? _current;
            private int _usable;
            private int _currentOffset;

            public void Advance(int count)
            {
                if (_current is null)
                    throw new InvalidOperationException("Advance called without a preceding GetSpan/GetMemory.");
                if (count > _usable - _currentOffset)
                    throw new InvalidOperationException(
                        $"Advanced {count} bytes but only {_usable - _currentOffset} were available.");

                VerifyGuardIntact();
                _currentOffset += count;
                if (_currentOffset == _usable)
                {
                    _segments.Add(_current.AsSpan(0, _usable).ToArray());
                    _current = null;
                    _currentOffset = 0;
                }
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                Rent(sizeHint);
                return _current!.AsMemory(0, _usable);
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                Rent(sizeHint);
                return _current!.AsSpan(0, _usable);
            }

            public byte[] ToArray()
            {
                FlushPartialCurrent();
                int totalLength = 0;
                foreach (byte[] segment in _segments)
                    totalLength += segment.Length;

                byte[] result = new byte[totalLength];
                int offset = 0;
                foreach (byte[] segment in _segments)
                {
                    segment.CopyTo(result, offset);
                    offset += segment.Length;
                }
                return result;
            }

            private void Rent(int sizeHint)
            {
                FlushPartialCurrent();
                _usable = sizeHint == 0 ? 1 : sizeHint;
                _current = new byte[_usable + GuardLength];
                for (int i = _usable; i < _current.Length; i++)
                    _current[i] = GuardByte;
                _currentOffset = 0;
            }

            private void VerifyGuardIntact()
            {
                for (int i = _usable; i < _current!.Length; i++)
                {
                    if (_current[i] != GuardByte)
                        throw new InvalidOperationException(
                            $"Write overran the requested {_usable}-byte span into the guard region at offset {i}.");
                }
            }

            private void FlushPartialCurrent()
            {
                if (_current is not null)
                {
                    VerifyGuardIntact();
                    if (_currentOffset > 0)
                        _segments.Add(_current.AsSpan(0, _currentOffset).ToArray());
                    _current = null;
                    _currentOffset = 0;
                }
            }
        }
#nullable restore

        private sealed class TrackingDisposable : IDisposable
        {
            public int DisposeCount { get; private set; }

            public void Dispose() => DisposeCount++;
        }
    }
}
