using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Events;

namespace RabbitMQ.Client
{
    public class AsyncDefaultBasicConsumer : IAsyncBasicConsumer
    {
        // Guards the tags and both health fields: dispatch concurrency above 1 runs lifecycle callbacks
        // in parallel, and readers must see the health pair as one callback left it. #2016.
        private readonly object _stateLock = new object();
        private readonly HashSet<string> _consumerTags = new HashSet<string>();

        /// <summary>
        /// Constructor which sets the Channel property to the given value.
        /// </summary>
        /// <param name="channel">Common AMQP channel.</param>
        public AsyncDefaultBasicConsumer(IChannel channel)
        {
            Channel = channel;
        }

        /// <summary>
        /// Retrieve the consumer tags this consumer is registered as; to be used when discussing this consumer
        /// with the server, for instance with <see cref="IChannel.BasicCancelAsync"/>.
        /// </summary>
        public string[] ConsumerTags
        {
            get
            {
                lock (_stateLock)
                {
                    return _consumerTags.ToArray();
                }
            }
        }

        private bool _isRunning;
        private ShutdownEventArgs? _shutdownReason;

        /// <summary>
        /// Returns true while the consumer is registered and expecting deliveries from the broker.
        /// </summary>
        /// <remarks>
        /// Safe to poll from another thread. Goes <c>false</c> both when the channel shuts down and when
        /// the consumer is cancelled from either side; <see cref="ShutdownReason"/> tells those apart.
        /// </remarks>
        public bool IsRunning
        {
            get
            {
                lock (_stateLock)
                {
                    return _isRunning;
                }
            }
        }

        /// <summary>
        /// Describes why our <see cref="IChannel"/> shut down, or null if it has not shut down since this
        /// consumer was last registered. See <see cref="ShutdownEventArgs"/> and the remarks below.
        /// </summary>
        /// <remarks>
        /// Cleared when the broker confirms a registration, which includes automatic recovery
        /// re-registering the consumer after a connection drop. So unlike previous versions the value
        /// can go from non-null back to null: copy it to a local before dereferencing it.
        /// <para>
        /// A reason that survives a recovery is the signal that this consumer was not restored -
        /// recovery reports success even when an individual consumer could not be recovered. It is per
        /// consumer instance rather than per tag, so for an instance registered under several tags one
        /// confirmed registration clears it.
        /// </para>
        /// <para>
        /// This reports channel shutdown only. A cancelled consumer - whether the broker sent
        /// <c>basic.cancel</c> or the application called <c>BasicCancelAsync</c> - leaves this null and
        /// sets <see cref="IsRunning"/> <c>false</c>, so a health check that only reads this one cannot
        /// see a cancellation. Each registration or shutdown updates both together, but reading the
        /// two properties is two reads, which a callback can fall between.
        /// </para>
        /// </remarks>
        public ShutdownEventArgs? ShutdownReason
        {
            get
            {
                lock (_stateLock)
                {
                    return _shutdownReason;
                }
            }
        }

        /// <summary>
        /// Retrieve the <see cref="IChannel"/> this consumer is associated with,
        ///  for use in acknowledging received messages, for instance.
        /// </summary>
        public IChannel Channel { get; }

        /// <summary>
        ///  Called when the consumer is cancelled for reasons other than by a basicCancel:
        ///  e.g. the queue has been deleted (either by this channel or  by any other channel).
        ///  See <see cref="HandleBasicCancelOkAsync"/> for notification of consumer cancellation due to basicCancel
        /// </summary>
        /// <param name="consumerTag">Consumer tag this consumer is registered.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public virtual Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
        {
            return OnCancelAsync(new[] { consumerTag }, cancellationToken);
        }

        /// <summary>
        /// Called upon successful deregistration of the consumer from the broker.
        /// </summary>
        /// <param name="consumerTag">Consumer tag this consumer is registered.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public virtual Task HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken = default)
        {
            return OnCancelAsync(new[] { consumerTag }, cancellationToken);
        }

        /// <summary>
        /// Called upon successful registration of the consumer with the broker.
        /// </summary>
        /// <param name="consumerTag">Consumer tag this consumer is registered.</param>
        /// <param name="cancellationToken">
        /// The dispatcher's shutdown token. A cancelled one means the channel is already going down, so
        /// this registration is not recorded; an override must forward it or that protection is lost.
        /// </param>
        public virtual Task HandleBasicConsumeOkAsync(string consumerTag, CancellationToken cancellationToken = default)
        {
            lock (_stateLock)
            {
                // Record nothing once the channel is going down: a registration confirmed now never delivers.
                // Checked under the lock, since the dispatcher cancels the token before a shutdown runs.
                // #2006, #2016, docs/internal/connection-shutdown-and-cancellation.md.
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.CompletedTask;
                }

                _consumerTags.Add(consumerTag);
                _isRunning = true;
                _shutdownReason = null;
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Called each time a message is delivered for this consumer.
        /// </summary>
        /// <remarks>
        /// This is a no-op implementation. It will not acknowledge deliveries via <see cref="IChannel.BasicAckAsync"/>
        /// if consuming in automatic acknowledgment mode.
        /// Subclasses must copy or fully use delivery body before returning.
        /// Accessing the body at a later point is unsafe as its memory can
        /// be already released.
        /// </remarks>
        public virtual Task HandleBasicDeliverAsync(string consumerTag,
            ulong deliveryTag,
            bool redelivered,
            string exchange,
            string routingKey,
            IReadOnlyBasicProperties properties,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
        {
            // Nothing to do here.
            return Task.CompletedTask;
        }

        /// <summary>
        /// Called when the channel (channel) this consumer was registered on terminates.
        /// </summary>
        /// <param name="channel">A channel this consumer was registered on.</param>
        /// <param name="reason">Shutdown context.</param>
        public virtual Task HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason)
        {
            string[] consumerTags;
            lock (_stateLock)
            {
                _shutdownReason = reason;
                _isRunning = false;
                consumerTags = _consumerTags.ToArray();
            }

            return OnCancelAsync(consumerTags, reason.CancellationToken);
        }

        /// <summary>
        /// Default implementation - overridable in subclasses.</summary>
        /// <param name="consumerTags">The set of consumer tags that were cancelled</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <remarks>
        /// This default implementation simply sets the <see cref="IsRunning"/> property to false, and takes no further action.
        /// </remarks>
        protected virtual Task OnCancelAsync(string[] consumerTags, CancellationToken cancellationToken = default)
        {
            lock (_stateLock)
            {
                _isRunning = false;

                foreach (string consumerTag in consumerTags)
                {
                    _consumerTags.Remove(consumerTag);
                }
            }

            return Task.CompletedTask;
        }
    }
}
