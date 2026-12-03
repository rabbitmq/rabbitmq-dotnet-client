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
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Logging;
using RabbitMQ.Client.Util;

namespace RabbitMQ.Client.Impl
{
    internal static partial class Framing
    {
        /* +------------+---------+----------------+---------+------------------+
         * | Frame Type | Channel | Payload length | Payload | Frame End Marker |
         * +------------+---------+----------------+---------+------------------+
         * | 1 byte     | 2 bytes | 4 bytes        | x bytes | 1 byte           |
         * +------------+---------+----------------+---------+------------------+ */
        internal const int BaseFrameSize = 1 + 2 + 4 + 1;
        private const int StartPayload = 7;

        internal static class Method
        {
            /* +----------+-----------+-----------+
             * | CommandId (combined) | Arguments |
             * | Class Id | Method Id |           |
             * +----------+-----------+-----------+
             * | 4 bytes (combined)   | x bytes   |
             * | 2 bytes  | 2 bytes   |           |
             * +----------+-----------+-----------+ */
            public const int FrameSize = BaseFrameSize + 2 + 2;
            public const int ArgumentsOffset = 4;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int WriteTo<T>(Span<byte> span, ushort channel, ref T method) where T : struct, IOutgoingAmqpMethod
            {
                const int StartClassId = StartPayload;
                const int StartMethodArguments = StartPayload + ArgumentsOffset;

                int payloadLength = ArgumentsOffset + method.WriteTo(span.Slice(StartMethodArguments));
                NetworkOrderSerializer.WriteUInt64(ref span.GetStart(), ((ulong)Constants.FrameMethod << 56) | ((ulong)channel << 40) | ((ulong)payloadLength << 8));
                NetworkOrderSerializer.WriteUInt32(ref span.GetOffset(StartClassId), (uint)method.ProtocolCommandId);
                span[payloadLength + StartPayload] = Constants.FrameEnd;
                return payloadLength + BaseFrameSize;
            }
        }

        internal static class Header
        {
            /* +----------+----------+-------------------+-----------+
             * | Class Id | (unused) | Total body length | Arguments |
             * +----------+----------+-------------------+-----------+
             * | 2 bytes  | 2 bytes  | 8 bytes           | x bytes   |
             * +----------+----------+-------------------+-----------+ */
            public const int FrameSize = BaseFrameSize + 2 + 2 + 8;
            public const int BodyLengthOffset = 4;
            public const int HeaderArgumentOffset = 12;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int WriteTo<T>(Span<byte> span, ushort channel, ref T header, int bodyLength) where T : IAmqpHeader
            {
                const int StartClassId = StartPayload;
                const int StartBodyLength = StartPayload + BodyLengthOffset;
                const int StartHeaderArguments = StartPayload + HeaderArgumentOffset;

                int payloadLength = HeaderArgumentOffset + header.WriteTo(span.Slice(StartHeaderArguments));
                NetworkOrderSerializer.WriteUInt64(ref span.GetStart(), ((ulong)Constants.FrameHeader << 56) | ((ulong)channel << 40) | ((ulong)payloadLength << 8));
                NetworkOrderSerializer.WriteUInt32(ref span.GetOffset(StartClassId), (uint)header.ProtocolClassId << 16); // The last 16 bytes (Weight) aren't used
                NetworkOrderSerializer.WriteUInt64(ref span.GetOffset(StartBodyLength), (ulong)bodyLength);
                span[payloadLength + StartPayload] = Constants.FrameEnd;
                return payloadLength + BaseFrameSize;
            }
        }

        internal static class BodySegment
        {
            /* +--------------+
             * | Body segment |
             * +--------------+
             * | x bytes      |
             * +--------------+ */
            public const int FrameSize = BaseFrameSize;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int WriteTo(Span<byte> span, ushort channel, ReadOnlySpan<byte> body)
            {
                const int StartBodyArgument = StartPayload;
                NetworkOrderSerializer.WriteUInt64(ref span.GetStart(), ((ulong)Constants.FrameBody << 56) | ((ulong)channel << 40) | ((ulong)body.Length << 8));
                body.CopyTo(span.Slice(StartBodyArgument));
                span[StartPayload + body.Length] = Constants.FrameEnd;
                return body.Length + BaseFrameSize;
            }

