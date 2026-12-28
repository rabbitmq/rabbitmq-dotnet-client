using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Impl;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.ConsumerDispatching
{
    internal sealed partial class AsyncConsumerDispatcher : ConsumerDispatcherChannelBase
    {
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
                                                    bool isLogged = Log.ProcessFailed(Loggers.Consumer, e);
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
                while (_reader.TryRead(out WorkStruct work))
                {
                    using (work)
                    {
                        Log.ConsumerWorkDiscarded(Loggers.Consumer, work.WorkType, work.ConsumerTag);
                    }
                }
            }
        }

        private static partial class Log
        {
            public static void ConsumerWorkDiscarded(ILogger logger, WorkType workType, string? consumerTag)
            {
                if (RabbitMqClientEventSource.Log.IsEnabled())
                {
                    ESLog.Warn($"discarding consumer work: {workType}");
                }
                WriteConsumerWorkDiscarded(logger, workType, consumerTag);
            }

            [LoggerMessage(EventId = 410, EventName = "ConsumerWorkDiscarded", Level = LogLevel.Warning,
                Message = "Discarded consumer work {WorkType} for consumer tag {ConsumerTag}")]
            private static partial void WriteConsumerWorkDiscarded(ILogger logger, WorkType workType, string? consumerTag);

            public static bool ProcessFailed(ILogger logger, Exception exception)
            {
                WriteProcessFailed(logger, exception);
                return logger.IsEnabled(LogLevel.Error);
            }

            [LoggerMessage(EventId = 430, EventName = "messaging.process.exception", Level = LogLevel.Error,
                Message = "RabbitMQ consumer failed to process a message")]
            private static partial void WriteProcessFailed(ILogger logger, Exception exception);
        }
    }
}
