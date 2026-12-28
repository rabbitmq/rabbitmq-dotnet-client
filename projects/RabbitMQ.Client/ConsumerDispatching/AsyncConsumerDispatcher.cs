using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Impl;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.ConsumerDispatching
{
    internal sealed partial class AsyncConsumerDispatcher : ConsumerDispatcherChannelBase
    {
        private int _stoppedWorkers;
        private int _discardedCount;

        internal AsyncConsumerDispatcher(Channel channel, ushort concurrency)
            : base(channel, concurrency)
        {
        }

        protected override async Task ProcessChannelAsync()
        {
            try
            {
                while (await _reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (_reader.TryRead(out WorkStruct work))
                    {
                        using (work)
                        {
                            try
                            {
                                switch (work.WorkType)
                                {
                                    case WorkType.Deliver:
                                        // Gate on listeners before touching _channel.TracingOptions so a delivery
                                        // pays nothing (and does not walk Session.Connection) when tracing is off.
                                        Activity? activity = RabbitMQActivitySource.SubscriberHasListeners
                                            ? RabbitMQActivitySource.Deliver(work.RoutingKey!, work.Exchange!,
                                                work.DeliveryTag, work.BasicProperties!, work.Body.Size,
                                                RabbitMQActivitySource.ResolveTracingOptions(_channel.TracingOptions), Loggers.Tracing)
                                            : null;
                                        try
                                        {
                                            /*
                                             * Record a throwing consumer callback on the deliver span
                                             * before rethrowing to the reporting catch below. Without
                                             * this the span is disposed on the way out and ends
                                             * status=Unset with no exception event, so a consumer that
                                             * throws on every message still traces as fully
                                             * successful. See issue #1967.
                                             */
                                            try
                                            {
                                                await work.Consumer.HandleBasicDeliverAsync(
                                                    work.ConsumerTag!, work.DeliveryTag, work.Redelivered,
                                                    work.Exchange!, work.RoutingKey!, work.BasicProperties!, work.Body.Memory, work.CancellationToken)
                                                    .ConfigureAwait(false);
                                            }
                                            catch (Exception e)
                                            {
                                                /*
                                                 * Shutdown cancels the dispatcher token
                                                 * (Quiesce -> _shutdownCts.Cancel), so a
                                                 * cancellation-aware consumer throwing
                                                 * OperationCanceledException on shutdown is not a
                                                 * delivery failure and is neither logged nor recorded on the span,
                                                 * matching the publish and connection paths. The
                                                 * rethrow is unchanged: the outer catch still reports
                                                 * it via OnCallbackExceptionAsync. See issue #1967.
                                                 */
                                                if (!(e is OperationCanceledException && work.CancellationToken.IsCancellationRequested))
                                                {
                                                    bool isLogged = Log.ProcessFailed(Loggers, LogChannelNumber, work.ConsumerTag!,
                                                        work.DeliveryTag, e);
                                                    activity.SetActivityError(e, isLogged);
                                                }
                                                throw;
                                            }
                                        }
                                        finally
                                        {
                                            RabbitMQActivitySource.SafeDispose(activity, Loggers.Tracing);
                                        }
                                        break;
                                    case WorkType.Cancel:
                                        await work.Consumer.HandleBasicCancelAsync(work.ConsumerTag!, work.CancellationToken)
                                            .ConfigureAwait(false);
                                        break;
                                    case WorkType.CancelOk:
                                        await work.Consumer.HandleBasicCancelOkAsync(work.ConsumerTag!, work.CancellationToken)
                                            .ConfigureAwait(false);
                                        break;
                                    case WorkType.ConsumeOk:
                                        await work.Consumer.HandleBasicConsumeOkAsync(work.ConsumerTag!, work.CancellationToken)
                                            .ConfigureAwait(false);
                                        break;
                                    case WorkType.Shutdown:
                                        await work.Consumer.HandleChannelShutdownAsync(_channel, work.Reason!)
                                            .ConfigureAwait(false);
                                        break;
                                }
                            }
                            catch (Exception e)
                            {
                                await _channel.OnCallbackExceptionAsync(CallbackExceptionEventArgs.Build(e, work.WorkType.ToString(), work.Consumer))
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (false == _reader.Completion.IsCompleted)
                {
                    throw;
                }
            }
            finally
            {
                int discarded = 0;
                while (_reader.TryRead(out WorkStruct work))
                {
                    using (work)
                    {
                        Log.ConsumerWorkDiscarded(work.WorkType);
                        discarded++;
                    }
                }

                // The last worker to stop writes one record for all of them.
                Interlocked.Add(ref _discardedCount, discarded);
                if (Interlocked.Increment(ref _stoppedWorkers) == Concurrency && Volatile.Read(ref _discardedCount) > 0)
                {
                    Log.ConsumerWorkDiscardedSummary(Loggers, LogChannelNumber, _discardedCount);
                }
            }
        }

        private static partial class Log
        {
            public static void ConsumerWorkDiscarded(WorkType workType)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Warn($"discarding consumer work: {workType}");
                }
            }

            public static void ConsumerWorkDiscardedSummary(RabbitMqLoggers loggers, int channelNumber, int discardedCount) =>
                WriteConsumerWorkDiscarded(loggers.Consumer, discardedCount, channelNumber,
                loggers.ConnectionNumber, loggers.ClientProvidedName);

            [LoggerMessage(EventId = 410, EventName = "ConsumerWorkDiscarded", Level = LogLevel.Warning,
                Message = "Discarded {DiscardedCount} pending consumer callbacks on channel #{ChannelNumber} of connection #{ConnectionNumber} ({ClientProvidedName}) while shutting down")]
            private static partial void WriteConsumerWorkDiscarded(ILogger logger, int discardedCount, int channelNumber,
                int connectionNumber, string clientProvidedName);

            public static bool ProcessFailed(RabbitMqLoggers loggers, int channelNumber, string consumerTag, ulong deliveryTag,
                Exception exception)
            {
                WriteProcessFailed(loggers.Consumer, consumerTag, channelNumber, loggers.ConnectionNumber,
                    loggers.ClientProvidedName, deliveryTag,
                    exception);
                return loggers.Consumer.IsEnabled(LogLevel.Error);
            }

            [LoggerMessage(EventId = 430, EventName = "messaging.process.exception", Level = LogLevel.Error,
                Message = "The delivery callback of consumer '{ConsumerTag}' on channel #{ChannelNumber} of connection #{ConnectionNumber} ({ClientProvidedName}) threw while handling delivery {DeliveryTag}")]
            private static partial void WriteProcessFailed(ILogger logger, string consumerTag, int channelNumber,
                int connectionNumber, string clientProvidedName, ulong deliveryTag, Exception exception);
        }
    }
}