            /// <summary>
            /// Writes a single body frame into a contiguous destination, gathering the payload from
            /// a (potentially) multi-segment sequence.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int WriteTo(Span<byte> span, ushort channel, ReadOnlySequence<byte> body)
            {
                const int StartBodyArgument = StartPayload;
                System.Diagnostics.Debug.Assert(body.Length <= int.MaxValue - BaseFrameSize);
                int payloadLength = (int)body.Length;
                NetworkOrderSerializer.WriteUInt64(ref span.GetStart(), ((ulong)Constants.FrameBody << 56) | ((ulong)channel << 40) | ((ulong)payloadLength << 8));
                body.CopyTo(span.Slice(StartBodyArgument));
                span[StartPayload + payloadLength] = Constants.FrameEnd;
                return payloadLength + BaseFrameSize;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int WriteTo(IBufferWriter<byte> bufferWriter, ushort channel, ReadOnlySpan<byte> body)
            {
                int segmentSize = body.Length + BaseFrameSize;
                Span<byte> span = bufferWriter.GetSpan(segmentSize);
                int offset = WriteTo(span, channel, body);
                bufferWriter.Advance(offset);
                return offset;
            }

            /// <summary>
            /// Writes a single body frame whose payload is (potentially) spread over several
            /// segments. Unlike the <see cref="ReadOnlySpan{T}"/> overload this never asks the
            /// writer for a span covering the whole payload: the frame header, each segment and
            /// the end marker are written independently.
            /// </summary>
            public static int WriteTo(IBufferWriter<byte> bufferWriter, ushort channel, ReadOnlySequence<byte> body)
            {
                System.Diagnostics.Debug.Assert(body.Length <= int.MaxValue - BaseFrameSize);
                int payloadLength = (int)body.Length;

                /*
                 * The 7 byte frame header is written with a single 64 bit store (the 8th byte
                 * belongs to the payload), so request one extra byte and commit only the 7 bytes
                 * that make up the header.
                 */
                Span<byte> headerSpan = bufferWriter.GetSpan(StartPayload + 1);
                NetworkOrderSerializer.WriteUInt64(ref headerSpan.GetStart(), ((ulong)Constants.FrameBody << 56) | ((ulong)channel << 40) | ((ulong)payloadLength << 8));
                bufferWriter.Advance(StartPayload);

                foreach (ReadOnlyMemory<byte> segment in body)
                {
                    if (segment.Length > 0)
                    {
                        bufferWriter.Write(segment.Span);
                    }
                }

                Span<byte> endMarkerSpan = bufferWriter.GetSpan(1);
                endMarkerSpan[0] = Constants.FrameEnd;
                bufferWriter.Advance(1);

                return payloadLength + BaseFrameSize;
            }
        }

        internal static class Heartbeat
        {
            /* Empty frame */
            public const int FrameSize = BaseFrameSize;

            /// <summary>
            /// Compiler trick to directly refer to static data in the assembly, see here: https://github.com/dotnet/roslyn/pull/24621
            /// A heartbeat frame has the following layout:
            /// +--------------------+------------------+-----------------+--------------------------+
            /// | Frame Type(1 byte) | Channel(2 bytes) | Length(4 bytes) | End Frame Marker(1 byte) |
            /// +--------------------+------------------+-----------------+--------------------------+
            /// | 0x08               | 0x0000           | 0x00000000      | 0xCE                     |
            /// +--------------------+------------------+-----------------+--------------------------+
            ///</summary>
            private static ReadOnlySpan<byte> Payload => new byte[] { Constants.FrameHeartbeat, 0, 0, 0, 0, 0, 0, Constants.FrameEnd };

