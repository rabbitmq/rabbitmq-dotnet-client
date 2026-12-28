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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.ConsumerDispatching
{
    internal sealed partial class FallbackConsumer : IAsyncBasicConsumer
    {
        private readonly ILogger _logger;

        public FallbackConsumer(ILogger logger) => _logger = logger;

        public IChannel? Channel { get; } = null;

        Task IAsyncBasicConsumer.HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken)
        {
            ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleBasicCancelAsync)} for tag {consumerTag}");
            Log.ConsumerCallbackUnhandled(_logger, nameof(IAsyncBasicConsumer.HandleBasicCancelAsync), consumerTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken)
        {
            ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleBasicCancelOkAsync)} for tag {consumerTag}");
            Log.ConsumerCallbackUnhandled(_logger, nameof(IAsyncBasicConsumer.HandleBasicCancelOkAsync), consumerTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleBasicConsumeOkAsync(string consumerTag, CancellationToken cancellationToken)
        {
            ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleBasicConsumeOkAsync)} for tag {consumerTag}");
            Log.ConsumerCallbackUnhandled(_logger, nameof(IAsyncBasicConsumer.HandleBasicConsumeOkAsync), consumerTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange, string routingKey,
            IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleBasicDeliverAsync)} for tag {consumerTag}");
            Log.DeliveryUnhandled(_logger, consumerTag, deliveryTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason)
        {
            ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleChannelShutdownAsync)}");
            Log.ChannelShutdownUnhandled(_logger, nameof(IAsyncBasicConsumer.HandleChannelShutdownAsync));
            return Task.CompletedTask;
        }

        internal static partial class Log
        {
            [LoggerMessage(EventId = 400, EventName = "ConsumerCallbackUnhandled", Level = LogLevel.Information,
                Message = "Unhandled {Callback} for consumer tag {ConsumerTag}")]
            public static partial void ConsumerCallbackUnhandled(ILogger logger, string callback, string consumerTag);

            [LoggerMessage(EventId = 401, EventName = "ChannelShutdownUnhandled", Level = LogLevel.Information,
                Message = "Unhandled {Callback}")]
            public static partial void ChannelShutdownUnhandled(ILogger logger, string callback);

            [LoggerMessage(EventId = 402, EventName = "DeliveryUnhandled", Level = LogLevel.Warning,
                Message = "Unhandled delivery {DeliveryTag} for consumer tag {ConsumerTag}; no consumer processes it")]
            public static partial void DeliveryUnhandled(ILogger logger, string consumerTag, ulong deliveryTag);
        }
    }
}
