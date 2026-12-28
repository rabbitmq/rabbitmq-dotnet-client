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
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Impl;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client
{
    public static class EndpointResolverExtensions
    {
        public static Task<T> SelectOneAsync<T>(this IEndpointResolver resolver,
            Func<AmqpTcpEndpoint, CancellationToken, Task<T>> selector, CancellationToken cancellationToken)
        {
            return resolver.SelectOneAsync(selector, RabbitMqLoggers.Null, ConnectionConfig.ToLogName(null),
                cancellationToken);
        }

        internal static async Task<T> SelectOneAsync<T>(this IEndpointResolver resolver,
            Func<AmqpTcpEndpoint, CancellationToken, Task<T>> selector, RabbitMqLoggers loggers,
            string clientProvidedName, CancellationToken cancellationToken)
        {
            var exceptions = new List<Exception>();
            foreach (AmqpTcpEndpoint ep in resolver.All())
            {
                cancellationToken.ThrowIfCancellationRequested();
                using Activity? tcpConnectionActivity = RabbitMQActivitySource.OpenTcpConnection(ep, loggers.Tracing);

                try
                {
                    return await selector(ep, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Caller-initiated cancellation is not a connection attempt failure.
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    /*
                     * Note: this attempt failed, so its activity must be marked as such.
                     * Without the explicit status, an unset status is treated as success by
                     * tracing backends, and the attached exception event is easy to miss.
                     *
                     * The *parent* connection activity is deliberately left alone here: if a
                     * later endpoint succeeds, the overall operation succeeded, and only the
                     * individual attempt failed.
                     */
                    bool isLogged = Connection.Log.ConnectionAttemptFailed(loggers.Connection, clientProvidedName,
                        ep, ex);
                    tcpConnectionActivity.SetActivityError(ex, isLogged);
                    exceptions.Add(ex);
                }
                catch (Exception e)
                {
                    bool isLogged = Connection.Log.ConnectionAttemptFailed(loggers.Connection, clientProvidedName,
                        ep, e);
                    tcpConnectionActivity.SetActivityError(e, isLogged);
                    exceptions.Add(e);
                }
            }

            if (exceptions.Count > 0)
            {
                throw new AggregateException(exceptions);
            }

            throw new InvalidOperationException(InternalConstants.BugFound);
        }
    }
}