            public static OutgoingFrame GetHeartbeatFrame()
            {
                // Is returned by SocketFrameHandler.WriteLoop
                byte[] buffer = ArrayPool<byte>.Shared.Rent(FrameSize);
                Payload.CopyTo(buffer);
                return new OutgoingFrame(buffer, FrameSize);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static OutgoingFrame SerializeToFrames<T>(ref T method, ushort channelNumber)
            where T : struct, IOutgoingAmqpMethod
        {
            int size = Method.FrameSize + method.GetRequiredBufferSize();

            // Will be returned by SocketFrameWriter.WriteLoop
            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
            int offset = Method.WriteTo(buffer, channelNumber, ref method);

            System.Diagnostics.Debug.Assert(offset == size, $"Serialized to wrong size, expect {size}, offset {offset}");
            return new OutgoingFrame(buffer, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static OutgoingFrame SerializeToFrames<TMethod, THeader>(ref TMethod method, ref THeader header, ReadOnlyMemory<byte> body, IDisposable? bodyOwner, ushort channelNumber, int maxBodyPayloadBytes)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            int framingSize = Method.FrameSize + Header.FrameSize +
                              method.GetRequiredBufferSize() + header.GetRequiredBufferSize();

            if (bodyOwner is null)
            {
                // The caller keeps the body, so it is copied: into one pooled buffer with the method
                // and header frames, or into pooled chunks when the frames would not fit one chunk.
                int bodyLength = body.Length;
                int remainingBodyBytes = bodyLength;
                int size = GetTotalFrameSetSize(framingSize, bodyLength, maxBodyPayloadBytes);

                if (size > PooledBodySegment.ChunkSize && bodyLength != 0)
                {
                    return SerializeCopyingBodyIntoChunks(ref method, ref header, new ReadOnlySequence<byte>(body), channelNumber, maxBodyPayloadBytes, framingSize, size);
                }

                // Will be returned by SocketFrameWriter.WriteLoop
                byte[] buffer = ArrayPool<byte>.Shared.Rent(size);

                int offset = Method.WriteTo(buffer, channelNumber, ref method);
                offset += Header.WriteTo(buffer.AsSpan(offset), channelNumber, ref header, bodyLength);
                ReadOnlySpan<byte> bodySpan = body.Span;
                while (remainingBodyBytes > 0)
                {
                    int payloadSize = remainingBodyBytes > maxBodyPayloadBytes ? maxBodyPayloadBytes : remainingBodyBytes;
                    offset += BodySegment.WriteTo(buffer.AsSpan(offset), channelNumber, bodySpan.Slice(bodySpan.Length - remainingBodyBytes, payloadSize));
                    remainingBodyBytes -= payloadSize;
                }

                System.Diagnostics.Debug.Assert(offset == size, $"Serialized to wrong size, expect {size}, offset {offset}");
                return new OutgoingFrame(buffer, size);
            }
            else
            {
                // Zero-copy path: ownership of body is transferred to the OutgoingFrame, which
                // disposes it after writing. Method and header are packed into a separate buffer;
                // the body is written directly to the wire without an intermediate copy.
                // Pre-calculate total final sequence size
                int totalSize = GetTotalFrameSetSize(framingSize, body.Length, maxBodyPayloadBytes);

                // Rent a smaller buffer exclusively for the Method and Header
                byte[] buffer = ArrayPool<byte>.Shared.Rent(framingSize);
                Span<byte> bufferSpan = buffer.AsSpan();

                int offset = Method.WriteTo(bufferSpan, channelNumber, ref method);
                offset += Header.WriteTo(bufferSpan.Slice(offset), channelNumber, ref header, body.Length);

                System.Diagnostics.Debug.Assert(offset == framingSize, $"Serialized to wrong size, expect {framingSize}, offset {offset}");

                return new OutgoingFrame(
                    buffer,
                    framingSize,
                    body,
                    bodyOwner,
                    channelNumber,
                    maxBodyPayloadBytes,
                    totalSize);
            }
        }

        /// <summary>
        /// Serializes a method, header and a (potentially non-contiguous) body into a set of AMQP frames.
        /// </summary>
        /// <remarks>
        /// When <paramref name="bodyOwner"/> is <c>null</c> the body is copied into pooled buffers,
        /// because the caller retains ownership of the memory backing the sequence. Otherwise
        /// ownership is transferred to the returned <see cref="OutgoingFrame"/>, which writes the
        /// segments straight to the wire and disposes <paramref name="bodyOwner"/> afterwards.
        /// </remarks>
        public static OutgoingFrame SerializeToFrames<TMethod, THeader>(ref TMethod method, ref THeader header, ReadOnlySequence<byte> body, IDisposable? bodyOwner, ushort channelNumber, int maxBodyPayloadBytes)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            if (body.IsSingleSegment)
            {
                // Fast path for contiguous bodies
                return SerializeToFrames(ref method, ref header, body.First, bodyOwner, channelNumber, maxBodyPayloadBytes);
            }

            int framingSize = Method.FrameSize + Header.FrameSize +
                              method.GetRequiredBufferSize() + header.GetRequiredBufferSize();
            int totalSize = GetTotalFrameSetSize(framingSize, body.Length, maxBodyPayloadBytes);
            int bodyLength = (int)body.Length;

            if (bodyOwner is null)
            {
                if (totalSize > PooledBodySegment.ChunkSize && bodyLength != 0)
                {
                    return SerializeCopyingBodyIntoChunks(ref method, ref header, body, channelNumber, maxBodyPayloadBytes, framingSize, totalSize);
                }

                // Will be returned by SocketFrameWriter.WriteLoop
                byte[] buffer = ArrayPool<byte>.Shared.Rent(totalSize);

                int offset = Method.WriteTo(buffer, channelNumber, ref method);
                offset += Header.WriteTo(buffer.AsSpan(offset), channelNumber, ref header, bodyLength);

                // Body frame boundaries are independent of the sequence segment boundaries.
                ReadOnlySequence<byte> remainingBody = body;
                while (!remainingBody.IsEmpty)
                {
                    int payloadSize = remainingBody.Length > maxBodyPayloadBytes ? maxBodyPayloadBytes : (int)remainingBody.Length;
                    offset += BodySegment.WriteTo(buffer.AsSpan(offset), channelNumber, remainingBody.Slice(0, payloadSize));
                    remainingBody = remainingBody.Slice(payloadSize);
                }

                System.Diagnostics.Debug.Assert(offset == totalSize, $"Serialized to wrong size, expect {totalSize}, offset {offset}");
                return new OutgoingFrame(buffer, totalSize);
            }
            else
            {
                return SerializeWithBodyOwner(ref method, ref header, body, bodyOwner, channelNumber, maxBodyPayloadBytes, framingSize, totalSize);
            }
        }

        // The method and header are written first: they can throw (a short string over 255 bytes), and
        // nothing returns the chunks of a body copied before that.
        private static OutgoingFrame SerializeCopyingBodyIntoChunks<TMethod, THeader>(ref TMethod method, ref THeader header, ReadOnlySequence<byte> body, ushort channelNumber, int maxBodyPayloadBytes, int framingSize, int totalSize)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            byte[] buffer = WriteMethodAndHeader(ref method, ref header, channelNumber, framingSize, (int)body.Length);
            ReadOnlySequence<byte> pooledBody;
            IDisposable pooledOwner;
            try
            {
                pooledBody = PooledBodySegment.CopyFrom(body, out pooledOwner);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }

            return new OutgoingFrame(buffer, framingSize, pooledBody, pooledOwner, channelNumber, maxBodyPayloadBytes, totalSize);
        }

