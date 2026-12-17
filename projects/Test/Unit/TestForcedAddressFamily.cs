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
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Impl;
using Xunit;

namespace Test.Unit
{
    public class TestForcedAddressFamily
    {
        private static readonly IPAddress[] s_bothFamilies = { IPAddress.IPv6Loopback, IPAddress.Loopback };

        [Fact]
        public async Task AnEndpointForcedToIPv6FailsWhenItsIPv6ConnectFails_GH2172()
        {
            var families = new List<AddressFamily>();
            var endpoint = new AmqpTcpEndpoint("localhost") { AddressFamily = AddressFamily.InterNetworkV6 };

            await Assert.ThrowsAsync<ConnectFailureException>(() =>
                SocketFactory.OpenAsync(s_bothFamilies, endpoint, IPv6RefusedSocketFactory(families),
                    TimeSpan.FromSeconds(5), CancellationToken.None));

            Assert.Equal(new[] { AddressFamily.InterNetworkV6 }, families);
        }

        [Fact]
        public async Task AnUnforcedEndpointFallsBackToIPv4WhenItsIPv6ConnectFails_GH2172()
        {
            var families = new List<AddressFamily>();
            var endpoint = new AmqpTcpEndpoint("localhost") { AddressFamily = AddressFamily.Unspecified };

            using ITcpClient client = await SocketFactory.OpenAsync(s_bothFamilies, endpoint, IPv6RefusedSocketFactory(families),
                TimeSpan.FromSeconds(5), CancellationToken.None);

            AddressFamily[] expected = Socket.OSSupportsIPv6
                ? new[] { AddressFamily.InterNetworkV6, AddressFamily.InterNetwork }
                : new[] { AddressFamily.InterNetwork };
            Assert.Equal(expected, families);
        }

        private static Func<AddressFamily, ITcpClient> IPv6RefusedSocketFactory(List<AddressFamily> families)
            => family =>
            {
                families.Add(family);
                return new FakeTcpClient(family);
            };

        private sealed class FakeTcpClient : ITcpClient
        {
            private readonly AddressFamily _family;

            public FakeTcpClient(AddressFamily family) => _family = family;

            public bool Connected => false;

            public TimeSpan ReceiveTimeout { get; set; }

            public Socket Client => throw new NotSupportedException();

            public Task ConnectAsync(IPAddress host, int port, CancellationToken cancellationToken = default)
                => _family == AddressFamily.InterNetworkV6
                    ? Task.FromException(new SocketException((int)SocketError.ConnectionRefused))
                    : Task.CompletedTask;

            public NetworkStream GetStream() => throw new NotSupportedException();

            public void Close()
            {
            }

            public void Dispose()
            {
            }
        }
    }
}
