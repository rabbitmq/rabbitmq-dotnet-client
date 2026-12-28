# Log events

Set `ConnectionFactory.LoggerFactory` to receive these records. All of them use the category `RabbitMQ.Client`.
Event IDs and names are stable once released.

`ClientProvidedName` is `(unnamed)` when the connection has no client provided name.

The `messaging.*` event names follow an OpenTelemetry convention in Development status and may change.

## Connection (1xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 100 | `ConnectionEstablished` | Information | `ClientProvidedName`, `Host`, `Port` | A connection the application asked for is open. |
| 101 | `ConnectionBlocked` | Warning | `ClientProvidedName`, `Reason` | The broker blocks the connection. |
| 102 | `ConnectionUnblocked` | Information | `ClientProvidedName` | The broker unblocks the connection. |
| 103 | `HeartbeatMissed` | Debug for the first miss in a row, then Warning | `ClientProvidedName`, `MissedHeartbeats` | A heartbeat interval passes without traffic from the broker. |
| 104 | `ConnectionClosedByBroker` | Warning | `ClientProvidedName`, `ReplyCode`, `ReplyText` | The broker sends `connection.close`. |
| 105 | `ConnectionCloseFailed` | Error | `ClientProvidedName`, `Reason`, exception | The connection closes or fails for another reason. |
| 106 | `LateChannelCloseReceived` | Debug | `ClientProvidedName`, `ChannelNumber` | `channel.close` arrives for a channel that is already gone. |
| 107 | `LateChannelCloseOkReceived` | Debug | `ClientProvidedName`, `ChannelNumber` | A late `channel.close-ok` releases a channel number. |
| 108 | `LateFrameDiscarded` | Debug | `ClientProvidedName`, `FrameType`, `ChannelNumber` | A frame for a channel that is already gone is discarded. |
| 109 | `ConnectionReestablished` | Information | `ClientProvidedName`, `Host`, `Port` | Automatic recovery opens a new connection. |
| 120 | `SocketWriteLoopFailed` | Error | `ClientProvidedName`, exception | The background socket write loop fails. |
| 130 | `BodyOwnerDisposeFailed` | Error | exception | The application's message body owner throws from `Dispose`. |

## Automatic recovery (2xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 200 | `RecoveryStarted` | Information | `ClientProvidedName` | A recovery attempt starts. |
| 201 | `RecoverySucceeded` | Information | `ClientProvidedName` | A recovery attempt completes. |
| 202 | `RecoveryAborted` | Warning | `ClientProvidedName` | Closing or disposing the connection stops a reconnect. |
| 203 | `RecoveryCancelled` | Information | `ClientProvidedName` | Recovery fails because the connection is closing. |
| 204 | `ConnectionRecoveryFailed` | Error | exception | A recovery reconnect fails. |
| 205 | `RecoveryAttemptFailed` | Error | `ClientProvidedName`, exception | Recovery fails after the reconnect; it is retried. |
| 206 | `RecoveryCleanupFailed` | Warning | `ClientProvidedName`, exception | Aborting the connection of a failed attempt throws. |
| 207 | `RecoveryLoopFailed` | Error | `ClientProvidedName`, exception | The recovery loop fails unexpectedly. |
| 208 | `RecoveryStopTimedOut` | Warning | `ClientProvidedName` | Closing times out waiting for the recovery loop to stop. |
| 209 | `TopologyRecoveryFailed` | Error | `ClientProvidedName`, exception | An exchange, queue, binding or consumer fails to recover. |
| 210 | `TopologyRecoveryAbandoned` | Information | `ClientProvidedName`, exception | That failure happened while the connection was closing. |
| 211 | `TopologyRecoveryNotRetried` | Information | `ClientProvidedName`, `ExceptionType`, exception | The entity is skipped instead of retrying recovery. |

## Channel (3xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 300 | `ChannelDisposeFailed` | Warning | `ChannelKind`, exception | Disposing an inner channel throws. |
| 301 | `ChannelDeregistrationFailed` | Warning | exception | Deregistering a disposed channel throws. |
| 310 | `CancelOkFailed` | Error | exception | Sending `basic.cancel-ok` fails. |

## Consumer (4xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 400 | `ConsumerCallbackUnhandled` | Information | `Callback`, `ConsumerTag` | A consume-ok or cancel arrives and no consumer handles the tag. |
| 401 | `ChannelShutdownUnhandled` | Information | `Callback` | A channel shutdown reaches the fallback consumer. |
| 402 | `DeliveryUnhandled` | Warning | `ConsumerTag`, `DeliveryTag` | A delivery arrives and no consumer handles the tag. |
| 410 | `ConsumerWorkDiscarded` | Warning | `WorkType`, `ConsumerTag` | Queued consumer work is dropped at shutdown. |
| 420 | `ConsumerDispatcherFailed` | Warning | exception | A consumer dispatcher task ends with an exception. |

## Tracing (5xx)

| ID | Name | Level | Fields | Written when |
|---|---|---|---|---|
| 500 | `TracingContextExtractorFailed` | Error | exception | The configured context extractor throws. |
| 501 | `ActivityStartFailed` | Error | exception | An `ActivityListener` callback throws while a span starts. |
| 502 | `ActivityStopFailed` | Error | exception | An `ActivityListener` callback throws while a span stops. |
| 510 | `messaging.send.exception` | Warning | exception | A traced publish fails and `OTEL_SEMCONV_EXCEPTION_SIGNAL_OPT_IN` is `logs` or `logs/dup`. |
| 511 | `messaging.process.exception` | Error | exception | A traced delivery callback throws and the variable is `logs` or `logs/dup`. |
| 512 | `rabbitmq.client.connection.exception` | Warning | exception | A traced connect or connect attempt fails and the variable is `logs` or `logs/dup`. |
