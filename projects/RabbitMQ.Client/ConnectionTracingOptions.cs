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

using System.Diagnostics;

namespace RabbitMQ.Client
{
    /// <summary>
    /// Tracing configuration for the connections a factory creates. Set it on
    /// <see cref="ConnectionFactory.TracingOptions"/>; a member left <see langword="null"/> falls back to
    /// the process-wide default.
    /// </summary>
    /// <remarks>
    /// Every member is nullable and <see langword="null"/> means "inherit", resolved per member
    /// rather than per object, so setting one member leaves the others alone. This is the same
    /// convention <see cref="CreateChannelOptions.ConsumerDispatchConcurrency"/> uses.
    /// </remarks>
    public sealed class ConnectionTracingOptions
    {
        /// <summary>
        /// Append the destination - <c>messaging.destination.name</c>, of which the routing key is
        /// one component - to publish, delivery and fetch span names. Set it to
        /// <see langword="false"/> for bare operation names where a high-cardinality routing key or
        /// a server-named queue would make span names unusable as an aggregation key.
        /// <see langword="null"/> inherits.
        /// <para>
        /// The name predates the behavior; before 7.3.0 only the routing key was appended.
        /// </para>
        /// </summary>
        public bool? UseRoutingKeyAsOperationName { get; set; }

        /// <summary>
        /// Make the publisher's span the parent of the consumer's span. Whenever a context is extracted
        /// from the message, the consumer's span also links to the publisher's, in both modes. <see langword="null"/> inherits.
        /// </summary>
        public bool? UsePublisherAsParent { get; set; }

        /// <summary>
        /// Emit <c>messaging.message.body.size</c> on publish, delivery and fetch spans, and
        /// <c>messaging.message.envelope.size</c> on publish spans. Both are Opt-In in the semantic
        /// convention, so they are off unless asked for. <see langword="null"/> inherits.
        /// </summary>
        public bool? IncludeMessageSizes { get; set; }

        /// <summary>
        /// Tag publish, fetch, and delivery spans with <c>rabbitmq.vhost.name</c> and
        /// <c>rabbitmq.cluster.name</c>. <see langword="null"/> inherits.
        /// </summary>
        /// <remarks>
        /// Both attributes are defined by the OpenTelemetry semantic conventions
        /// (open-telemetry/semantic-conventions#4004) but are still at development stability, which
        /// is why this opts in rather than enabling it unconditionally.
        /// </remarks>
        public bool? CaptureVirtualHostAndClusterName { get; set; }

        /// <summary>
        /// Propagates trace context into published messages and out of received ones.
        /// <see langword="null"/> uses the process-wide propagation: the client's default, which uses
        /// <see cref="DistributedContextPropagator.Current"/>, unless the <c>RabbitMQ.Client.OpenTelemetry</c>
        /// package or the deprecated <see cref="RabbitMQActivitySource"/> statics replaced it.
        /// </summary>
        /// <remarks>
        /// This is the supported extension point for propagation. To propagate OpenTelemetry
        /// <c>Baggage</c> or a non-W3C wire format, install the propagator supplied by the
        /// <c>RabbitMQ.Client.OpenTelemetry</c> package rather than reaching for OpenTelemetry's own
        /// propagator here: a library stays on <see cref="DistributedContextPropagator"/> and
        /// bridging is the application's concern.
        /// </remarks>
        public DistributedContextPropagator? Propagator { get; set; }

        // Adapting a propagator to the client's injector/extractor pair allocates two closures, so
        // cache them per options instance rather than per operation: the resolve runs on every publish
        // and delivery.
        private PropagatorAdapter? _adapter;

        // The copy a connection keeps, so later changes to the factory's instance cannot reach it, or tear a
        // bool? mid-read. Copy every public member; TestConnectionTracingOptionsCopy checks that. #2152.
        internal ConnectionTracingOptions Copy() => new ConnectionTracingOptions
        {
            UseRoutingKeyAsOperationName = UseRoutingKeyAsOperationName,
            UsePublisherAsParent = UsePublisherAsParent,
            IncludeMessageSizes = IncludeMessageSizes,
            Propagator = Propagator
        };

        // Takes the propagator its caller read: a second read of Propagator can see it cleared. #2152.
        internal PropagatorAdapter GetOrCreateAdapter(DistributedContextPropagator propagator)
        {
            PropagatorAdapter? adapter = _adapter;
            if (adapter is null || false == ReferenceEquals(adapter.Propagator, propagator))
            {
                adapter = new PropagatorAdapter(propagator);
                _adapter = adapter;
            }

            return adapter;
        }
    }
}
