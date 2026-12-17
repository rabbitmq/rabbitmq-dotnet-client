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
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Impl;

namespace RabbitMQ.Client
{
    /// <summary>Main entry point to the RabbitMQ .NET AMQP client
    ///API. Constructs <see cref="IConnection"/> instances.</summary>
    /// <remarks>
    /// <para>
    /// A simple example of connecting to a broker:
    /// </para>
    /// <example><code>
    ///     ConnectionFactory factory = new ConnectionFactory();
    ///     //
    ///     // The next five lines are optional:
    ///     factory.UserName = ConnectionFactory.DefaultUser;
    ///     factory.Password = ConnectionFactory.DefaultPass;
    ///     factory.VirtualHost = ConnectionFactory.DefaultVHost;
    ///     factory.HostName = hostName;
    ///     factory.Port     = AmqpTcpEndpoint.UseDefaultPort;
    ///     factory.MaxInboundMessageBodySize = 512 * 1024 * 1024;
    ///     //
    ///     IConnection conn = factory.CreateConnection();
    ///     //
    ///     IChannel ch = conn.CreateChannel();
    ///     //
    ///     // ... use ch's IChannel methods ...
    ///     //
    ///     ch.Close(Constants.ReplySuccess, "Closing the channel");
    ///     conn.Close(Constants.ReplySuccess, "Closing the connection");
    /// </code></example>
    /// <para>
    ///The same example, written more compactly with AMQP URIs:
    /// </para>
    /// <example><code>
    ///     ConnectionFactory factory = new ConnectionFactory();
    ///     factory.Uri = new Uri("amqp://localhost");
    ///     IConnection conn = factory.CreateConnection();
    ///     ...
    /// </code></example>
    /// <para>
    /// Please see also the API overview and tutorial in the User Guide.
    /// </para>
    /// <para>
    ///Note that the Uri property takes a string representation of an
    ///AMQP URI.  Omitted URI parts will take default values.  The
    ///host part of the URI cannot be omitted and URIs of the form
    ///"amqp://foo/" (note the trailing slash) also represent the
    ///default virtual host.  The latter issue means that virtual
    ///hosts with an empty name are not addressable. </para></remarks>
    public sealed class ConnectionFactory : ConnectionFactoryBase, IConnectionFactory
    {
        /// <summary>
        /// Default value for the desired maximum channel number. Default: 2047.
        /// </summary>
        public const ushort DefaultChannelMax = 2047;

        /// <summary>
        /// Default value for connection attempt timeout.
        /// </summary>
        public static readonly TimeSpan DefaultConnectionTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Default value for the desired maximum frame size. Default is 0 ("no limit").
        /// </summary>
        public const uint DefaultFrameMax = 0;

        /// <summary>
        /// Default value for <code>ConnectionFactory</code>'s <code>MaxInboundMessageBodySize</code>.
        /// </summary>
        public const uint DefaultMaxInboundMessageBodySize = 1_048_576 * 64;

        /// <summary>
        /// Default value for desired heartbeat interval. Default is 60 seconds,
        /// TimeSpan.Zero means "heartbeats are disabled".
        /// </summary>
        public static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Default password (value: "guest").
        /// </summary>
        public const string DefaultPass = "guest";

        /// <summary>
        /// Default user name (value: "guest").
        /// </summary>
        public const string DefaultUser = "guest";

        /// <summary>
        /// Default virtual host (value: "/").
        /// </summary>
        public const string DefaultVHost = "/";

        /// <summary>
        /// TLS versions enabled by default: TLSv1.2, v1.1, v1.0.
        /// </summary>
        public static SslProtocols DefaultAmqpUriSslProtocols { get; set; } = SslProtocols.None;

        /// <summary>
        /// The AMQP URI SSL protocols.
        /// </summary>
        public SslProtocols AmqpUriSslProtocols { get; set; } = DefaultAmqpUriSslProtocols;

        /// <summary>
        ///  Default SASL auth mechanisms to use.
        /// </summary>
        public static readonly IEnumerable<IAuthMechanismFactory> DefaultAuthMechanisms = new[] { new PlainMechanismFactory() };

        /// <summary>
        ///  SASL auth mechanisms to use.
        /// </summary>
        public IEnumerable<IAuthMechanismFactory> AuthMechanisms { get; set; } = DefaultAuthMechanisms;

