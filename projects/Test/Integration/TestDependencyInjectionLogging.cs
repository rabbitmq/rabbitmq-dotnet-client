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
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;
using Xunit.Abstractions;

namespace Test.Integration
{
    public class TestDependencyInjectionLogging
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

        private readonly Util _util;
        private readonly FakeLogCollector _logs = new FakeLogCollector();

        public TestDependencyInjectionLogging(ITestOutputHelper output)
        {
            _util = new Util(output);
        }

        [Fact]
        public async Task InstanceRegistrationDoesNotLog()
        {
            await using ServiceProvider provider = LoggingServices()
                .AddSingleton<IConnectionFactory>(new ConnectionFactory())
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredService<IConnectionFactory>());

            Assert.Empty(_logs.GetSnapshot());
        }

        [Fact]
        public async Task DelegateRegistrationWithoutLoggerFactoryDoesNotLog()
        {
            await using ServiceProvider provider = LoggingServices()
                .AddSingleton<IConnectionFactory>(_ => new ConnectionFactory())
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredService<IConnectionFactory>());

            Assert.Empty(_logs.GetSnapshot());
        }

        [Fact]
        public async Task TypeRegistrationDoesNotLog()
        {
            await using ServiceProvider provider = LoggingServices()
                .AddSingleton<IConnectionFactory, ConnectionFactory>()
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredService<IConnectionFactory>());

            Assert.Empty(_logs.GetSnapshot());
        }

        [Fact]
        public async Task DelegateRegistrationWithLoggerFactoryLogs()
        {
            await using ServiceProvider provider = LoggingServices()
                .AddSingleton<IConnectionFactory>(CreateFactory)
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredService<IConnectionFactory>());

            AssertRecoveryWasLogged(connections: 1);
        }

        [Fact]
        public async Task OptionalLoggerFactoryWithoutLoggingDoesNotLog()
        {
            await using ServiceProvider provider = new ServiceCollection()
                .AddSingleton<IConnectionFactory>(sp => new ConnectionFactory { LoggerFactory = sp.GetService<ILoggerFactory>() })
                .BuildServiceProvider();

            var factory = (ConnectionFactory)provider.GetRequiredService<IConnectionFactory>();
            Assert.Null(factory.LoggerFactory);
            await ConnectAndRecoverAsync(factory);
        }

        [Fact]
        public async Task KeyedFactoriesBothLog()
        {
            await using ServiceProvider provider = LoggingServices()
                .AddKeyedSingleton<IConnectionFactory>("first", (sp, _) => CreateFactory(sp))
                .AddKeyedSingleton<IConnectionFactory>("second", (sp, _) => CreateFactory(sp))
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredKeyedService<IConnectionFactory>("first"));
            AssertRecoveryWasLogged(connections: 1);
            await ConnectAndRecoverAsync(provider.GetRequiredKeyedService<IConnectionFactory>("second"));
            AssertRecoveryWasLogged(connections: 2);
        }

        [Fact]
        public async Task ConnectionRegisteredAsSingletonLogs()
        {
            string name = Guid.NewGuid().ToString();
            await using ServiceProvider provider = LoggingServices()
                .AddSingleton<IConnectionFactory>(CreateFactory)
                .AddSingleton(sp => sp.GetRequiredService<IConnectionFactory>()
                    .CreateConnectionAsync(name).GetAwaiter().GetResult())
                .BuildServiceProvider();

            await RecoverAsync(provider.GetRequiredService<IConnection>(), name);

            AssertRecoveryWasLogged(connections: 1);
        }

        [Fact]
        public async Task NullLoggerFactoryDoesNotLog()
        {
            await using ServiceProvider provider = LoggingServices()
                .AddSingleton<IConnectionFactory>(_ => new ConnectionFactory { LoggerFactory = NullLoggerFactory.Instance })
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredService<IConnectionFactory>());

            Assert.Empty(_logs.GetSnapshot());
        }

        [Fact]
        public async Task LoggingProviderThatPublishesDoesNotRecurseOrHang()
        {
            await using var publishing = await PublishingLoggerProvider.CreateAsync();
            await using ServiceProvider provider = LoggingServices()
                .AddLogging(b => b.AddProvider(publishing))
                .AddSingleton<IConnectionFactory>(CreateFactory)
                .BuildServiceProvider();

            await ConnectAndRecoverAsync(provider.GetRequiredService<IConnectionFactory>()).WaitAsync(s_timeout);

            AssertRecoveryWasLogged(connections: 1);
            uint published = await publishing.MessageCountAsync();
            Assert.True(published > 0);
            Assert.Equal(_logs.Count, (int)published);
        }

        [Fact]
        public async Task CategoryFilterLimitsTheLogToWarningsAndErrors()
        {
            await using ServiceProvider provider = new ServiceCollection()
                .AddLogging(b => b.AddProvider(new FakeLoggerProvider(_logs)).AddFilter("RabbitMQ.Client", LogLevel.Warning))
                .AddSingleton<IConnectionFactory>(CreateFactory)
                .BuildServiceProvider();

            var factory = (ConnectionFactory)provider.GetRequiredService<IConnectionFactory>();
            string name = Guid.NewGuid().ToString();
            var resolver = new FailingOnceResolver();
            await using IConnection connection = await factory.CreateConnectionAsync(resolver, name);
            resolver.FailNext = true;
            await RecoverAsync(connection, name);

            Assert.Contains(_logs.GetSnapshot(), e => e.Id.Name == "ConnectionRecoveryFailed");
            Assert.All(_logs.GetSnapshot(), e => Assert.True(e.Level >= LogLevel.Warning, e.ToString()));
        }

        [Fact]
        public void ConfigurationBinderCreatesAndBindsTheFactory()
        {
            IConfigurationSection section = Settings();

            ConnectionFactory created = section.Get<ConnectionFactory>();
            var existing = new ConnectionFactory();
            section.Bind(existing);

            AssertSettings(created);
            AssertSettings(existing);
        }

        [Fact]
        public void OptionsCreateTheFactory()
        {
            IServiceCollection services = LoggingServices();
            services.Configure<ConnectionFactory>(Settings());
            using ServiceProvider provider = services.BuildServiceProvider();

            AssertSettings(provider.GetRequiredService<IOptions<ConnectionFactory>>().Value);
        }

        [Fact]
        public void PostConfigureSetsTheLoggerFactory()
        {
            IServiceCollection services = LoggingServices();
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

        private IServiceCollection LoggingServices() => new ServiceCollection().AddLogging(b => b.AddProvider(new FakeLoggerProvider(_logs)));

        private static IConnectionFactory CreateFactory(IServiceProvider provider) =>
            new ConnectionFactory { LoggerFactory = provider.GetRequiredService<ILoggerFactory>() };

        private async Task ConnectAndRecoverAsync(IConnectionFactory factory)
        {
            ((ConnectionFactory)factory).NetworkRecoveryInterval = TimeSpan.FromSeconds(1);
            string name = Guid.NewGuid().ToString();
            await using IConnection connection = await factory.CreateConnectionAsync(name);
            await RecoverAsync(connection, name);
            await connection.CloseAsync();
        }

        private async Task RecoverAsync(IConnection connection, string name)
        {
            var recovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.RecoverySucceededAsync += (_, _) =>
            {
                recovered.TrySetResult(true);
                return Task.CompletedTask;
            };
            await _util.CloseConnectionAsync(name);
            await recovered.Task.WaitAsync(s_timeout);
            Assert.True(connection.IsOpen);
        }

        // Each connection is established twice: at first and by recovery.
        private void AssertRecoveryWasLogged(int connections)
        {
            Assert.Equal(2 * connections, _logs.CountOf("ConnectionEstablished"));
            Assert.Equal(connections, _logs.CountOf("ConnectionClosedByBroker"));
            Assert.Equal(connections, _logs.CountOf("RecoveryStarted"));
            Assert.Equal(connections, _logs.CountOf("RecoverySucceeded"));
            Assert.All(_logs.GetSnapshot(), e => Assert.Equal("RabbitMQ.Client", e.Category));
        }

        // Fails one recovery attempt, so there is an error to log.
        private sealed class FailingOnceResolver : IEndpointResolver
        {
            public bool FailNext { get; set; }

            public IEnumerable<AmqpTcpEndpoint> All()
            {
                if (FailNext)
                {
                    FailNext = false;
                    return new[] { new AmqpTcpEndpoint("localhost", 1) };
                }

                return new[] { new AmqpTcpEndpoint("localhost") };
            }
        }

        private sealed class PublishingLoggerProvider : ILoggerProvider, ILogger, IAsyncDisposable
        {
            private readonly IConnection _connection;
            private readonly IChannel _channel;
            private readonly string _queue;

            private PublishingLoggerProvider(IConnection connection, IChannel channel, string queue)
            {
                _connection = connection;
                _channel = channel;
                _queue = queue;
            }

            public static async Task<PublishingLoggerProvider> CreateAsync()
            {
                IConnection connection = await new ConnectionFactory().CreateConnectionAsync();
                IChannel channel = await connection.CreateChannelAsync();
                QueueDeclareOk queue = await channel.QueueDeclareAsync(exclusive: true);
                return new PublishingLoggerProvider(connection, channel, queue.QueueName);
            }

            public async Task<uint> MessageCountAsync() => await _channel.MessageCountAsync(_queue);

            public ILogger CreateLogger(string categoryName) =>
                categoryName == "RabbitMQ.Client" ? this : NullLogger.Instance;

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                byte[] body = Encoding.UTF8.GetBytes(formatter(state, exception));
                _channel.BasicPublishAsync("", _queue, body).AsTask().GetAwaiter().GetResult();
            }

            public void Dispose()
            {
            }

            public async ValueTask DisposeAsync()
            {
                await _channel.DisposeAsync();
                await _connection.DisposeAsync();
            }
        }
    }
}