        private static OutgoingFrame SerializeWithBodyOwner<TMethod, THeader>(ref TMethod method, ref THeader header, ReadOnlySequence<byte> body, IDisposable bodyOwner, ushort channelNumber, int maxBodyPayloadBytes, int framingSize, int totalSize)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            byte[] buffer = WriteMethodAndHeader(ref method, ref header, channelNumber, framingSize, (int)body.Length);
            return new OutgoingFrame(
                buffer,
                framingSize,
                body,
                bodyOwner,
                channelNumber,
                maxBodyPayloadBytes,
                totalSize);
        }

        // A buffer exclusively for the method and header frames; returned to the pool if writing them throws.
        private static byte[] WriteMethodAndHeader<TMethod, THeader>(ref TMethod method, ref THeader header, ushort channelNumber, int framingSize, int bodyLength)
            where TMethod : struct, IOutgoingAmqpMethod
            where THeader : IAmqpHeader
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(framingSize);
            try
            {
                Span<byte> bufferSpan = buffer.AsSpan(0, framingSize);
                int offset = Method.WriteTo(bufferSpan, channelNumber, ref method);
                offset += Header.WriteTo(bufferSpan.Slice(offset), channelNumber, ref header, bodyLength);
                System.Diagnostics.Debug.Assert(offset == framingSize, $"Serialized to wrong size, expect {framingSize}, offset {offset}");
                return buffer;
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }
        }

