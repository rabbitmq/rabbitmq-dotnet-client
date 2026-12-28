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
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RabbitMQ.Client.Logging
{
    // One category per area, matching the event ID ranges listed in docs/logging.md.
    internal sealed class RabbitMqLoggers
    {
        private static int s_connectionCount;

        public static readonly RabbitMqLoggers Null = new RabbitMqLoggers(NullLoggerFactory.Instance, null, 0);

        private long _establishedTimestamp;
        private int _closedByApplication;

        public RabbitMqLoggers(ILoggerFactory factory, string? clientProvidedName)
            : this(factory, clientProvidedName, Interlocked.Increment(ref s_connectionCount))
        {
        }

        private RabbitMqLoggers(ILoggerFactory factory, string? clientProvidedName, int connectionNumber)
        {
            ConnectionNumber = connectionNumber;
            ClientProvidedName = clientProvidedName ?? "unnamed";
            Connection = factory.CreateLogger("RabbitMQ.Client.Connection");
            Recovery = factory.CreateLogger("RabbitMQ.Client.Recovery");
            Channel = factory.CreateLogger("RabbitMQ.Client.Channel");
            Consumer = factory.CreateLogger("RabbitMQ.Client.Consumer");
            Tracing = factory.CreateLogger("RabbitMQ.Client.Tracing");
        }

        public int ConnectionNumber { get; }

        public string ClientProvidedName { get; }

        public ILogger Connection { get; }

        public ILogger Recovery { get; }

        public ILogger Channel { get; }

        public ILogger Consumer { get; }

        public ILogger Tracing { get; }

        public void MarkEstablished() =>
            Interlocked.CompareExchange(ref _establishedTimestamp, Stopwatch.GetTimestamp(), 0);

        // True once, and only for a connection that was established.
        public bool TryMarkClosedByApplication(out long durationMs)
        {
            durationMs = 0;
            long established = Interlocked.Read(ref _establishedTimestamp);
            if (established == 0 || Interlocked.Exchange(ref _closedByApplication, 1) != 0)
            {
                return false;
            }

            durationMs = (Stopwatch.GetTimestamp() - established) * 1000 / Stopwatch.Frequency;
            return true;
        }
    }
}
