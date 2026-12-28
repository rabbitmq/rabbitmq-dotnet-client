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
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RabbitMQ.Client.Framing;
using RabbitMQ.Client.Logging;

namespace RabbitMQ.Client.Impl
{
    internal sealed partial class Connection
    {
        public Task UpdateSecretAsync(string newSecret, string reason,
            CancellationToken cancellationToken)
        {
            return _channel0.UpdateSecretAsync(newSecret, reason, cancellationToken);
        }

        internal void NotifyReceivedCloseOk()
        {
            MaybeTerminateMainloopAndStopHeartbeatTimers(cancelMainLoop: true);
            _closed = true;
        }

        internal Task HandleConnectionBlockedAsync(string reason, CancellationToken cancellationToken)
        {
            Log.Blocked(_config.Logger, _config.LogClientProvidedName, reason);
            if (!_connectionBlockedAsyncWrapper.IsEmpty)
            {
                return _connectionBlockedAsyncWrapper.InvokeAsync(this, new ConnectionBlockedEventArgs(reason, cancellationToken));
            }
            return Task.CompletedTask;
        }

        internal Task HandleConnectionUnblockedAsync(CancellationToken cancellationToken)
        {
            Log.Unblocked(_config.Logger, _config.LogClientProvidedName);
            if (!_connectionUnblockedAsyncWrapper.IsEmpty)
            {
                return _connectionUnblockedAsyncWrapper.InvokeAsync(this, AsyncEventArgs.CreateOrDefault(cancellationToken));
            }
            return Task.CompletedTask;
        }