        /// <summary>
        /// Computes the total size of the method, header and body frames, validating that both the
        /// body and the resulting frame set can be addressed with an <see cref="int"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The body, or the set of frames required to send it, exceeds <see cref="int.MaxValue"/> bytes,
        /// or <paramref name="maxBodyPayloadBytes"/> is not positive.
        /// </exception>
        private static int GetTotalFrameSetSize(int framingSize, long bodyLength, int maxBodyPayloadBytes)
        {
            // Every path sizes its buffer here before writing. A payload size from -7 to -1 rented
            // too small a buffer and wrote past it through unchecked writes. GHSA-qqh4-4hmj-6ph2.
            if (maxBodyPayloadBytes <= 0)
            {
                ThrowNonPositiveMaxPayload(maxBodyPayloadBytes);
            }

            if (bodyLength <= int.MaxValue)
            {
                int length = (int)bodyLength;
                long totalSize = (long)framingSize + length +
                                 ((long)BodySegment.FrameSize * GetBodyFrameCount(maxBodyPayloadBytes, length));
                if (totalSize <= int.MaxValue)
                {
                    return (int)totalSize;
                }
            }

            ThrowBodyTooLarge(framingSize, bodyLength, maxBodyPayloadBytes);
            return 0; // unreachable
        }

        [DoesNotReturn]
        private static void ThrowNonPositiveMaxPayload(int maxBodyPayloadBytes)
            => throw new ArgumentOutOfRangeException(nameof(maxBodyPayloadBytes), maxBodyPayloadBytes,
                "The maximum body payload per frame must be positive.");

        [DoesNotReturn]
#if NET
        [System.Diagnostics.StackTraceHidden]
#endif
        private static void ThrowBodyTooLarge(int framingSize, long bodyLength, int maxBodyPayloadBytes)
        {
            long totalSize = framingSize + bodyLength +
                             (BodySegment.FrameSize * GetBodyFrameCountAsLong(maxBodyPayloadBytes, bodyLength));

            throw new ArgumentOutOfRangeException("body", bodyLength,
                $"Message body of {bodyLength} bytes requires {totalSize} bytes of AMQP frames, " +
                $"which exceeds the maximum of {int.MaxValue} bytes " +
                $"(negotiated maximum body payload per frame: {maxBodyPayloadBytes} bytes).");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetBodyFrameCount(int maxPayloadBytes, int length)
        {
            if (length == 0)
            {
                return 0;
            }

            if (maxPayloadBytes == int.MaxValue)
            {
                return 1;
            }

            // Written as (length - 1) / max + 1 so that it cannot overflow for a length close to int.MaxValue.
            return ((length - 1) / maxPayloadBytes) + 1;
        }

        private static long GetBodyFrameCountAsLong(int maxPayloadBytes, long length)
        {
            if (length == 0)
            {
                return 0;
            }

            if (maxPayloadBytes == int.MaxValue)
            {
                return 1;
            }

            return ((length - 1) / maxPayloadBytes) + 1;
        }
    }

