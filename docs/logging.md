# Log events

Set `ConnectionFactory.LoggerFactory` to receive these records. Each section below is one category, so a filter can set
the level per area, and a filter on `RabbitMQ.Client` covers all of them. Event IDs and names are stable once released.

`ClientProvidedName` is `(unnamed)` when the connection has no client provided name. Set
`ConnectionFactory.ClientProvidedName`, or pass a name to `CreateConnectionAsync`, to tell connections apart.

A field has the same name and type in every event that carries it. `ChannelNumber` is scoped to one connection, and
`DeliveryTag` to one channel.

To find a connection in the broker's log or management UI, use its name and the `LocalPort` of event 100 or 109. The
broker logs that port as the client's in `accepting AMQP connection <address>:<port> -> ...`, then logs the name for the
same process. A NAT or proxy between the two changes the port.

The `messaging.*` event names follow an OpenTelemetry convention in Development status and may change.

## Connection: `RabbitMQ.Client.Connection` (1xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 100 | `ConnectionEstablished` | Information | `ClientProvidedName`, `Host`, `Port`, `LocalPort` | A connection the application asked for is open. |
| 101 | `ConnectionBlocked` | Warning | `ClientProvidedName`, `Reason` | The broker blocks the connection. |
| 102 | `ConnectionUnblocked` | Information | `ClientProvidedName` | The broker unblocks the connection. |
| 103 | `HeartbeatMissed` | Debug for the first miss in a row, Warning for the second | `ClientProvidedName`, `MissedHeartbeats` | A heartbeat interval passes without anything arriving. The third miss in a row writes 110. |
| 104 | `ConnectionClosedByBroker` | Warning | `ClientProvidedName`, `ReplyCode`, `ReplyText`, `ClassId`, `MethodId` | The broker sends `connection.close`. |
| 105 | `ConnectionFailed` | Error, or Debug after 110 or 120 reported the cause | `ClientProvidedName`, exception | The connection fails, or does not close cleanly, for a reason without its own event. |
| 106 | `LateChannelCloseReceived` | Debug | `ClientProvidedName`, `ChannelNumber` | `channel.close` arrives for a channel that is already gone. |
| 107 | `LateChannelCloseOkReceived` | Debug | `ClientProvidedName`, `ChannelNumber` | A late `channel.close-ok` releases a channel number. |
| 108 | `LateFrameDiscarded` | Debug | `ClientProvidedName`, `FrameType`, `ChannelNumber` | A frame for a channel that is already gone is discarded. |
| 109 | `ConnectionReestablished` | Information | `ClientProvidedName`, `Host`, `Port`, `LocalPort` | Automatic recovery opens a new connection. |
| 110 | `HeartbeatTimedOut` | Error | `ClientProvidedName`, exception | The connection is closed because nothing arrived for several heartbeat intervals. |
| 111 | `SocketClosedUnexpectedly` | Error, or Debug after 120 reported the cause | `ClientProvidedName`, exception | The socket closes or fails while the connection is open or closing. |
| 112 | `ProtocolError` | Error | `ClientProvidedName`, exception | The broker sends something that breaks the protocol. |
| 113 | `rabbitmq.client.connection.exception` | Warning | `ClientProvidedName`, exception | `CreateConnectionAsync` fails. |
| 114 | `ConnectionAttemptFailed` | Debug | `ClientProvidedName`, `Host`, `Port`, exception | Connecting to one endpoint fails, at first or during recovery. |
| 120 | `SocketWriteLoopFailed` | Error | `ClientProvidedName`, exception | Writing to the socket fails. |
| 130 | `BodyOwnerDisposeFailed` | Error | exception | The application's message body owner throws from `Dispose`. |

## Automatic recovery: `RabbitMQ.Client.Recovery` (2xx)

`Attempt` counts the attempts of one outage, starting at 1. `RetryDelayMs` is `NetworkRecoveryInterval`. `EntityKind` is
`exchange`, `queue`, `binding` or `consumer`, and `EntityName` is its name, the source and destination of a binding, or
the tag of a consumer.

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 200 | `RecoveryStarted` | Information | `ClientProvidedName`, `Attempt` | A recovery attempt starts. |
| 201 | `RecoverySucceeded` | Information | `ClientProvidedName`, `Attempt`, `SkippedEntityCount` | A recovery attempt completes. |
| 203 | `RecoveryCancelled` | Information | `ClientProvidedName` | Closing or disposing the connection stops recovery. |
| 204 | `ConnectionRecoveryFailed` | Warning | `ClientProvidedName`, `Attempt`, `RetryDelayMs`, exception | An attempt cannot reconnect. |
| 205 | `RecoveryAttemptFailed` | Warning, or Debug when 209 reported the cause | `ClientProvidedName`, `Attempt`, `RetryDelayMs`, exception | An attempt reconnects but cannot restore the connection. |
| 206 | `RecoveryCleanupFailed` | Warning | `ClientProvidedName`, exception | Closing the connection of a failed attempt throws. |
| 207 | `RecoveryLoopFailed` | Error | `ClientProvidedName`, exception | Recovery stops because of an unexpected failure. |
| 208 | `RecoveryStopTimedOut` | Warning | `ClientProvidedName` | Closing times out waiting for recovery to stop. |
| 209 | `TopologyRecoveryFailed` | Warning | `ClientProvidedName`, `EntityKind`, `EntityName`, exception | An entity fails to recover and the attempt is retried. |
| 210 | `TopologyRecoveryAbandoned` | Debug | `ClientProvidedName`, `EntityKind`, `EntityName`, exception | An entity fails to recover while the connection is closing. |
| 211 | `TopologyEntitySkipped` | Error | `ClientProvidedName`, `EntityKind`, `EntityName`, exception | An entity fails to recover and recovery continues without it. It stays missing, so a consumer may not resume. |
| 212 | `RecoveryNotStarted` | Warning | `ClientProvidedName`, `ReplyCode`, `ReplyText` | The connection closes, not at the application's request, for a reason that automatic recovery does not handle, such as `ACCESS_REFUSED`. |