        /// <summary>
        /// Address family used by default.
        /// Use <see cref="System.Net.Sockets.AddressFamily.InterNetwork" /> to force to IPv4.
        /// Use <see cref="System.Net.Sockets.AddressFamily.InterNetworkV6" /> to force to IPv6.
        /// Or use <see cref="System.Net.Sockets.AddressFamily.Unknown" /> to attempt both IPv6 and IPv4.
        /// </summary>
        /// <remarks>
        /// A factory whose <see cref="AddressFamily"/> was assigned another value, directly or through
        /// <see cref="Endpoint"/>, uses that value instead.
        /// </remarks>
        public static System.Net.Sockets.AddressFamily DefaultAddressFamily { get; set; }

        // An int, not a Nullable, so a read cannot tear against a concurrent set.
        private const int AddressFamilyUnset = int.MinValue;
        private int _addressFamily = AddressFamilyUnset;

        /// <summary>
        /// Address family of the endpoints this factory builds: <see cref="Endpoint"/>, and the endpoints
        /// <see cref="CreateConnectionAsync(IEnumerable{string}, string?, CancellationToken)"/> builds from host names.
        /// </summary>
        /// <remarks>
        /// Until assigned a value other than <see cref="DefaultAddressFamily"/>, this returns
        /// <see cref="DefaultAddressFamily"/> as it is when read. Assigning an <see cref="Endpoint"/> whose
        /// <see cref="AmqpTcpEndpoint.AddressFamily"/> was so assigned replaces this value; assigning any
        /// other endpoint leaves it unchanged.
        /// <see cref="Endpoint"/> returns a new endpoint on each read, so setting <c>Endpoint.AddressFamily</c>
        /// has no effect on this factory; set this property instead. Endpoints passed to
        /// <c>CreateConnectionAsync</c> or returned by an <see cref="IEndpointResolver"/> keep their own.
        /// </remarks>
        public System.Net.Sockets.AddressFamily AddressFamily
        {
            get
            {
                int addressFamily = _addressFamily;
                return addressFamily == AddressFamilyUnset ? DefaultAddressFamily : (System.Net.Sockets.AddressFamily)addressFamily;
            }
            set
            {
                // The configuration binder writes back every property it reads, so assigning the
                // default must not stop the factory following it. #643.
                if (_addressFamily != AddressFamilyUnset || value != DefaultAddressFamily)
                {
                    _addressFamily = (int)value;
                }
            }
        }

        private AmqpTcpEndpoint WithOwnAddressFamily(AmqpTcpEndpoint endpoint)
        {
            int addressFamily = _addressFamily;
            if (addressFamily != AddressFamilyUnset)
            {
                endpoint.AddressFamily = (System.Net.Sockets.AddressFamily)addressFamily;
            }
            return endpoint;
        }

        /// <summary>
        /// Set to false to disable automatic connection recovery.
        /// Defaults to true.
        /// </summary>
        public bool AutomaticRecoveryEnabled { get; set; } = true;

        /// <summary>
        /// Set to a value greater than one to enable concurrent processing. For a concurrency greater than one <see cref="IAsyncBasicConsumer"/>
        /// will be offloaded to the worker thread pool so it is important to choose the value for the concurrency wisely to avoid thread pool overloading.
        /// <see cref="IAsyncBasicConsumer"/> can handle concurrency much more efficiently due to the non-blocking nature of the consumer.
        /// Defaults to 1.
        /// </summary>
        /// <remarks>For concurrency greater than one this removes the guarantee that consumers handle messages in the order they receive them.
        /// In addition to that consumers need to be thread/concurrency safe.
        /// <para>
        /// A value of 0 is treated as 1. Zero would leave a channel's consumer dispatcher with no
        /// worker at all, so consumers would register successfully and never receive anything.
        /// </para></remarks>
        public ushort ConsumerDispatchConcurrency { get; set; } = Constants.DefaultConsumerDispatchConcurrency;

        /// <summary>
        /// Tracing configuration for connections created by this factory: the span-shaping options
        /// and the trace-context propagator.
        /// </summary>
        /// <remarks>
        /// Each connection copies this when it is created and keeps the copy across recovery, so later
        /// changes, to this property or to the instance, affect only connections created afterwards.
        /// Two factories can be configured differently. Setting this is
        /// preferred over the deprecated statics on <see cref="RabbitMQActivitySource"/>, because the
        /// configuration then applies to this factory's connections rather than to every connection in
        /// the process.
        /// <para>
        /// When left <see langword="null"/> (the default), a connection reads the process-wide default
        /// held by <see cref="RabbitMQActivitySource"/> instead, at each operation, as it does for any
        /// member a non-null instance leaves <see langword="null"/>. To fill this in with OpenTelemetry's propagation, call
        /// <c>UseOpenTelemetryTracing</c> on the factory from the <c>RabbitMQ.Client.OpenTelemetry</c>
        /// package.
        /// </para>
        /// </remarks>
        public ConnectionTracingOptions? TracingOptions { get; set; }