    internal sealed class InboundFrame
    {
        public FrameType Type { get; private set; }
        public int Channel { get; private set; }
        public ReadOnlyMemory<byte> Payload { get; private set; }
        private byte[]? _rentedArray;

        private static void ProcessProtocolHeader(ReadOnlySequence<byte> buffer)
        {
            // Probably an AMQP.... header indicating a version mismatch.
            // Otherwise meaningless, so try to read the version and throw an exception, whether we
            // read the version correctly or not.
            try
            {
                if (buffer.Length < 8)
                {
                    throw new EndOfStreamException();
                }

                ReadOnlySpan<byte> bufferSpan = buffer.First.Span;

                if (bufferSpan[1] != 'M' || bufferSpan[2] != 'Q' || bufferSpan[3] != 'P')
                {
                    throw new MalformedFrameException("Invalid AMQP protocol header from server");
                }

                throw new PacketNotRecognizedException(bufferSpan[4], bufferSpan[5], bufferSpan[6], bufferSpan[7]);
            }
            catch (EndOfStreamException)
            {
                // Ideally we'd wrap the EndOfStreamException in the
                // MalformedFrameException, but unfortunately the
                // design of MalformedFrameException's superclass,
                // ProtocolViolationException, doesn't permit
                // this. Fortunately, the call stack in the
                // EndOfStreamException is largely irrelevant at this
                // point, so can safely be ignored.
                throw new MalformedFrameException("Invalid AMQP protocol header from server");
            }
        }

        internal static async ValueTask ReadFromPipeAsync(PipeReader reader,
            uint maxInboundMessageBodySize, InboundFrame frame, CancellationToken mainLoopCancellationToken)
        {
            ReadResult result = await reader.ReadAsync(mainLoopCancellationToken).ConfigureAwait(false);

            ReadOnlySequence<byte> buffer = result.Buffer;

            MaybeThrowEndOfStream(result, buffer);

            // Loop until we have enough data to read an entire frame, or until the pipe is completed.
            while (!TryReadFrame(ref buffer, maxInboundMessageBodySize, frame))
            {
                reader.AdvanceTo(buffer.Start, buffer.End);

                // Not enough data, read a bit more
                result = await reader.ReadAsync(mainLoopCancellationToken)
                    .ConfigureAwait(false);

                MaybeThrowEndOfStream(result, buffer);

                buffer = result.Buffer;
            }

            reader.AdvanceTo(buffer.Start);
        }

        internal static bool TryReadFrameFromPipe(PipeReader reader,
            uint maxInboundMessageBodySize, InboundFrame frame)
        {
            if (reader.TryRead(out ReadResult result))
            {
                ReadOnlySequence<byte> buffer = result.Buffer;

                MaybeThrowEndOfStream(result, buffer);

                if (TryReadFrame(ref buffer, maxInboundMessageBodySize, frame))
                {
                    reader.AdvanceTo(buffer.Start);
                    return true;
                }

                // We didn't read enough, so let's signal how much of the buffer we examined.
                reader.AdvanceTo(buffer.Start, buffer.End);
            }

            // Failed to synchronously read sufficient data from the pipe. We'll need to go async.
            return false;
        }

