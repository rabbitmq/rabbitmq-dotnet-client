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
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    public class TestSessionManagerChannelReuse
    {
        private static readonly FieldInfo s_sessionManagerField =
            typeof(Connection).GetField("_sessionManager", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static readonly MethodInfo s_processFrameMethod =
            typeof(Connection).GetMethod("ProcessFrameAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        [Fact]
        public async Task CrossingCloseReservesChannelNumberUntilCloseOk_ChannelMax1_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 1);
            (ISession session1, Channel ch1) = harness.OpenChannel();
            Assert.Equal(1, session1.ChannelNumber);

            Task closeTask = ch1.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);

            await harness.DeliverMethodFrameAsync(1, new ChannelClose(Constants.ReplySuccess, "broker close", 0, 0));
            await closeTask;

            Assert.False(harness.SessionManager.TryLookup(1, out _));
            Assert.Throws<ChannelAllocationException>(() => harness.SessionManager.Create());

            await harness.DeliverMethodFrameAsync(1, new ChannelCloseOk());

            (ISession session2, _) = harness.OpenChannel();
            Assert.Equal(1, session2.ChannelNumber);
            Assert.True(harness.Connection.IsOpen);
        }

        [Fact]
        public async Task CrossingCloseReservesChannelNumberUntilCloseOk_ChannelMax2_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 2);
            (ISession session1, Channel ch1) = harness.OpenChannel();
            Assert.Equal(1, session1.ChannelNumber);

            Task closeTask = ch1.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);

            await harness.DeliverMethodFrameAsync(1, new ChannelClose(Constants.ReplySuccess, "broker close", 0, 0));
            await closeTask;

            (ISession session2, Channel ch2) = harness.OpenChannel();
            Assert.Equal(2, session2.ChannelNumber);

            // Late close-ok for channel 1 releases 1 without affecting active channel 2.
            await harness.DeliverMethodFrameAsync(1, new ChannelCloseOk());
            Assert.True(ch2.IsOpen);
            Assert.True(harness.SessionManager.TryLookup(2, out ISession? active) && ReferenceEquals(active, session2));

            Task close2 = ch2.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);
            await harness.DeliverMethodFrameAsync(2, new ChannelCloseOk());
            await close2;

            (ISession session3, _) = harness.OpenChannel();
            Assert.Equal(1, session3.ChannelNumber);
        }

        [Fact]
        public async Task BrokerCloseOnReservedChannelNumberReleasesIt_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 1);
            (_, Channel ch1) = harness.OpenChannel();

            Task closeTask = ch1.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);
            await harness.DeliverMethodFrameAsync(1, new ChannelClose(Constants.ReplySuccess, "broker close", 0, 0));
            await closeTask;
            Assert.Throws<ChannelAllocationException>(() => harness.SessionManager.Create());

            // Injected: the broker's 504 for a client close that reached it after the client's close-ok,
            // a write order this harness cannot produce.
            await harness.DeliverMethodFrameAsync(1, new ChannelClose(Constants.ChannelError, "expected 'channel.open'", 20, 40));

            (ISession session2, _) = harness.OpenChannel();
            Assert.Equal(1, session2.ChannelNumber);
            Assert.True(harness.Connection.IsOpen);
        }

        [Fact]
        public async Task NormalClientCloseFreesChannelNumberOnCloseOk_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 1);
            (ISession session1, Channel ch1) = harness.OpenChannel();
            Assert.Equal(1, session1.ChannelNumber);

            Task closeTask = ch1.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);

            await harness.DeliverMethodFrameAsync(1, new ChannelCloseOk());
            await closeTask;

            Assert.False(harness.SessionManager.TryLookup(1, out _));
            (ISession session2, _) = harness.OpenChannel();
            Assert.Equal(1, session2.ChannelNumber);
        }

        [Fact]
        public async Task BrokerOnlyCloseDoesNotLeakAndAvoidsImmediateReuse_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 2);
            (ISession session1, Channel ch1) = harness.OpenChannel();
            Assert.Equal(1, session1.ChannelNumber);

            await harness.DeliverMethodFrameAsync(1, new ChannelClose(Constants.ChannelError, "broker close", 0, 0));
            Assert.False(ch1.IsOpen);
            Assert.False(harness.SessionManager.TryLookup(1, out _));

            // Round-robin picks 2 instead of 1, and orphan content frames on 1 are discarded.
            (ISession session2, Channel ch2) = harness.OpenChannel();
            Assert.Equal(2, session2.ChannelNumber);

            byte[] body = new byte[] { 1, 2, 3 };
            await harness.DeliverHeaderFrameAsync(1, body.Length);
            await harness.DeliverBodyFrameAsync(1, body);

            Assert.True(harness.Connection.IsOpen);
            Assert.True(ch2.IsOpen);

            // Verify channel 1 was not leaked when closing channel 2 and wrapping around.
            Task close2 = ch2.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);
            await harness.DeliverMethodFrameAsync(2, new ChannelCloseOk());
            await close2;

            (ISession session3, _) = harness.OpenChannel();
            Assert.Equal(1, session3.ChannelNumber);
        }

        [Fact]
        public async Task FailedChannelCloseTransmitDoesNotLeakChannelNumber_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 1);
            (ISession session1, Channel ch1) = harness.OpenChannel();
            Assert.Equal(1, session1.ChannelNumber);

            harness.FrameHandler.WriteException = new IOException("write failed");
            var closeMethod = new ChannelClose(Constants.ReplySuccess, "bye", 0, 0);
            await Assert.ThrowsAsync<IOException>(() => session1.TransmitAsync(in closeMethod, CancellationToken.None).AsTask());

            harness.FrameHandler.WriteException = null;
            await harness.DeliverMethodFrameAsync(1, new ChannelClose(Constants.ChannelError, "broker close", 0, 0));
            Assert.False(ch1.IsOpen);

            (ISession session2, _) = harness.OpenChannel();
            Assert.Equal(1, session2.ChannelNumber);
        }

        [Fact]
        public async Task DuplicateSessionShutdownDoesNotFreeReusedChannelNumber_GH2217()
        {
            var harness = new ConnectionHarness(channelMax: 1);
            (ISession session1, Channel ch1) = harness.OpenChannel();

            Task closeTask = ch1.CloseAsync(Constants.ReplySuccess, "bye", abort: false, CancellationToken.None);
            await harness.DeliverMethodFrameAsync(1, new ChannelCloseOk());
            await closeTask;

            (ISession session2, Channel ch2) = harness.OpenChannel();
            Assert.Equal(1, session2.ChannelNumber);

            // Re-notifying shutdown on the old session must not remove or free session2's number.
            await session1.NotifyAsync(CancellationToken.None);

            Assert.True(ch2.IsOpen);
            Assert.True(harness.SessionManager.TryLookup(1, out ISession? current) && ReferenceEquals(current, session2));
            Assert.Throws<ChannelAllocationException>(() => harness.SessionManager.Create());
        }

        private sealed class ConnectionHarness
        {
            private readonly CreateChannelOptions _channelOptions;

            public ConnectionHarness(ushort channelMax)
            {
                ConnectionConfig config = CreateConfig(channelMax);
                _channelOptions = CreateChannelOptions.ForConnection(null, config);
                FrameHandler = new RecordingFrameHandler();
                Connection = new Connection(config, FrameHandler);
                SessionManager = new SessionManager(Connection, channelMax, config.MaxInboundMessageBodySize);
                s_sessionManagerField.SetValue(Connection, SessionManager);
            }

            public RecordingFrameHandler FrameHandler { get; }
            public Connection Connection { get; }
            public SessionManager SessionManager { get; }

            public (ISession Session, Channel Channel) OpenChannel()
            {
                ISession session = SessionManager.Create();
                var channel = new Channel(session, _channelOptions);
                return (session, channel);
            }

            public Task DeliverMethodFrameAsync<T>(ushort channelNumber, T method)
                where T : struct, IOutgoingAmqpMethod
            {
                byte[] buffer = new byte[Framing.Method.FrameSize + method.GetRequiredBufferSize()];
                int written = Framing.Method.WriteTo(buffer, channelNumber, ref method);
                return DeliverRawFrameAsync(buffer, written);
            }

            public Task DeliverHeaderFrameAsync(ushort channelNumber, int bodyLength)
            {
                IAmqpHeader header = new BasicProperties();
                byte[] buffer = new byte[Framing.Header.FrameSize + header.GetRequiredBufferSize()];
                int written = Framing.Header.WriteTo(buffer, channelNumber, ref header, bodyLength);
                return DeliverRawFrameAsync(buffer, written);
            }

            public Task DeliverBodyFrameAsync(ushort channelNumber, ReadOnlySpan<byte> body)
            {
                byte[] buffer = new byte[Framing.BodySegment.FrameSize + body.Length];
                int written = Framing.BodySegment.WriteTo(buffer, channelNumber, body);
                return DeliverRawFrameAsync(buffer, written);
            }

            private Task DeliverRawFrameAsync(byte[] buffer, int written)
            {
                var sequence = new ReadOnlySequence<byte>(buffer, 0, written);
                var frame = new InboundFrame();
                Assert.True(InboundFrame.TryReadFrame(ref sequence, ConnectionFactory.DefaultMaxInboundMessageBodySize, frame));
                return (Task)s_processFrameMethod.Invoke(Connection, new object[] { frame, CancellationToken.None })!;
            }

            private static ConnectionConfig CreateConfig(ushort channelMax)
                => new ConnectionConfig(
                    virtualHost: "/",
                    userName: "guest",
                    password: "guest",
                    credentialsProvider: null,
                    authMechanisms: Array.Empty<IAuthMechanismFactory>(),
                    clientProperties: new Dictionary<string, object?>(),
                    clientProvidedName: null,
                    maxChannelCount: channelMax,
                    maxFrameSize: 0,
                    maxInboundMessageBodySize: ConnectionFactory.DefaultMaxInboundMessageBodySize,
                    topologyRecoveryEnabled: false,
                    topologyRecoveryFilter: new TopologyRecoveryFilter(),
                    topologyRecoveryExceptionHandler: new TopologyRecoveryExceptionHandler(),
                    networkRecoveryInterval: TimeSpan.FromSeconds(5),
                    heartbeatInterval: TimeSpan.Zero,
                    continuationTimeout: TimeSpan.FromSeconds(5),
                    handshakeContinuationTimeout: TimeSpan.FromSeconds(5),
                    requestedConnectionTimeout: TimeSpan.FromSeconds(5),
                    consumerDispatchConcurrency: 1,
                    tracingOptions: null,
                    frameHandlerFactoryAsync: (_, __) => throw new NotSupportedException("not connected in this test"));
        }

        private sealed class RecordingFrameHandler : IFrameHandler
        {
            public Exception? WriteException { get; set; }

            public AmqpTcpEndpoint Endpoint { get; } = new AmqpTcpEndpoint("localhost");
            public EndPoint LocalEndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 1);
            public int LocalPort => 1;
            public EndPoint RemoteEndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 5672);
            public int RemotePort => 5672;
            public TimeSpan ReadTimeout { set { } }
            public TimeSpan WriteTimeout { set { } }
            public Exception? WriteLoopException => null;

            public ValueTask CloseAsync(CancellationToken cancellationToken) => default;
            public void CloseSocket() { }
            public ValueTask ReadFrameAsync(InboundFrame frame, CancellationToken cancellationToken) => throw new NotSupportedException();
            public bool TryReadFrame(InboundFrame frame) => false;
            public ValueTask SendProtocolHeaderAsync(CancellationToken cancellationToken) => default;

            public ValueTask WriteAsync(OutgoingFrame frames, CancellationToken cancellationToken)
            {
                frames.Dispose();
                if (WriteException is not null)
                {
                    return new ValueTask(Task.FromException(WriteException));
                }

                return default;
            }
        }
    }
}
