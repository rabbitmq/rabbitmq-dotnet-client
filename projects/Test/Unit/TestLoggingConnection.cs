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
        public async Task LogsEstablishedBlockedUnblockedAndMissedHeartbeats_GH357()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var peerCts = new CancellationTokenSource();
            Task peer = RunPeerAsync(listener, PeerAfterOpen.Silent, peerCts.Token);
            try
            {
                var logs = new FakeLogCollector();
                using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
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
                // The follow-up to the heartbeat timeout is the general event.
                await logs.WaitForAsync("ConnectionFailed", TimeSpan.FromSeconds(30));

                string[] expected =
                {
                    "ConnectionEstablished",
                    "ConnectionBlocked",
                    "ConnectionUnblocked",
                    "HeartbeatMissed",
                    "HeartbeatMissed",
                    "HeartbeatTimedOut",
                    "ConnectionFailed"
                };
                Assert.Equal(expected, logs.GetSnapshot().Select(r => r.Id.Name!).Take(expected.Length));
                FakeLogRecord blocked = logs.GetSnapshot()[1];
                Assert.Equal(LogLevel.Warning, blocked.Level);
                Assert.Equal($"The broker blocked connection #{blocked.Field("ConnectionNumber")} (unnamed): low on memory",
                    blocked.Message);
                Assert.Contains(new KeyValuePair<string, string?>("Reason", "low on memory"), blocked.StructuredState!);
                Assert.Equal(new[] { LogLevel.Debug, LogLevel.Warning },
                    logs.GetSnapshot().Where(r => r.Id.Name == "HeartbeatMissed").Select(r => r.Level));
                Assert.Equal(new[] { 1, 2 }, logs.GetSnapshot().Where(r => r.Id.Name == "HeartbeatMissed")
                    .Select(r => int.Parse((string)r.Field("MissedHeartbeats"))));
                // .NET Framework reports the aborted read as another follow-up.
                Assert.All(logs.GetSnapshot().Where(r => r.Id.Name == "ConnectionFailed"),
                    r => Assert.Equal(LogLevel.Debug, r.Level));
                Assert.NotEqual("0", logs.GetSnapshot()[0].Field("LocalPort"));
                Assert.DoesNotContain(logs.GetSnapshot(), r => r.Message.Contains("secret-password"));
                Assert.Equal(0, logs.CountOf("SocketClosedUnexpectedly"));
                Assert.All(logs.GetSnapshot(), r => r.AssertCategoryMatchesId());
            }
            finally
            {
                peerCts.Cancel();
                listener.Stop();
            }

            await peer;
        }

        [Theory]
        [InlineData("Close", "SocketClosedUnexpectedly")]
        [InlineData("SendMalformedFrame", "ProtocolError")]
        public async Task LogsTheCauseOfALostConnection_GH357(string peerAfterOpen, string eventName)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var peerCts = new CancellationTokenSource();
            Task peer = RunPeerAsync(listener, (PeerAfterOpen)Enum.Parse(typeof(PeerAfterOpen), peerAfterOpen), peerCts.Token);
            try
            {
                var logs = new FakeLogCollector();
                using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
                var factory = new ConnectionFactory
                {
                    LoggerFactory = loggerFactory,
                    HostName = IPAddress.Loopback.ToString(),
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    AutomaticRecoveryEnabled = false
                };

                await using IConnection connection = await factory.CreateConnectionAsync();
                await logs.WaitForAsync(eventName, TimeSpan.FromSeconds(30));

                FakeLogRecord entry = logs.GetSnapshot().First(r => r.Id.Name == eventName);
                Assert.Equal(LogLevel.Error, entry.Level);
                Assert.NotNull(entry.Exception);
                entry.AssertCategoryMatchesId();
                Assert.Equal(0, logs.CountOf("HeartbeatTimedOut"));
            }
            finally
            {
                peerCts.Cancel();
                listener.Stop();
            }

            await peer;
        }

        [Fact]
        public async Task ARefusedRecoveryIsLogged_GH357()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var peerCts = new CancellationTokenSource();
            Task peer = RunPeerAsync(listener, PeerAfterOpen.RefuseAccess, peerCts.Token);
            try
            {
                var logs = new FakeLogCollector();
                using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
                var factory = new ConnectionFactory
                {
                    LoggerFactory = loggerFactory,
                    HostName = IPAddress.Loopback.ToString(),
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port
                };

                await using IConnection connection = await factory.CreateConnectionAsync();
                await logs.WaitForAsync("RecoveryNotStarted", TimeSpan.FromSeconds(30));

                FakeLogRecord refused = logs.GetSnapshot().Single(r => r.Id.Name == "RecoveryNotStarted");
                Assert.Equal(LogLevel.Warning, refused.Level);
                Assert.Equal("403", refused.Field("ReplyCode"));
                Assert.Equal("ACCESS_REFUSED", refused.Field("ReplyText"));
                refused.AssertCategoryMatchesId();
                FakeLogRecord closed = logs.GetSnapshot().Single(r => r.Id.Name == "ConnectionClosedByBroker");
                Assert.Equal("10", closed.Field("ClassId"));
                Assert.Equal("40", closed.Field("MethodId"));
                Assert.Equal(0, logs.CountOf("RecoveryStarted"));
            }
            finally
            {
                peerCts.Cancel();
                listener.Stop();
            }

            await peer;
        }

        // The caller's token does not end the wait for a reply, so the cancelled case reaches the timeout too.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AChannelOpenTimeoutIsLoggedUnlessTheCallerCancelled_GH357(bool callerCancels)
        {
            FakeLogRecord[] records = await RunUnansweredAsync(PeerAfterOpen.Silent, async connection =>
            {
                using var cts = new CancellationTokenSource();
                if (callerCancels)
                {
                    cts.CancelAfter(TimeSpan.FromMilliseconds(100));
                }

                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => connection.CreateChannelAsync(cancellationToken: cts.Token));
            });

            if (callerCancels)
            {
                Assert.Empty(records);
                return;
            }

            FakeLogRecord record = Assert.Single(records);
            Assert.Equal(LogLevel.Warning, record.Level);
            Assert.Equal("channel.open", record.Field("Operation"));
            Assert.Equal("1000", record.Field("TimeoutMs"));
            Assert.Equal("orders", record.Field("ClientProvidedName"));
            Assert.Equal(
                $"channel.open timed out after 1000 ms on channel #1 of connection #{record.Field("ConnectionNumber")} (orders)",
                record.Message);
            record.AssertCategoryMatchesId();
        }

        [Theory]
        [InlineData(false, LogLevel.Warning)]
        [InlineData(true, LogLevel.Debug)]
        public async Task ATimeoutDuringTopologyRecoveryIsLoggedAtDebug_GH357(bool isRecoveringTopology, LogLevel expected)
        {
            FakeLogRecord[] records = await RunUnansweredAsync(PeerAfterOpen.OpenChannels, async connection =>
            {
                await using IChannel channel = await connection.CreateChannelAsync();
                ((RabbitMQ.Client.Impl.Channel)channel).IsRecoveringTopology = isRecoveringTopology;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.QueueDeclareAsync("orders"));
            });

            FakeLogRecord record = Assert.Single(records, r => (string)r.Field("Operation") == "queue.declare");
            Assert.Equal(expected, record.Level);
        }

        // Runs the action against a peer that leaves it unanswered and returns the timeout records.
        private static async Task<FakeLogRecord[]> RunUnansweredAsync(PeerAfterOpen peerAfterOpen,
            Func<IConnection, Task> action)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var peerCts = new CancellationTokenSource();
            Task peer = RunPeerAsync(listener, peerAfterOpen, peerCts.Token);
            var logs = new FakeLogCollector();
            using ILoggerFactory loggerFactory = FakeLogging.CreateFactory(logs);
            try
            {
                var factory = new ConnectionFactory
                {
                    LoggerFactory = loggerFactory,
                    HostName = IPAddress.Loopback.ToString(),
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    ContinuationTimeout = TimeSpan.FromSeconds(1),
                    RequestedHeartbeat = TimeSpan.Zero,
                    AutomaticRecoveryEnabled = false
                };

                await using IConnection connection = await factory.CreateConnectionAsync("orders");
                await action(connection);
            }
            finally
            {
                peerCts.Cancel();
                listener.Stop();
            }

            await peer;
            return logs.GetSnapshot().Where(r => r.Id.Name == "OperationTimedOut").ToArray();
        }

        private enum PeerAfterOpen
        {
            Silent,
            RefuseAccess,
            Close,
            SendMalformedFrame,
            OpenChannels
        }

        private static async Task RunPeerAsync(TcpListener listener, PeerAfterOpen afterOpen,
            CancellationToken cancellationToken)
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

                    ushort methodId = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2, 2));
                    if (BinaryPrimitives.ReadUInt16BigEndian(payload) == ClassConstants.Channel)
                    {
                        if (methodId == ChannelMethodConstants.Open && afterOpen == PeerAfterOpen.OpenChannels)
                        {
                            await WriteMethodAsync(stream, ChannelMethodConstants.OpenOk, new byte[4],
                                ClassConstants.Channel, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1)));
                        }

                        continue;
                    }

                    if (BinaryPrimitives.ReadUInt16BigEndian(payload) != ClassConstants.Connection)
                    {
                        continue;
                    }

                    switch (methodId)
                    {
                        case ConnectionMethodConstants.StartOk:
                            await WriteMethodAsync(stream, ConnectionMethodConstants.Tune, new byte[8]);
                            break;
                        case ConnectionMethodConstants.Open:
                            await WriteMethodAsync(stream, ConnectionMethodConstants.OpenOk, new byte[1]);
                            // Let the client finish opening.
                            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                            if (afterOpen == PeerAfterOpen.RefuseAccess)
                            {
                                using var close = new MemoryStream();
                                close.Write(new byte[] { 0x01, 0x93, 14 }, 0, 3); // 403, then a short string
                                byte[] text = Encoding.ASCII.GetBytes("ACCESS_REFUSED");
                                close.Write(text, 0, text.Length);
                                close.Write(new byte[] { 0, 10, 0, 40 }, 0, 4); // connection.open
                                await WriteMethodAsync(stream, ConnectionMethodConstants.Close, close.ToArray());
                                break;
                            }

                            if (afterOpen == PeerAfterOpen.Close)
                            {
                                return;
                            }

                            if (afterOpen == PeerAfterOpen.SendMalformedFrame)
                            {
                                // A heartbeat frame whose end marker is wrong.
                                byte[] malformed = { Constants.FrameHeartbeat, 0, 0, 0, 0, 0, 0, 0 };
                                await stream.WriteAsync(malformed, 0, malformed.Length);
                                break;
                            }

                            // Nothing follows the two frames below, so heartbeats go missing.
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

        private static async Task WriteMethodAsync(Stream stream, ushort methodId, byte[] arguments,
            ushort classId = ClassConstants.Connection, ushort channelNumber = 0)
        {
            int payloadLength = 4 + arguments.Length;
            byte[] frame = new byte[7 + payloadLength + 1];
            frame[0] = Constants.FrameMethod;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), channelNumber);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), (uint)payloadLength);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7), classId);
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