A failure that a `TopologyRecoveryExceptionHandler` handles is not logged and does not count as skipped.

## Channel: `RabbitMQ.Client.Channel` (3xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 300 | `ChannelDisposeFailed` | Warning | `ClientProvidedName`, `ChannelNumber`, exception | Disposing a channel that recovery holds internally throws. |
| 301 | `ChannelDeregistrationFailed` | Warning | `ClientProvidedName`, `ChannelNumber`, exception | Removing a disposed channel from automatic recovery throws. |
| 302 | `ChannelClosedByBroker` | Warning | `ClientProvidedName`, `ChannelNumber`, `ReplyCode`, `ReplyText`, `ClassId`, `MethodId` | The broker sends `channel.close`, for example after a publish to an exchange that does not exist. |
| 320 | `messaging.send.exception` | Warning, or Debug when the channel is closed | `ClientProvidedName`, `ChannelNumber`, `Exchange`, `RoutingKey`, exception | A publish fails. When the channel is closed, the reason is logged separately. |

## Consumer: `RabbitMQ.Client.Consumer` (4xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 400 | `ConsumerCallbackUnhandled` | Debug | `ClientProvidedName`, `ChannelNumber`, `ConsumerTag`, `Notification` | A `basic.consume-ok`, `basic.cancel` or `basic.cancel-ok` arrives and no consumer handles the tag. |
| 401 | `ChannelShutdownUnhandled` | Debug | `ClientProvidedName`, `ChannelNumber` | A channel shutdown reaches the fallback consumer. |
| 402 | `DeliveryUnhandled` | Warning | `ClientProvidedName`, `ChannelNumber`, `ConsumerTag`, `DeliveryTag` | A delivery arrives and no consumer handles the tag. |
| 403 | `ConsumerCancelledByBroker` | Warning | `ClientProvidedName`, `ChannelNumber`, `ConsumerTag` | The broker cancels a consumer, for example because its queue is deleted. The broker does not say why. |
| 404 | `CancelOkFailed` | Error | `ClientProvidedName`, `ChannelNumber`, `ConsumerTag`, exception | Acknowledging that cancellation fails. |
| 410 | `ConsumerWorkDiscarded` | Warning | `ClientProvidedName`, `ChannelNumber`, `DiscardedCount` | Queued consumer callbacks are dropped at shutdown. One record per channel. |
| 420 | `ConsumerDispatcherFailed` | Warning | `ClientProvidedName`, `ChannelNumber`, exception | Delivering to consumers stops with an unexpected failure. |
| 430 | `messaging.process.exception` | Error | `ClientProvidedName`, `ChannelNumber`, `ConsumerTag`, `DeliveryTag`, exception | A consumer's delivery callback throws. |

## Tracing: `RabbitMQ.Client.Tracing` (5xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 500 | `TracingContextExtractorFailed` | Error | exception | The configured context extractor throws. |
| 501 | `ActivityStartFailed` | Error | exception | An `ActivityListener` callback throws while a span starts. |
| 502 | `ActivityStopFailed` | Error | exception | An `ActivityListener` callback throws while a span stops. |

## Sensitive data and volume

Reply texts from the broker (`ReplyText`, `Reason`, and exceptions built from them) and exceptions thrown by the
application are logged as they are. They can contain data: a `FRAME_ERROR` reply can quote the first bytes of a frame,
which can belong to a message body.

Repeated failures are not rate limited: a callback that always throws writes one record per message. Sample or filter in
the logging system.

## Failures and tracing

A failed publish, delivery callback or connect is logged whether or not it is traced. A publish that the publisher
confirmation rate limiter rejects was never attempted and is only thrown to the caller. Cancellation by the caller, and of a
consumer by channel shutdown, is not logged. When there is a span for the failure, it is `Activity.Current` while the record
is written, so activity tracking puts its IDs on the record.

`OTEL_SEMCONV_EXCEPTION_SIGNAL_OPT_IN` decides only whether the exception is also added to the span. With `logs` it is left
off when the record was written; unset, `logs/dup` or a disabled level keep it on the span.
