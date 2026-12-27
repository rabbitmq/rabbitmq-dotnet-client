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
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Test
{
    public static class FakeLogging
    {
        public static ILoggerFactory CreateFactory(FakeLogCollector logs, Action<EventId> onLog = null,
            LogLevel minimumLevel = LogLevel.Trace)
        {
            var providers = new ILoggerProvider[] { new FakeLoggerProvider(logs), new CallbackLoggerProvider(onLog) };
            return new LoggerFactory(providers, new LoggerFilterOptions { MinLevel = minimumLevel });
        }

        public static int CountOf(this FakeLogCollector logs, string eventName) =>
            logs.GetSnapshot().Count(r => r.Id.Name == eventName);
    }

    // FakeLogger does not record ambient state such as Activity.Current.
    public sealed class CallbackLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly Action<EventId> _onLog;

        public CallbackLoggerProvider(Action<EventId> onLog) => _onLog = onLog;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => _onLog?.Invoke(eventId);

        public void Dispose()
        {
        }
    }
}
