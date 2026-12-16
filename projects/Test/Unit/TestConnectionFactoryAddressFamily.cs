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
using System.Net.Sockets;
using System.Threading.Tasks;
using RabbitMQ.Client;
using Xunit;

namespace Test.Unit
{
    public class TestConnectionFactoryAddressFamily
    {
        [Fact]
        public void TheEndpointCarriesTheFactorysAddressFamily_GH643()
        {
            var cf = new ConnectionFactory { AddressFamily = AddressFamily.InterNetwork };

            Assert.Equal(AddressFamily.InterNetwork, cf.Endpoint.AddressFamily);
        }

        [Fact]
        public void AssigningAnEndpointSetsTheFactorysAddressFamily_GH643()
        {
            var cf = new ConnectionFactory
            {
                Endpoint = new AmqpTcpEndpoint("broker") { AddressFamily = AddressFamily.InterNetworkV6 }
            };

            Assert.Equal(AddressFamily.InterNetworkV6, cf.AddressFamily);
            Assert.Equal(AddressFamily.InterNetworkV6, cf.Endpoint.AddressFamily);
        }

        [Fact]
        public void AssigningAnEndpointWhoseFamilyWasNotSetKeepsTheFactorysAddressFamily_GH643()
        {
            var cf = new ConnectionFactory
            {
                AddressFamily = AddressFamily.InterNetwork,
                Endpoint = new AmqpTcpEndpoint("broker")
            };

            Assert.Equal(AddressFamily.InterNetwork, cf.AddressFamily);
        }

        [Fact]
        public void AnEndpointWhoseDefaultFamilyWasWrittenBackKeepsTheFactorysAddressFamily_GH643()
        {
            var cf = new ConnectionFactory { AddressFamily = AddressFamily.InterNetwork };
            var endpoint = new AmqpTcpEndpoint("broker");
            // As the configuration binder does.
            endpoint.AddressFamily = endpoint.AddressFamily;

            cf.Endpoint = endpoint;

            Assert.Equal(AddressFamily.InterNetwork, cf.AddressFamily);
        }

        [Fact]
        public async Task EndpointsBuiltFromHostNamesCarryTheFactorysAddressFamily_GH643()
        {
            var resolved = new List<AmqpTcpEndpoint>();
            var cf = new ConnectionFactory
            {
                AddressFamily = AddressFamily.InterNetwork,
                EndpointResolverFactory = endpoints =>
                {
                    resolved.AddRange(endpoints);
                    throw new InvalidOperationException("stop before connecting");
                }
            };

            await Assert.ThrowsAnyAsync<Exception>(() => cf.CreateConnectionAsync(new[] { "broker-a", "broker-b" }));

            Assert.Equal(2, resolved.Count);
            Assert.All(resolved, e => Assert.Equal(AddressFamily.InterNetwork, e.AddressFamily));
        }
    }
}
