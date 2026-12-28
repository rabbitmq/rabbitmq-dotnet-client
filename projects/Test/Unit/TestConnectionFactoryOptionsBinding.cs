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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Xunit;

namespace Test.Unit
{
    public class TestConnectionFactoryOptionsBinding
    {
        [Fact]
        public void ConfigurationBinderCreatesAndBindsTheFactory_GH357()
        {
            IConfigurationSection section = Settings();

            ConnectionFactory created = section.Get<ConnectionFactory>();
            var existing = new ConnectionFactory();
            section.Bind(existing);

            AssertSettings(created);
            AssertSettings(existing);
        }

        [Fact]
        public void OptionsCreateTheFactory_GH357()
        {
            IServiceCollection services = new ServiceCollection().AddLogging();
            services.Configure<ConnectionFactory>(Settings());
            using ServiceProvider provider = services.BuildServiceProvider();

            AssertSettings(provider.GetRequiredService<IOptions<ConnectionFactory>>().Value);
        }

        [Fact]
        public void PostConfigureSetsTheLoggerFactory_GH357()
        {
            IServiceCollection services = new ServiceCollection().AddLogging();
            services.AddOptions<ConnectionFactory>()
                .PostConfigure<ILoggerFactory>((factory, loggerFactory) => factory.LoggerFactory = loggerFactory);
            using ServiceProvider provider = services.BuildServiceProvider();

            Assert.Same(provider.GetRequiredService<ILoggerFactory>(),
                provider.GetRequiredService<IOptions<ConnectionFactory>>().Value.LoggerFactory);
        }

        private static IConfigurationSection Settings()
        {
            return new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RabbitMQ:HostName"] = "rabbit.example",
                    ["RabbitMQ:Port"] = "5673",
                    ["RabbitMQ:UserName"] = "someone",
                    ["RabbitMQ:RequestedHeartbeat"] = "00:00:30"
                })
                .Build()
                .GetSection("RabbitMQ");
        }

        private static void AssertSettings(ConnectionFactory factory)
        {
            Assert.Equal("rabbit.example", factory.HostName);
            Assert.Equal(5673, factory.Port);
            Assert.Equal("someone", factory.UserName);
            Assert.Equal(TimeSpan.FromSeconds(30), factory.RequestedHeartbeat);
            Assert.Null(factory.LoggerFactory);
        }
    }
}