        /// <summary>The host to connect to.</summary>
        public string HostName { get; set; } = "localhost";

        /// <summary>
        /// Amount of time client will wait for before re-trying  to recover connection.
        /// </summary>
        public TimeSpan NetworkRecoveryInterval { get; set; } = TimeSpan.FromSeconds(5);

        private TimeSpan _handshakeContinuationTimeout = Constants.DefaultHandshakeContinuationTimeout;
        private TimeSpan _continuationTimeout = Constants.DefaultContinuationTimeout;

        // just here to hold the value that was set through the setter
        private string? _clientProvidedName;

        /// <summary>
        /// Amount of time protocol handshake operations are allowed to take before
        /// timing out.
        /// </summary>
        public TimeSpan HandshakeContinuationTimeout
        {
            get { return _handshakeContinuationTimeout; }
            set { _handshakeContinuationTimeout = value; }
        }

        /// <summary>
        /// Amount of time protocol operations (e.g. <code>queue.declare</code>) are allowed to take before
        /// timing out.
        /// </summary>
        /// <remarks>
        /// Completes as <b>cancelled</b>, not as a <see cref="System.TimeoutException"/> as in 6.x.
        /// See <see cref="IConnectionFactory.ContinuationTimeout"/>.
        /// </remarks>
        public TimeSpan ContinuationTimeout
        {
            get { return _continuationTimeout; }
            set { _continuationTimeout = value; }
        }

        /// <summary>
        /// Factory function for creating the <see cref="IEndpointResolver"/>
        /// used to generate a list of endpoints for the ConnectionFactory
        /// to try in order.
        /// The default value creates an instance of the <see cref="DefaultEndpointResolver"/>
        /// using the list of endpoints passed in. The DefaultEndpointResolver shuffles the
        /// provided list each time it is requested.
        /// </summary>
        public Func<IEnumerable<AmqpTcpEndpoint>, IEndpointResolver> EndpointResolverFactory { get; set; } =
            endpoints => new DefaultEndpointResolver(endpoints);

        /// <summary>
        /// The port to connect on. <see cref="AmqpTcpEndpoint.UseDefaultPort"/>
        ///  indicates the default for the protocol should be used.
        /// </summary>
        public int Port { get; set; } = AmqpTcpEndpoint.UseDefaultPort;

        /// <summary>
        /// Timeout setting for connection attempts.
        /// </summary>
        public TimeSpan RequestedConnectionTimeout { get; set; } = DefaultConnectionTimeout;

        /// <summary>
        /// Timeout setting for socket read operations.
        /// </summary>
        public TimeSpan SocketReadTimeout { get; set; } = DefaultConnectionTimeout;

        /// <summary>
        /// Timeout setting for socket write operations.
        /// </summary>
        public TimeSpan SocketWriteTimeout { get; set; } = DefaultConnectionTimeout;

        internal TimeSpan SocketFlushTimeout { get; set; } = TimeSpan.Zero;

        /// <summary>
        /// TLS options setting.
        /// </summary>
        /// <remarks>
        /// When <see cref="SslOption.Enabled"/> is true, every connection this factory creates uses TLS.
        /// An <see cref="AmqpTcpEndpoint"/> whose own <see cref="AmqpTcpEndpoint.Ssl"/> enables TLS uses its
        /// own options; any other endpoint uses these, and an endpoint without a port then uses 5671.
        /// A connection keeps the options it was created with, including when it recovers; create a new
        /// connection to use different ones. An <see cref="IEndpointResolver"/> passed to
        /// <see cref="CreateConnectionAsync(IEndpointResolver, string?, CancellationToken)"/>, or returned by
        /// <see cref="EndpointResolverFactory"/>, is asked for its endpoints on every recovery, and their
        /// options are read then.
        /// </remarks>
        public SslOption Ssl { get; set; } = new SslOption();

        /// <summary>
        /// Set to false to make automatic connection recovery not recover topology (exchanges, queues, bindings, etc).
        /// Defaults to true.
        /// </summary>
        public bool TopologyRecoveryEnabled { get; set; } = true;

        /// <summary>
        /// Filter to include/exclude entities from topology recovery.
        /// Default filter includes all entities in topology recovery.
        /// </summary>
        public TopologyRecoveryFilter TopologyRecoveryFilter { get; set; } = new TopologyRecoveryFilter();

