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

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Util;

namespace RabbitMQ.Client.Impl
{
    internal class SessionManager
    {
        public readonly ushort ChannelMax;

        private readonly uint _maxInboundMessageBodySize;
        private readonly IntAllocator _ints;
        private readonly Connection _connection;
        private readonly Dictionary<int, ISession> _sessionMap = new Dictionary<int, ISession>();
        private readonly HashSet<int> _awaitingCloseOk = new HashSet<int>();

        public SessionManager(Connection connection,
            ushort channelMax, uint maxInboundMessageBodySize)
        {
            _connection = connection;
            ChannelMax = (channelMax == 0) ? ushort.MaxValue : channelMax;
            _maxInboundMessageBodySize = maxInboundMessageBodySize;
            _ints = new IntAllocator(1, ChannelMax);
        }

        public int Count
        {
            get
            {
                lock (_sessionMap)
                {
                    return _sessionMap.Count;
                }
            }
        }

        public ISession Create()
        {
            lock (_sessionMap)
            {
                int channelNumber = _ints.Allocate();
                if (channelNumber == -1)
                {
                    throw new ChannelAllocationException();
                }

                ISession session = new Session(_connection,
                    (ushort)channelNumber, _maxInboundMessageBodySize, this);
                session.SessionShutdownAsync += HandleSessionShutdownAsync;
                _sessionMap[channelNumber] = session;
                return session;
            }
        }

        private Task HandleSessionShutdownAsync(object? sender, ShutdownEventArgs reason)
        {
            lock (_sessionMap)
            {
                var session = (ISession)sender!;
                int channelNumber = session.ChannelNumber;
                if (!_sessionMap.TryGetValue(channelNumber, out ISession? current)
                    || !ReferenceEquals(current, session))
                {
                    return Task.CompletedTask;
                }

                _sessionMap.Remove(channelNumber);
                if (session is Session s && s.IsAwaitingCloseOk && _connection.IsOpen)
                {
                    _awaitingCloseOk.Add(channelNumber);
                }
                else
                {
                    _ints.Free(channelNumber);
                }
            }
            return Task.CompletedTask;
        }

        public bool ReleaseAwaitingCloseOk(int number)
        {
            lock (_sessionMap)
            {
                if (_awaitingCloseOk.Remove(number))
                {
                    _ints.Free(number);
                    return true;
                }

                return false;
            }
        }

        public bool TryLookup(int number, [NotNullWhen(true)] out ISession? session)
        {
            lock (_sessionMap)
            {
                return _sessionMap.TryGetValue(number, out session);
            }
        }
    }
}
