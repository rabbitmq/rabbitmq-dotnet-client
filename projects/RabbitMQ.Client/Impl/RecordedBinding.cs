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

namespace RabbitMQ.Client.Impl
{
    internal readonly struct RecordedBinding : IEquatable<RecordedBinding>, IRecordedBinding
    {
        private readonly bool _isQueueBinding;
        private readonly string _destination;
        private readonly string _source;
        private readonly string _routingKey;
        private readonly IDictionary<string, object?>? _arguments;
        // The arguments as the broker compares them: encoded, top-level keys sorted. #2147.
        private readonly byte[] _argumentsKey;
        private readonly int _argumentsHash;

        public string Destination => _destination;
        public string Source => _source;
        public string RoutingKey => _routingKey;
        public IDictionary<string, object?>? Arguments => _arguments;
        internal bool IsQueueBinding => _isQueueBinding;

        public RecordedBinding(bool isQueueBinding, string destination, string source, string routingKey, IDictionary<string, object?>? arguments)
        {
            _isQueueBinding = isQueueBinding;
            _destination = destination;
            _source = source;
            _routingKey = routingKey;
            _arguments = arguments;

            if (arguments is null)
            {
                _arguments = null;
            }
            else
            {
                _arguments = new Dictionary<string, object?>(arguments);
            }

            _argumentsKey = ArgumentsKey(_arguments);
            _argumentsHash = Hash(_argumentsKey);
        }

        public RecordedBinding(string destination, in RecordedBinding old)
        {
            _isQueueBinding = old._isQueueBinding;
            _destination = destination;
            _source = old._source;
            _routingKey = old._routingKey;
            _arguments = old._arguments;
            _argumentsKey = old._argumentsKey;
            _argumentsHash = old._argumentsHash;
        }

        public Task RecoverAsync(IChannel channel, CancellationToken cancellationToken)
        {
            if (_isQueueBinding)
            {
                return channel.QueueBindAsync(_destination, _source, _routingKey, _arguments, false,
                    cancellationToken);
            }
            else
            {
                return channel.ExchangeBindAsync(_destination, _source, _routingKey, _arguments, false,
                    cancellationToken);
            }
        }

        public bool Equals(RecordedBinding other)
        {
            return _isQueueBinding == other._isQueueBinding &&
                _destination == other._destination &&
                _source == other._source &&
               _routingKey == other._routingKey &&
               _argumentsKey.AsSpan().SequenceEqual(other._argumentsKey);
        }

        public override bool Equals(object? obj)
        {
            return obj is RecordedBinding other && Equals(other);
        }

        public override int GetHashCode()
        {
#if NET
            return HashCode.Combine(_isQueueBinding, _destination, _source, _routingKey, _argumentsHash);
#else
            unchecked
            {
                int hashCode = _isQueueBinding.GetHashCode();
                hashCode = (hashCode * 397) ^ _destination.GetHashCode();
                hashCode = (hashCode * 397) ^ _source.GetHashCode();
                hashCode = (hashCode * 397) ^ _routingKey.GetHashCode();
                hashCode = (hashCode * 397) ^ _argumentsHash;
                return hashCode;
            }
#endif
        }

        private static byte[] ArgumentsKey(IDictionary<string, object?>? arguments)
        {
            if (arguments is null || arguments.Count == 0)
            {
                return Array.Empty<byte>();
            }

            IDictionary<string, object?> sorted = new SortedDictionary<string, object?>(arguments, StringComparer.Ordinal);
            byte[] key = new byte[WireFormatting.GetTableByteCount(sorted)];
            WireFormatting.WriteTable(ref key.GetStart(), sorted);
            return key;
        }

        private static int Hash(byte[] bytes)
        {
            unchecked
            {
                // FNV-1a
                int hash = (int)2166136261;
                foreach (byte b in bytes)
                {
                    hash = (hash ^ b) * 16777619;
                }

                return hash;
            }
        }

        public override string ToString()
        {
            return $"{nameof(RecordedBinding)}: isQueueBinding = '{_isQueueBinding}', source = '{_source}', destination = '{_destination}', routingKey = '{_routingKey}', arguments = '{FormatArguments(_arguments)}'";
        }

        private static string FormatArguments(IDictionary<string, object?>? arguments)
            => arguments is null ? "" : string.Join(", ", arguments.Select(kv => $"{kv.Key}={(kv.Value is byte[] b ? Encoding.UTF8.GetString(b) : kv.Value)}"));
    }
}
