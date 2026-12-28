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
        private readonly RabbitMqLoggers _loggers;
        private readonly Impl.Channel? _channel;

        public FallbackConsumer(RabbitMqLoggers loggers, Impl.Channel? channel)
        {
            _loggers = loggers;
            _channel = channel;
        }

        private int LogChannelNumber => _channel?.Session.ChannelNumber ?? 0;

        public IChannel? Channel { get; } = null;

        Task IAsyncBasicConsumer.HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken)
        {
            Log.ConsumerCallbackUnhandled(_loggers, LogChannelNumber, nameof(IAsyncBasicConsumer.HandleBasicCancelAsync), "basic.cancel",
                consumerTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken)
        {
            Log.ConsumerCallbackUnhandled(_loggers, LogChannelNumber, nameof(IAsyncBasicConsumer.HandleBasicCancelOkAsync), "basic.cancel-ok",
                consumerTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleBasicConsumeOkAsync(string consumerTag, CancellationToken cancellationToken)
        {
            Log.ConsumerCallbackUnhandled(_loggers, LogChannelNumber, nameof(IAsyncBasicConsumer.HandleBasicConsumeOkAsync), "basic.consume-ok",
                consumerTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange, string routingKey,
            IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            Log.DeliveryUnhandled(_loggers, LogChannelNumber, consumerTag, deliveryTag);
            return Task.CompletedTask;
        }

        Task IAsyncBasicConsumer.HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason)
        {
            Log.ChannelShutdownUnhandled(_loggers, LogChannelNumber);
            return Task.CompletedTask;
        }

        internal static partial class Log
        {
            public static void ConsumerCallbackUnhandled(RabbitMqLoggers loggers, int channelNumber, string callback,
                string notification, string consumerTag)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Unhandled {callback} for tag {consumerTag}");
                }
                WriteConsumerCallbackUnhandled(loggers.Consumer, notification, consumerTag, channelNumber,
                    loggers.ClientProvidedName);
            }

            [LoggerMessage(EventId = 400, EventName = "ConsumerCallbackUnhandled", Level = LogLevel.Debug,
                Message = "Ignored {Notification} for tag {ConsumerTag} on channel {ChannelNumber} of connection {ClientProvidedName}: no consumer is registered")]
            private static partial void WriteConsumerCallbackUnhandled(ILogger logger, string notification, string consumerTag,
                int channelNumber, string clientProvidedName);

            public static void ChannelShutdownUnhandled(RabbitMqLoggers loggers, int channelNumber)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleChannelShutdownAsync)}");
                }
                WriteChannelShutdownUnhandled(loggers.Consumer, channelNumber, loggers.ClientProvidedName);
            }

            [LoggerMessage(EventId = 401, EventName = "ChannelShutdownUnhandled", Level = LogLevel.Debug,
                Message = "No consumer received the shutdown of channel {ChannelNumber} of connection {ClientProvidedName}")]
            private static partial void WriteChannelShutdownUnhandled(ILogger logger, int channelNumber, string clientProvidedName);

            public static void DeliveryUnhandled(RabbitMqLoggers loggers, int channelNumber, string consumerTag, ulong deliveryTag)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Info($"Unhandled {nameof(IAsyncBasicConsumer.HandleBasicDeliverAsync)} for tag {consumerTag}");
                }
                WriteDeliveryUnhandled(loggers.Consumer, consumerTag, channelNumber, loggers.ClientProvidedName, deliveryTag);
            }

            [LoggerMessage(EventId = 402, EventName = "DeliveryUnhandled", Level = LogLevel.Warning,
                Message = "No consumer is registered for tag {ConsumerTag} on channel {ChannelNumber} of connection {ClientProvidedName}; delivery {DeliveryTag} was not processed")]
            private static partial void WriteDeliveryUnhandled(ILogger logger, string consumerTag, int channelNumber,
                string clientProvidedName, ulong deliveryTag);
        }
    }
}