        internal static bool TryReadFrame(ref ReadOnlySequence<byte> buffer,
            uint maxInboundMessageBodySize, InboundFrame frame)
        {
            if (buffer.Length < 7)
            {
                return false;
            }

            /*
             * Note:
             * The use of buffer.Slice seems to take all segments into account, thus there appears to be no need to check IsSingleSegment
             * Debug.Assert(buffer.IsSingleSegment);
             * In addition, the TestBasicRoundtripConcurrentManyMessages asserts that the consumed message bodies are equivalent to
             * the published bodies, and if there were an issue parsing frames, it would show up there for sure.
             * https://github.com/rabbitmq/rabbitmq-dotnet-client/pull/1516#issuecomment-1991943017
             */

            byte firstByte = buffer.First.Span[0];
            if (firstByte == 'A')
            {
                ProcessProtocolHeader(buffer);
            }

            frame.Type = (FrameType)firstByte;
            frame.Channel = NetworkOrderDeserializer.ReadUInt16(buffer.Slice(1));
            const int EndMarkerLength = 1;
            // The size field is unsigned; read as int, 2 GiB and above passed the limit as negative. #2189.
            uint wireSize = (uint)NetworkOrderDeserializer.ReadInt32(buffer.Slice(3));
            if (wireSize > CommandAssembler.MaxArrayOfBytesSize - EndMarkerLength)
            {
                string msg = $"Frame payload size '{wireSize}' exceeds the largest buffer the client can allocate";
                throw new MalformedFrameException(message: msg, canShutdownCleanly: false);
            }

            if ((maxInboundMessageBodySize > 0) && (wireSize > maxInboundMessageBodySize))
            {
                string msg = $"Frame payload size '{wireSize}' exceeds maximum of '{maxInboundMessageBodySize}' bytes";
                throw new MalformedFrameException(message: msg, canShutdownCleanly: false);
            }

            int payloadSize = (int)wireSize;
            // Is returned by InboundFrame.ReturnPayload in Connection.MainLoopIteration
            int readSize = payloadSize + EndMarkerLength;

            if (buffer.Length - 7 < readSize)
            {
                return false;
            }

            byte[] payloadBytes = ArrayPool<byte>.Shared.Rent(readSize);
            ReadOnlySequence<byte> framePayload = buffer.Slice(7, readSize);
            framePayload.CopyTo(payloadBytes);

            if (payloadBytes[payloadSize] != Constants.FrameEnd)
            {
                byte frameEndMarker = payloadBytes[payloadSize];
                ArrayPool<byte>.Shared.Return(payloadBytes);
                throw new MalformedFrameException($"Bad frame end marker: {frameEndMarker}");
            }

            RabbitMqClientEventSource.Log.DataReceived(payloadSize + Framing.BaseFrameSize);
            frame._rentedArray = payloadBytes;
            frame.Payload = new ReadOnlyMemory<byte>(payloadBytes, 0, payloadSize);

            // Advance the buffer
            buffer = buffer.Slice(7 + readSize);
            return true;
        }

        public RentedMemory TakeoverPayload(int sliceOffset)
        {
            byte[]? array = _rentedArray ?? throw new InvalidOperationException("Payload was already taken over or returned.");
            ReadOnlyMemory<byte> payload = Payload.Slice(sliceOffset);
            Payload = ReadOnlyMemory<byte>.Empty;
            _rentedArray = null;
            return new RentedMemory(payload, array);
        }

        public void TryReturnPayload()
        {
            byte[]? array = _rentedArray;
            if (array is null)
            {
                return;
            }

            ArrayPool<byte>.Shared.Return(array);
            Payload = ReadOnlyMemory<byte>.Empty;
            _rentedArray = null;
        }

        public override string ToString()
        {
            return $"(type={Type}, channel={Channel}, {Payload.Length} bytes of payload)";
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MaybeThrowEndOfStream(ReadResult result, ReadOnlySequence<byte> buffer)
        {
            // https://blog.marcgravell.com/2018/07/pipe-dreams-part-1.html
            // Uses &&
            if (result.IsCompleted && buffer.IsEmpty)
            {
                throw new EndOfStreamException("Pipe is completed.");
            }
        }
    }

    internal enum FrameType : int
    {
        FrameMethod = Constants.FrameMethod,
        FrameHeader = Constants.FrameHeader,
        FrameBody = Constants.FrameBody,
        FrameHeartbeat = Constants.FrameHeartbeat
    }
}