        /// <summary>
        /// Custom logic for handling topology recovery exceptions that match the specified filters.
        /// </summary>
        public TopologyRecoveryExceptionHandler TopologyRecoveryExceptionHandler { get; set; } = new TopologyRecoveryExceptionHandler();

        /// <summary>
        /// Construct a fresh instance, with all fields set to their respective defaults.
        /// </summary>
        public ConnectionFactory()
        {
            ClientProperties = new Dictionary<string, object?>(DefaultClientProperties);
        }

        /// <summary>
        /// Connection endpoint.
        /// </summary>
        /// <remarks>
        /// The endpoint this returns shares this factory's <see cref="Ssl"/>. Assigning an endpoint whose
        /// <see cref="AmqpTcpEndpoint.Ssl"/> does not enable TLS keeps this factory's <see cref="Ssl"/> when
        /// that enables TLS. To turn TLS off, assign <see cref="Ssl"/> a new <see cref="SslOption"/>.
        /// Assigning an endpoint replaces this factory's <see cref="MaxInboundMessageBodySize"/> with the endpoint's
        /// <see cref="AmqpTcpEndpoint.MaxInboundMessageBodySize"/> when the endpoint was given a limit: by the
        /// constructor that takes one, or by being read from a factory's <see cref="Endpoint"/>. Otherwise this
        /// factory's limit is kept, unless it is 0.
        /// </remarks>
        public AmqpTcpEndpoint Endpoint
        {
            get { return WithOwnAddressFamily(new AmqpTcpEndpoint(HostName, Port, Ssl, MaxInboundMessageBodySize)); }
            set
            {
                // An assigned endpoint never turns the factory's TLS off. GHSA-5wrf-cc49-8x6j.
                if (Ssl is not { Enabled: true } || value.Ssl is { Enabled: true })
                {
                    Ssl = value.Ssl;
                }

                // Unset stays unset, so the port follows the factory's TLS setting from then on. #2175.
                Port = value.PortOrMinusOne;

                HostName = value.HostName;
                if (value.AddressFamilyIsSet)
                {
                    AddressFamily = value.AddressFamily;
                }
                // A zero limit rejects every non-empty body, so any endpoint's limit replaces it. #2129.
                if (value.MaxInboundMessageBodySizeIsSet || MaxInboundMessageBodySize == 0)
                {
                    MaxInboundMessageBodySize = value.MaxInboundMessageBodySize;
                }
            }
        }

        /// <summary>
        /// Dictionary of client properties to be sent to the server.
        /// </summary>
        /// <remarks>
        /// Every connection this factory opens sends these, including on each automatic recovery, so a
        /// <c>ReadOnlyMemory&lt;byte&gt;</c>, <c>Memory&lt;byte&gt;</c> or <c>ArraySegment&lt;byte&gt;</c> value must stay
        /// valid and unchanged until those connections are closed.
        /// </remarks>
        public IDictionary<string, object?> ClientProperties { get; set; }

