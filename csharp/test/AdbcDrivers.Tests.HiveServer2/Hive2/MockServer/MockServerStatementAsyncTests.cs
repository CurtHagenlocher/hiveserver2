/*
 * Copyright (c) 2026 ADBC Drivers Contributors
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *    http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Threading;
using System.Threading.Tasks;
using AdbcDrivers.HiveServer2;
using AdbcDrivers.HiveServer2.Hive2;
using AdbcDrivers.HiveServer2.TestServer;
using AdbcDrivers.Tests.HiveServer2.MockServer;
using Apache.Arrow;
using Apache.Arrow.Adbc;
using Apache.Arrow.Ipc;
using Apache.Hive.Service.Rpc.Thrift;
using Xunit;
using Reference = Apache.Hive.Service.Rpc.Thrift.Reference;

namespace AdbcDrivers.Tests.HiveServer2.Hive2.MockServer
{
    /// <summary>
    /// Exercises the caller's <see cref="CancellationToken"/> when executing statements and reading
    /// results: it stops the work, and is reported distinctly from the driver's own query timeout.
    /// </summary>
    [Trait("Category", "MockServer")]
    public class MockServerStatementAsyncTests
    {
        private static readonly TimeSpan s_waitLimit = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task CallerCancellation_StopsRunningStatement(bool standard, bool update)
        {
            using var scenario = Create(standard);
            Task polled = KeepRunning(scenario.Stub);
            using var statement = CreateStatement(scenario);

            using var cts = new CancellationTokenSource();
            Task execution = Execute(statement, update, cts.Token);
            await CompletesAsync(polled);
            cts.Cancel();

            await CompletesAsync(execution);
            OperationCanceledException ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.Single(scenario.Stub.ExecutedOperations);
            Assert.Equal(scenario.Stub.ExecutedOperations, scenario.Stub.CancelledOperations);

            // The cancelled token must not affect later executions of the same statement.
            scenario.Stub.OnGetOperationStatus = _ => null;
            QueryResult result = await statement.ExecuteQueryAsync();
            result.Stream!.Dispose();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task QueryTimeout_IsReportedAsTimeoutNotCancellation(bool standard, bool update)
        {
            using var scenario = Create(standard);
            _ = KeepRunning(scenario.Stub);
            using var statement = CreateStatement(scenario);
            statement.SetOption(ApacheParameters.QueryTimeoutSeconds, "1");

            using var cts = new CancellationTokenSource();
            Task execution = Execute(statement, update, cts.Token);
            await CompletesAsync(execution);
            await Assert.ThrowsAsync<TimeoutException>(() => execution);
        }

        /// <summary>
        /// The driver closes a failed operation before reporting the failure. Cancelling while it does
        /// so must not hide the server's error, or a timeout that the server noticed first.
        /// </summary>
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task CallerCancellationDuringCleanup_PreservesServerError(bool standard, bool update, bool serverTimeout)
        {
            using var scenario = Create(standard);
            var closing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            scenario.Stub.OnGetOperationStatus = _ => serverTimeout
                ? Reference.TOperationState.TIMEDOUT_STATE
                : Reference.TOperationState.ERROR_STATE;
            scenario.Stub.OnCloseOperation = () =>
            {
                closing.TrySetResult(true);
                return release.Task;
            };
            using var statement = CreateStatement(scenario);

            using var cts = new CancellationTokenSource();
            Task execution = Execute(statement, update, cts.Token);
            try
            {
                await CompletesAsync(closing.Task);
                cts.Cancel();
            }
            finally
            {
                release.TrySetResult(true);
            }

            await CompletesAsync(execution);
            if (serverTimeout)
            {
                await Assert.ThrowsAsync<TimeoutException>(() => execution);
            }
            else
            {
                HiveServer2Exception ex = await Assert.ThrowsAsync<HiveServer2Exception>(() => execution);
                Assert.Equal(AdbcStatusCode.InternalError, ex.Status);
            }
        }

        [Fact]
        public async Task CancelMethod_IsNotReportedAsCallerCancellation()
        {
            using var scenario = Create(standard: false);
            Task polled = KeepRunning(scenario.Stub);
            using var statement = CreateStatement(scenario);

            using var cts = new CancellationTokenSource();
            Task execution = Execute(statement, update: false, cts.Token);
            await CompletesAsync(polled);
            statement.Cancel();

            await CompletesAsync(execution);
            await Assert.ThrowsAsync<TimeoutException>(() => execution);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task PreCancelledToken_DoesNotReachServer(bool standard, bool update)
        {
            using var scenario = Create(standard);
            using var statement = CreateStatement(scenario);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Execute(statement, update, cts.Token));
            Assert.Empty(scenario.Stub.ExecutedOperations);
        }

        /// <summary>
        /// Derived drivers override only the parameterless overloads, so the token overloads must go
        /// through those. This also covers a token that fires after the call has started but before
        /// the driver has set up its own cancellation.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TokenFiresInDerivedOverride_DoesNotReachServer(bool update)
        {
            using var scenario = Create(standard: false);
            using var statement = new DerivedStatement((HiveServer2Connection)scenario.Connection) { SqlQuery = "SELECT 42" };
            using var cts = new CancellationTokenSource();
            statement.BeforeExecute = cts.Cancel;

            Task execution = Execute(statement, update, cts.Token);
            OperationCanceledException ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.Equal(1, statement.Calls);
            Assert.Empty(scenario.Stub.ExecutedOperations);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallerCancellation_InterruptsFetch(bool standard)
        {
            using var scenario = Create(standard);
            var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            scenario.Stub.OnFetchResults = _ =>
            {
                received.TrySetResult(true);
                release.Wait(TimeSpan.FromSeconds(15));
            };
            using var statement = CreateStatement(scenario);
            using IArrowArrayStream stream = (await statement.ExecuteQueryAsync()).Stream!;

            using var cts = new CancellationTokenSource();
            Task read = stream.ReadNextRecordBatchAsync(cts.Token).AsTask();
            try
            {
                await CompletesAsync(received.Task);
                cts.Cancel();
                await CompletesAsync(read);
                OperationCanceledException ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
                Assert.Equal(cts.Token, ex.CancellationToken);
            }
            finally
            {
                release.Set();
            }
        }

        private static MockServerScenario Create(bool standard) =>
            standard ? HiveMockServer.CreateStandard() : HiveMockServer.Create();

        private static AdbcStatement CreateStatement(MockServerScenario scenario)
        {
            AdbcStatement statement = scenario.Connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";
            return statement;
        }

        private static Task Execute(AdbcStatement statement, bool update, CancellationToken cancellationToken) =>
            update ? statement.ExecuteUpdateAsync(cancellationToken) : statement.ExecuteQueryAsync(cancellationToken).AsTask();

        /// <summary>Makes statements run forever; the result completes when the driver first polls.</summary>
        private static Task KeepRunning(HiveServer2StubHandler stub)
        {
            var polled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            stub.OnGetOperationStatus = _ =>
            {
                polled.TrySetResult(true);
                return Reference.TOperationState.RUNNING_STATE;
            };
            return polled.Task;
        }

        private static async Task CompletesAsync(Task task) =>
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(s_waitLimit)));

        private sealed class DerivedStatement : HiveServer2Statement
        {
            public DerivedStatement(HiveServer2Connection connection) : base(connection) { }

            public Action? BeforeExecute { get; set; }

            public int Calls { get; private set; }

            public override async ValueTask<QueryResult> ExecuteQueryAsync()
            {
                Calls++;
                BeforeExecute?.Invoke();
                return await base.ExecuteQueryAsync();
            }

            public override async Task<UpdateResult> ExecuteUpdateAsync()
            {
                Calls++;
                BeforeExecute?.Invoke();
                return await base.ExecuteUpdateAsync();
            }
        }
    }
}