        private async ValueTask StartAndTuneAsync(CancellationToken cancellationToken)
        {
            var connectionStartCell = new TaskCompletionSource<ConnectionStartDetails?>(TaskCreationOptions.RunContinuationsAsynchronously);

#if NET
            using CancellationTokenRegistration ctr = cancellationToken.UnsafeRegister((object? state) =>
            {
                if (state != null)
                {
                    var csc = (TaskCompletionSource<ConnectionStartDetails>)state;
                    csc.TrySetCanceled(cancellationToken);
                }
            }, connectionStartCell);
#else
            using CancellationTokenRegistration ctr = cancellationToken.Register((object state) =>
            {
                var csc = (TaskCompletionSource<ConnectionStartDetails>)state;
                csc.TrySetCanceled(cancellationToken);
            }, state: connectionStartCell, useSynchronizationContext: false);
#endif

            // Socket read timeouts do not apply to async reads (#1492), so a peer that accepts the
            // connection and never sends connection.start hung this attempt, and recovery with it. #1871.
            using var connectionStartTimeout = new CancellationTokenSource(
                InternalConstants.ClampToCancellationTokenSourceDelay(_config.HandshakeContinuationTimeout));
            using CancellationTokenRegistration timeoutRegistration = connectionStartTimeout.Token.Register(
                static state => ((TaskCompletionSource<ConnectionStartDetails?>)state!).TrySetResult(null),
                connectionStartCell);

            _channel0.m_connectionStartCell = connectionStartCell;
            _channel0.HandshakeContinuationTimeout = _config.HandshakeContinuationTimeout;
            _frameHandler.ReadTimeout = _config.HandshakeContinuationTimeout;

            await _frameHandler.SendProtocolHeaderAsync(cancellationToken)
                .ConfigureAwait(false);

            Task<ConnectionStartDetails?> csct = connectionStartCell.Task;
            ConnectionStartDetails? connectionStart = await csct.ConfigureAwait(false);

            if (connectionStart is null || csct.IsCanceled)
            {
                const string msg = "connection.start was never received, likely due to a network timeout";
                throw new IOException(msg, _channel0.ConnectionStartException);
            }

            ServerProperties = connectionStart.m_serverProperties;
            ServerAcceptsConsumerCancelOk = ServerHasCapability(ServerProperties, AcceptConsumerCancelOkCapability);

            var serverVersion = new AmqpVersion(connectionStart.m_versionMajor, connectionStart.m_versionMinor);
            if (!serverVersion.Equals(Protocol.Version))
            {
                /*
                 * Note:
                 * FinishCloseAsync will cancel the main loop
                 */
                MaybeTerminateMainloopAndStopHeartbeatTimers();
                await FinishCloseAsync(cancellationToken)
                    .ConfigureAwait(false);
                throw new ProtocolVersionMismatchException(Protocol.MajorVersion, Protocol.MinorVersion, serverVersion.Major, serverVersion.Minor);
            }

            // FIXME: parse out locales properly!
            ConnectionTuneDetails connectionTune = default;
            bool tuned = false;
            try
            {
                string mechanismsString = Encoding.UTF8.GetString(connectionStart.m_mechanisms);
                IAuthMechanismFactory mechanismFactory = GetAuthMechanismFactory(mechanismsString);
                IAuthMechanism mechanism = mechanismFactory.GetInstance();
                byte[]? challenge = null;
                int challenges = 0;
                do
                {
                    byte[] response = await mechanism.HandleChallengeAsync(challenge, _config, cancellationToken)
                        .ConfigureAwait(false);
                    ConnectionSecureOrTune res;
                    if (challenge is null)
                    {
                        res = await _channel0.ConnectionStartOkAsync(ClientProperties,
                            mechanismFactory.Name, response, "en_US", cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        res = await _channel0.ConnectionSecureOkAsync(response, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (res.m_challenge is null)
                    {
                        connectionTune = res.m_tuneDetails.GetValueOrDefault();
                        tuned = true;
                    }
                    else
                    {
                        // A peer that never stops challenging would otherwise keep the handshake
                        // going, and the mechanism answering, indefinitely. #2077.
                        if (++challenges > MaxSaslChallenges)
                        {
                            throw new ProtocolViolationException(
                                $"The broker sent more than {MaxSaslChallenges} connection.secure challenges.");
                        }

                        challenge = res.m_challenge;
                    }
                }
                while (!tuned);
            }
            catch (OperationInterruptedException e)
            {
                if (e.ShutdownReason != null && e.ShutdownReason.ReplyCode == Constants.AccessRefused)
                {
                    throw new AuthenticationFailureException(e.ShutdownReason.ReplyText);
                }
                throw new PossibleAuthenticationFailureException(
                    "Possibly caused by authentication failure", e);
            }

            ushort channelMax = (ushort)NegotiatedMaxValue(_config.MaxChannelCount, connectionTune.m_channelMax);
            _sessionManager = new SessionManager(this, channelMax, _config.MaxInboundMessageBodySize);

            uint frameMax = NegotiateFrameMax(_config.MaxFrameSize, connectionTune.m_frameMax);
            FrameMax = frameMax;
            MaxPayloadSize = MaxPayloadSizeFor(frameMax);

            uint heartbeatInSeconds = NegotiatedMaxValue((uint)_config.HeartbeatInterval.TotalSeconds, (uint)connectionTune.m_heartbeatInSeconds);
            Heartbeat = TimeSpan.FromSeconds(heartbeatInSeconds);

            await _channel0.ConnectionTuneOkAsync(channelMax, frameMax, (ushort)Heartbeat.TotalSeconds, cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // now we can start heartbeat timers
            cancellationToken.ThrowIfCancellationRequested();
            MaybeStartHeartbeatTimers();
        }

        // SCRAM needs two challenges; this leaves room for longer mechanisms.
        internal const int MaxSaslChallenges = 10;

        private IAuthMechanismFactory GetAuthMechanismFactory(string supportedMechanismNames)
        {
            // Our list is in order of preference, the server one is not.
            foreach (IAuthMechanismFactory factory in _config.AuthMechanisms)
            {
#if NET
                if (supportedMechanismNames.Contains(factory.Name, StringComparison.OrdinalIgnoreCase))
#else
                if (supportedMechanismNames.IndexOf(factory.Name, StringComparison.OrdinalIgnoreCase) >= 0)
#endif
                {
                    return factory;
                }
            }

            throw new IOException($"No compatible authentication mechanism found - server offered [{supportedMechanismNames}]");
        }

        // Zero means no limit. GHSA-qqh4-4hmj-6ph2.
        internal static uint NegotiateFrameMax(uint clientValue, uint serverValue)
        {
            uint frameMax = NegotiatedMaxValue(clientValue, serverValue);
            if (frameMax != 0 && frameMax < Constants.FrameMinSize)
            {
                throw new ProtocolViolationException(
                    $"Negotiated frame_max of {frameMax} is below the AMQP minimum of {Constants.FrameMinSize} " +
                    $"(client requested {clientValue}, server offered {serverValue}).");
            }

            return frameMax;
        }

        // A frame_max too large for an int body payload means no limit, rather than wrapping negative.
        internal static int MaxPayloadSizeFor(uint frameMax)
        {
            uint payload = frameMax - (uint)Client.Impl.Framing.BaseFrameSize;
            return frameMax == 0 || payload > int.MaxValue ? int.MaxValue : (int)payload;
        }

        private static uint NegotiatedMaxValue(uint clientValue, uint serverValue)
        {
            return (clientValue == 0 || serverValue == 0) ?
                Math.Max(clientValue, serverValue) :
                Math.Min(clientValue, serverValue);
        }
    }
}