        private static readonly Dictionary<string, object?> DefaultClientProperties = new Dictionary<string, object?>(5)
        {
            ["product"] = Encoding.UTF8.GetBytes("RabbitMQ"),
            ["version"] = Encoding.UTF8.GetBytes(typeof(ConnectionFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion),
            ["platform"] = Encoding.UTF8.GetBytes(".NET"),
            ["copyright"] = Encoding.UTF8.GetBytes("Copyright (c) 2007-2026 Broadcom."),
            ["information"] = Encoding.UTF8.GetBytes("Licensed under the MPL. See https://www.rabbitmq.com/")
        };

        /// <summary>
        /// Username to use when authenticating to the server.
        /// </summary>
        public string UserName { get; set; } = DefaultUser;

        /// <summary>
        /// Password to use when authenticating to the server.
        /// </summary>
        public string Password { get; set; } = DefaultPass;

        /// <summary>
        /// ICredentialsProvider used to obtain username and password.
        /// </summary>
        public ICredentialsProvider? CredentialsProvider { get; set; }

        /// <summary>
        /// Maximum channel number to ask for.
        /// </summary>
        public ushort RequestedChannelMax { get; set; } = DefaultChannelMax;

        /// <summary>
        /// Frame-max parameter to ask for (in bytes).
        /// </summary>
        public uint RequestedFrameMax { get; set; } = DefaultFrameMax;

        /// <summary>
        /// Heartbeat timeout to use when negotiating with the server.
        /// </summary>
        public TimeSpan RequestedHeartbeat { get; set; } = DefaultHeartbeat;

        /// <summary>
        /// Virtual host to access during this connection.
        /// </summary>
        public string VirtualHost { get; set; } = DefaultVHost;

        /// <summary>
        /// Maximum allowed message size, in bytes, from RabbitMQ.
        /// Corresponds to the <code>ConnectionFactory.DefaultMaxMessageSize</code> setting.
        /// </summary>
        public uint MaxInboundMessageBodySize { get; set; } = DefaultMaxInboundMessageBodySize;

        /// <summary>
        /// The uri to use for the connection.
        /// </summary>
        /// <remarks>
        /// Assigning a URI replaces <see cref="Ssl"/> with a copy of it that carries what the URI states:
        /// the scheme sets <see cref="SslOption.Enabled"/>, and the host sets <see cref="SslOption.ServerName"/>
        /// unless one was set before. A reference to the previous <see cref="SslOption"/> no longer affects
        /// this factory, so configure <see cref="Ssl"/> through this property after assigning the URI.
        /// <para>
        /// As the AMQP URI specification requires, a URI without a port sets <see cref="Port"/> to its
        /// scheme's default, 5672 for <c>amqp</c> and 5671 for <c>amqps</c>. A later change to
        /// <see cref="Ssl"/> does not change the port, so set <see cref="Port"/> as well when enabling or
        /// disabling TLS after assigning the URI. Microsoft.Extensions.Configuration.Binder assigns this
        /// property after <see cref="Port"/>, so when a configuration sets <c>Uri</c>, put the port in the
        /// URI; a separate <c>Port</c> setting is overwritten.
        /// </para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// The URI uses the <c>amqp</c> scheme and <see cref="Ssl"/> enables TLS. To connect without TLS,
        /// assign <see cref="Ssl"/> a new <see cref="SslOption"/> first.
        /// </exception>
        public Uri Uri
        {
            get { return GetUri(); }
            set { SetUri(value); }
        }

        /// <summary>
        /// Default client provided name to be used for connections.
        /// </summary>
        public string? ClientProvidedName
        {
            get => _clientProvidedName;
            set
            {
                _clientProvidedName = EnsureClientProvidedNameLength(value);
            }
        }

        /// <summary>
        /// Given a list of mechanism names supported by the server, select a preferred mechanism,
        ///  or null if we have none in common.
        /// </summary>
        public IAuthMechanismFactory? AuthMechanismFactory(IEnumerable<string> argServerMechanismNames)
        {
            string[] serverMechanismNames = argServerMechanismNames.ToArray();

            // Our list is in order of preference, the server one is not.
            IAuthMechanismFactory[] authMechanisms = AuthMechanisms.ToArray();

            for (int index = 0; index < authMechanisms.Length; index++)
            {
                IAuthMechanismFactory factory = authMechanisms[index];
                string factoryName = factory.Name;

                for (int i = 0; i < serverMechanismNames.Length; i++)
                {
                    if (string.Equals(serverMechanismNames[i], factoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        return factory;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Asynchronously create a connection to one of the endpoints provided by the IEndpointResolver
        /// returned by the EndpointResolverFactory. By default the configured
        /// hostname and port are used.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <exception cref="BrokerUnreachableException">
        /// When the configured hostname was not reachable.
        /// </exception>
        public Task<IConnection> CreateConnectionAsync(
            CancellationToken cancellationToken = default)
        {
            return CreateConnectionAsync(ClientProvidedName, cancellationToken);
        }

        /// <summary>
        /// Asynchronously create a connection to one of the endpoints provided by the IEndpointResolver
        /// returned by the EndpointResolverFactory. By default the configured
        /// hostname and port are used.
        /// </summary>
        /// <param name="clientProvidedName">
        /// Application-specific connection name, will be displayed in the management UI
        /// if RabbitMQ server supports it. This value doesn't have to be unique and cannot
        /// be used as a connection identifier, e.g. in HTTP API requests.
        /// This value is supposed to be human-readable.
        /// </param>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <exception cref="BrokerUnreachableException">
        /// When the configured hostname was not reachable.
        /// </exception>
        public Task<IConnection> CreateConnectionAsync(string? clientProvidedName,
            CancellationToken cancellationToken = default)
        {
            return CreateConnectionAsync(new[] { Endpoint }, clientProvidedName, cancellationToken);
        }

        /// <summary>
        /// Asynchronously create a connection using a list of hostnames using the configured port.
        /// By default each hostname is tried in a random order until a successful connection is
        /// found or the list is exhausted using the DefaultEndpointResolver.
        /// The selection behavior can be overridden by configuring the EndpointResolverFactory.
        /// </summary>
        /// <param name="hostnames">
        /// List of hostnames to use for the initial
        /// connection and recovery.
        /// </param>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <returns>Open connection</returns>
        /// <exception cref="BrokerUnreachableException">
        /// When no hostname was reachable.
        /// </exception>
        public Task<IConnection> CreateConnectionAsync(IEnumerable<string> hostnames,
            CancellationToken cancellationToken = default)
        {
            return CreateConnectionAsync(hostnames, ClientProvidedName, cancellationToken);
        }

        /// <summary>
        /// Asynchronously create a connection using a list of hostnames using the configured port.
        /// By default each endpoint is tried in a random order until a successful connection is
        /// found or the list is exhausted.
        /// The selection behavior can be overridden by configuring the EndpointResolverFactory.
        /// </summary>
        /// <param name="hostnames">
        /// List of hostnames to use for the initial
        /// connection and recovery.
        /// </param>
        /// <param name="clientProvidedName">
        /// Application-specific connection name, will be displayed in the management UI
        /// if RabbitMQ server supports it. This value doesn't have to be unique and cannot
        /// be used as a connection identifier, e.g. in HTTP API requests.
        /// This value is supposed to be human-readable.
        /// </param>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <returns>Open connection</returns>
        /// <exception cref="BrokerUnreachableException">
        /// When no hostname was reachable.
        /// </exception>
        public Task<IConnection> CreateConnectionAsync(IEnumerable<string> hostnames, string? clientProvidedName,
            CancellationToken cancellationToken = default)
        {
            List<AmqpTcpEndpoint> endpoints = hostnames.Select(h => WithOwnAddressFamily(new AmqpTcpEndpoint(h, Port, Ssl, MaxInboundMessageBodySize))).ToList();
            return CreateConnectionAsync(endpoints, clientProvidedName, cancellationToken);
        }

        /// <summary>
        /// Asynchronously create a connection using a list of endpoints. By default each endpoint will be tried
        /// in a random order until a successful connection is found or the list is exhausted.
        /// The selection behavior can be overridden by configuring the EndpointResolverFactory.
        /// </summary>
        /// <param name="endpoints">
        /// List of endpoints to use for the initial
        /// connection and recovery. See <see cref="Ssl"/> for the TLS options each endpoint uses.
        /// </param>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <returns>Open connection</returns>
        /// <exception cref="BrokerUnreachableException">
        /// When no hostname was reachable.
        /// </exception>
        public Task<IConnection> CreateConnectionAsync(IEnumerable<AmqpTcpEndpoint> endpoints,
            CancellationToken cancellationToken = default)
        {
            return CreateConnectionAsync(endpoints, ClientProvidedName, cancellationToken);
        }

        /// <summary>
        /// Asynchronously create a connection using a list of endpoints. By default each endpoint will be tried
        /// in a random order until a successful connection is found or the list is exhausted.
        /// The selection behavior can be overridden by configuring the EndpointResolverFactory.
        /// </summary>
        /// <param name="endpoints">
        /// List of endpoints to use for the initial
        /// connection and recovery. See <see cref="Ssl"/> for the TLS options each endpoint uses.
        /// </param>
        /// <param name="clientProvidedName">
        /// Application-specific connection name, will be displayed in the management UI
        /// if RabbitMQ server supports it. This value doesn't have to be unique and cannot
        /// be used as a connection identifier, e.g. in HTTP API requests.
        /// This value is supposed to be human-readable.
        /// </param>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <returns>Open connection</returns>
        /// <exception cref="BrokerUnreachableException">
        /// When no hostname was reachable.
        /// </exception>
        public Task<IConnection> CreateConnectionAsync(IEnumerable<AmqpTcpEndpoint> endpoints, string? clientProvidedName,
            CancellationToken cancellationToken = default)
        {
            // The copies fix each endpoint's host, port and TLS options when the connection is created.
            endpoints = endpoints.Select(e => e is { } endpoint ? endpoint.CloneWithSsl(endpoint.Ssl?.Clone()) : e).ToList();
            return CreateConnectionAsync(EndpointResolverFactory(endpoints), clientProvidedName, cancellationToken);
        }

        /// <summary>
        /// Asynchronously create a connection using an IEndpointResolver.
        /// </summary>
        /// <param name="endpointResolver">
        /// The endpointResolver that returns the endpoints to use for the connection attempt.
        /// See <see cref="Ssl"/> for the TLS options each endpoint uses.
        /// </param>
        /// <param name="clientProvidedName">
        /// Application-specific connection name, will be displayed in the management UI
        /// if RabbitMQ server supports it. This value doesn't have to be unique and cannot
        /// be used as a connection identifier, e.g. in HTTP API requests.
        /// This value is supposed to be human-readable.
        /// </param>
        /// <param name="cancellationToken">Cancellation token for this connection</param>
        /// <returns>Open connection</returns>
        /// <exception cref="BrokerUnreachableException">
        /// When no hostname was reachable.
        /// </exception>
        public async Task<IConnection> CreateConnectionAsync(IEndpointResolver endpointResolver, string? clientProvidedName,
            CancellationToken cancellationToken = default)
        {
            ConnectionConfig config = CreateConfig(clientProvidedName);
            SslOption? factorySsl = Ssl?.Clone();
            endpointResolver = new TlsEndpointResolver(endpointResolver, factorySsl is { Enabled: true } ? factorySsl : null);

            using Activity? connectionActivity = RabbitMQActivitySource.OpenConnection(false);
            try
            {
                if (AutomaticRecoveryEnabled)
                {
                    if (connectionActivity is { IsAllDataRequested: true })
                    {
                        connectionActivity.SetTag(RabbitMQActivitySource.RabbitMQConnectionAutomaticRecovery, true);
                    }

                    return await AutorecoveringConnection.CreateAsync(config, endpointResolver, connectionActivity, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    if (connectionActivity is { IsAllDataRequested: true })
                    {
                        connectionActivity.SetTag(RabbitMQActivitySource.RabbitMQConnectionAutomaticRecovery, false);
                    }

                    IFrameHandler frameHandler = await endpointResolver.SelectOneAsync(CreateFrameHandlerAsync, cancellationToken)
                        .ConfigureAwait(false);
                    connectionActivity?.SetNetworkTags(frameHandler);
                    var c = new Connection(config, frameHandler);
                    return await c.OpenAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Caller-initiated cancellation is not a connection failure.
                throw;
            }
            catch (Exception ex)
            {
                // Every non-caller-cancellation failure surfaces to the caller as
                // BrokerUnreachableException, including a non-caller OperationCanceledException
                // (e.g. a connect timeout). Record that same type on the span so error.type
                // matches what the caller observes rather than splitting one outcome across
                // two buckets. See issue #1967.
                var brokerUnreachableException = new BrokerUnreachableException(ex);
                connectionActivity.SetActivityError(brokerUnreachableException);
                throw brokerUnreachableException;
            }
        }

        private ConnectionConfig CreateConfig(string? clientProvidedName)
        {
            return new ConnectionConfig(
                VirtualHost,
                UserName,
                Password,
                CredentialsProvider,
                AuthMechanisms,
                ClientProperties,
                EnsureClientProvidedNameLength(clientProvidedName),
                RequestedChannelMax,
                RequestedFrameMax,
                MaxInboundMessageBodySize,
                TopologyRecoveryEnabled,
                TopologyRecoveryFilter,
                TopologyRecoveryExceptionHandler,
                NetworkRecoveryInterval,
                RequestedHeartbeat,
                ContinuationTimeout,
                HandshakeContinuationTimeout,
                RequestedConnectionTimeout,
                ConsumerDispatchConcurrency,
                TracingOptions?.Copy(),
                CreateFrameHandlerAsync);
        }

        internal async Task<IFrameHandler> CreateFrameHandlerAsync(
            AmqpTcpEndpoint endpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SocketFrameHandler frameHandler = await SocketFrameHandler.CreateAsync(endpoint, SocketFactory, RequestedConnectionTimeout, cancellationToken)
                .ConfigureAwait(false);
            return ConfigureFrameHandler(frameHandler);
        }

        private IFrameHandler ConfigureFrameHandler(IFrameHandler fh)
        {
            // FUTURE: add user-provided configurator, like in the Java client
            fh.ReadTimeout = RequestedHeartbeat;
            fh.WriteTimeout = RequestedHeartbeat;

            if (SocketReadTimeout > RequestedHeartbeat)
            {
                fh.ReadTimeout = SocketReadTimeout;
            }

            if (SocketWriteTimeout > RequestedHeartbeat)
            {
                fh.WriteTimeout = SocketWriteTimeout;
            }

            if (SocketFlushTimeout != default && fh is SocketFrameHandler sfh)
            {
                sfh.FlushTimeout = SocketFlushTimeout;
            }

            return fh;
        }

        private Uri GetUri()
        {
            var builder = new UriBuilder();

            if (Ssl.Enabled)
            {
                builder.Scheme = "amqps";
            }
            else
            {
                builder.Scheme = "amqp";
            }

            builder.Host = HostName;

            builder.Port = Endpoint.Port;

            if (false == string.IsNullOrEmpty(UserName))
            {
                builder.UserName = Uri.EscapeDataString(UserName);
            }

            if (false == string.IsNullOrEmpty(Password))
            {
                builder.Password = Uri.EscapeDataString(Password);
            }

            if (false == string.IsNullOrEmpty(VirtualHost))
            {
                builder.Path = Uri.EscapeDataString(VirtualHost);
            }

            return builder.Uri;
        }

        private void SetUri(Uri uri)
        {
            bool tls;
            if (string.Equals("amqp", uri.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                tls = false;
            }
            else if (string.Equals("amqps", uri.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                tls = true;
            }
            else
            {
                throw new ArgumentException($"Wrong scheme in AMQP URI: {uri.Scheme}");
            }

            /* C# automatically changes URIs into a canonical form
               that has at least the path segment "/". */
            if (uri.Segments.Length > 2)
            {
                throw new ArgumentException($"Multiple segments in path of AMQP URI: {string.Join(", ", uri.Segments)}");
            }

            if (false == tls && Ssl is { Enabled: true })
            {
                throw new InvalidOperationException(
                    "An amqp:// URI cannot turn off TLS that Ssl enables; assign Ssl a new SslOption first, or use amqps://.");
            }

            // The URI decides only what it states, applied to a copy: an endpoint or connection that
            // already holds the current SslOption must not see its TLS settings change. GHSA-7xr9-fg47-hh5x.
            SslOption ssl = Ssl?.Clone() ?? new SslOption();
            ssl.Enabled = tls;
            if (tls && ssl.Version == SslProtocols.None)
            {
                ssl.Version = AmqpUriSslProtocols;
            }

            string host = string.IsNullOrEmpty(uri.Host) ? "localhost" : uri.Host;
            ssl.SetServerNameFromUri(host);

            HostName = host;
            Port = uri.Port != -1 ? uri.Port
                : tls ? AmqpTcpEndpoint.DefaultAmqpSslPort : Protocols.DefaultProtocol.DefaultPort;

            string userInfo = uri.UserInfo;
            if (!string.IsNullOrEmpty(userInfo))
            {
                int colonIndex = userInfo.IndexOf(':');
                if (colonIndex < 0)
                {
                    UserName = UriDecode(userInfo);
                }
                else
                {
                    UserName = UriDecode(userInfo.Substring(0, colonIndex));
                    Password = UriDecode(userInfo.Substring(colonIndex + 1));
                }
            }

            if (uri.Segments.Length == 2)
            {
                VirtualHost = UriDecode(uri.Segments[1]);
            }

            Ssl = ssl;
        }

        ///<summary>
        /// Unescape a string, protecting '+'.
        /// </summary>
        private static string UriDecode(string uri)
        {
            return Uri.UnescapeDataString(uri.Replace("+", "%2B"));
        }

        [return: NotNullIfNotNull(nameof(clientProvidedName))]
        private static string? EnsureClientProvidedNameLength(string? clientProvidedName)
        {
            if (clientProvidedName != null)
            {
                if (clientProvidedName.Length > InternalConstants.DefaultRabbitMqMaxClientProvideNameLength)
                {
                    return clientProvidedName.Substring(0, InternalConstants.DefaultRabbitMqMaxClientProvideNameLength);
                }
            }

            return clientProvidedName;
        }

        // Recovery reuses the resolver. Each endpoint it yields gets its own copy of the options, so no
        // SslOption the caller can reach, including IConnection.Endpoint's, changes an attempt in progress. GHSA-5wrf-cc49-8x6j.
        internal sealed class TlsEndpointResolver : IEndpointResolver
        {
            private readonly IEndpointResolver _inner;
            private readonly SslOption? _factorySsl;

            internal TlsEndpointResolver(IEndpointResolver inner, SslOption? factorySsl)
            {
                _inner = inner;
                _factorySsl = factorySsl;
            }

            public IEnumerable<AmqpTcpEndpoint> All()
            {
                return _inner.All().Select(e => e is { } endpoint ? WithOwnCopyOfSsl(endpoint) : e);
            }

            private AmqpTcpEndpoint WithOwnCopyOfSsl(AmqpTcpEndpoint endpoint)
            {
                // Copies before deciding, so a concurrent change to the caller's instance cannot slip between.
                SslOption? own = endpoint.Ssl?.Clone();
                return endpoint.CloneWithSsl(own is { Enabled: true } ? own : _factorySsl?.Clone() ?? own);
            }
        }
    }
}
