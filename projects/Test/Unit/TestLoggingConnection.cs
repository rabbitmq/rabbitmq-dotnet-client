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

#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Framing;
using Xunit;

namespace Test.Unit
{
    public class TestLoggingConnection
    {
        [Fact]
        public async Task LogsEstablishedBlockedUnblockedAndMissedHeartbeats()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var peerCts = new CancellationTokenSource();
            Task peer = RunPeerAsync(listener, peerCts.Token);
            try
            {
                var logs = new FakeLogCollector();
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs, eventId =>
                {
                    if (eventId.Name == "ConnectionCloseFailed")
                    {
                        closed.TrySetResult(true);
                    }
                });
                var factory = new ConnectionFactory
                {
                    LoggerFactory = loggerFactory,
                    HostName = IPAddress.Loopback.ToString(),
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    Password = "secret-password",
                    RequestedHeartbeat = TimeSpan.FromSeconds(1),
                    AutomaticRecoveryEnabled = false
                };

                await using IConnection connection = await factory.CreateConnectionAsync();
                Assert.True(ReferenceEquals(closed.Task, await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(30)))),
                    "no missed heartbeat was logged");

                string[] expected =
                {
                    "ConnectionEstablished",
                    "ConnectionBlocked",
                    "ConnectionUnblocked",
                    "HeartbeatMissed",
                    "HeartbeatMissed",
                    "HeartbeatMissed",
                    "ConnectionCloseFailed"
                };
                Assert.Equal(expected, logs.GetSnapshot().Select(r => r.Id.Name!).Take(expected.Length));
                FakeLogRecord blocked = logs.GetSnapshot()[1];
                Assert.Equal(LogLevel.Warning, blocked.Level);
                Assert.Equal("Connection blocked by the broker: low on memory", blocked.Message);
                Assert.Contains(new KeyValuePair<string, string?>("Reason", "low on memory"), blocked.StructuredState!);
                Assert.DoesNotContain(logs.GetSnapshot(), r => r.Message.Contains("secret-password"));
            }
            finally
            {
                peerCts.Cancel();
                listener.Stop();
            }

            await peer;
        }

        private static async Task RunPeerAsync(TcpListener listener, CancellationToken cancellationToken)
        {
            try
            {
                using TcpClient client = await listener.AcceptTcpClientAsync();
                using CancellationTokenRegistration registration = cancellationToken.Register(client.Dispose);
                NetworkStream stream = client.GetStream();
                await ReadExactlyAsync(stream, new byte[8]);

                // version 0.9, empty server properties, mechanisms, locales
                using var start = new MemoryStream();
                start.Write(new byte[] { 0, 9, 0, 0, 0, 0 }, 0, 6);
                WriteLongString(start, "PLAIN");
                WriteLongString(start, "en_US");
                await WriteMethodAsync(stream, ConnectionMethodConstants.Start, start.ToArray());

                while (true)
                {
                    byte[] header = new byte[7];
                    await ReadExactlyAsync(stream, header);
                    byte[] payload = new byte[BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(3)) + 1];
                    await ReadExactlyAsync(stream, payload);
                    if (header[0] != Constants.FrameMethod)
                    {
                        continue;
                    }

                    switch (BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2, 2)))
                    {
                        case ConnectionMethodConstants.StartOk:
                            await WriteMethodAsync(stream, ConnectionMethodConstants.Tune, new byte[8]);
                            break;
                        case ConnectionMethodConstants.Open:
                            await WriteMethodAsync(stream, ConnectionMethodConstants.OpenOk, new byte[1]);
                            // Let the client finish opening, then send nothing more so heartbeats go missing.
                            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                            byte[] reason = Encoding.UTF8.GetBytes("low on memory");
                            byte[] blocked = new byte[reason.Length + 1];
                            blocked[0] = (byte)reason.Length;
                            reason.CopyTo(blocked, 1);
                            await WriteMethodAsync(stream, ConnectionMethodConstants.Blocked, blocked);
                            await WriteMethodAsync(stream, ConnectionMethodConstants.Unblocked, Array.Empty<byte>());
                            break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException
                or OperationCanceledException or InvalidOperationException)
            {
            }
        }

        private static void WriteLongString(Stream stream, string value)
        {
            byte[] length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
            stream.Write(length, 0, length.Length);
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }

        private static async Task WriteMethodAsync(Stream stream, ushort methodId, byte[] arguments)
        {
            int payloadLength = 4 + arguments.Length;
            byte[] frame = new byte[7 + payloadLength + 1];
            frame[0] = Constants.FrameMethod;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), (uint)payloadLength);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7), ClassConstants.Connection);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(9), methodId);
            arguments.CopyTo(frame, 11);
            frame[frame.Length - 1] = Constants.FrameEnd;
            await stream.WriteAsync(frame, 0, frame.Length);
        }

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer, read, buffer.Length - read);
                read += n == 0 ? throw new IOException("peer closed") : n;
            }
        }
    }
}
