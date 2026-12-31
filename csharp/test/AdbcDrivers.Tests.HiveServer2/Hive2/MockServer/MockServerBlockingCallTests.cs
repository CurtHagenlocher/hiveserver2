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
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AdbcDrivers.HiveServer2.TestServer;
using AdbcDrivers.Tests.HiveServer2.MockServer;
using Apache.Arrow.Adbc;
using Apache.Arrow.Ipc;
using Xunit;
using Reference = Apache.Hive.Service.Rpc.Thrift.Reference;

namespace AdbcDrivers.Tests.HiveServer2.Hive2.MockServer
{
    /// <summary>
    /// Blocking calls must complete on a thread that work has to be posted back to, such as a UI
    /// thread. While such a thread is blocked it can't run anything posted to it, so an await
    /// anywhere below the call, including in Thrift, must not depend on it.
    /// </summary>
    /// <remarks>
    /// The scenario is only disposed on success: after a deadlock the connection is still in use, so
    /// disposing it would hang the test run instead of reporting the failure.
    /// </remarks>
    [Trait("Category", "MockServer")]
    public class MockServerBlockingCallTests
    {
        private static readonly TimeSpan s_waitLimit = TimeSpan.FromSeconds(10);

        public enum Call
        {
            Connect,
            ExecuteQuery,
            ExecuteUpdate,
            GetObjects,
            GetTableSchema,
            GetTableTypes,
            GetInfo,
            DisposeReader,
            DisposeConnection,

            // Blocking on an async call works too. Reading results has no other blocking form.
            ConnectAsync,
            ExecuteQueryAsync,
            ExecuteUpdateAsync,
            GetObjectsAsync,
            GetTableSchemaAsync,
            GetTableTypesAsync,
            GetInfoAsync,
            ReadNextRecordBatchAsync,
        }

        public static IEnumerable<object[]> Calls()
        {
            foreach (Call call in Enum.GetValues(typeof(Call)))
            {
                yield return new object[] { call, false };
                yield return new object[] { call, true };
            }
        }

        [Theory]
        [MemberData(nameof(Calls))]
        public async Task CompletesOnThreadWithSynchronizationContext(Call call, bool standard)
        {
            MockServerScenario scenario = Create(standard);
            Func<IDisposable?> action = await PrepareAsync(scenario, call);
            IDisposable? result = null;

            await RunOnBlockedContextAsync(context =>
            {
                result = action();
                Assert.Same(context, SynchronizationContext.Current);
            });
            result?.Dispose();
            scenario.Dispose();
        }

        [Theory]
        [MemberData(nameof(Calls))]
        public async Task CompletesOnExclusiveTaskScheduler(Call call, bool standard)
        {
            MockServerScenario scenario = Create(standard);
            Func<IDisposable?> action = await PrepareAsync(scenario, call);

            var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
            Task<IDisposable?> task = Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.None, scheduler);
            await CompletesAsync(task);
            (await task)?.Dispose();
            scenario.Dispose();
        }

        /// <summary>
        /// A blocking call has to wait for a request that is already using the connection. That
        /// request must be able to finish even if it was started by an async call on the same thread.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CompletesWhileAsyncCallFromSameThreadIsInFlight(bool standard)
        {
            MockServerScenario scenario = Create(standard);
            using var received = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            scenario.Stub.OnExecuteStatement = _ =>
            {
                received.Set();
                release.Wait(s_waitLimit);
                return MockResult.SingleBigint(42);
            };
            AdbcStatement statement = scenario.Connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";

            Task<QueryResult>? query = null;
            await RunOnBlockedContextAsync(context =>
            {
                query = statement.ExecuteQueryAsync().AsTask();
                Assert.Same(context, SynchronizationContext.Current);
                Assert.True(received.Wait(s_waitLimit), "The server never received the request.");
                using var timer = new Timer(_ => release.Set(), null, 200, Timeout.Infinite);
                scenario.Connection.GetTableTypes().Dispose();
            });
            await CompletesAsync(query!);
            (await query!).Stream!.Dispose();
            scenario.Dispose();
        }

        /// <summary>
        /// The work may start on another thread after the call has returned. A cancellation before then
        /// must still take effect.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task CancelRightAfterAsyncCallTakesEffect(bool standard, bool update)
        {
            MockServerScenario scenario = Create(standard);
            scenario.Stub.OnGetOperationStatus = _ => Reference.TOperationState.RUNNING_STATE;
            AdbcStatement statement = scenario.Connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";

            Task? execution = null;
            await RunOnBlockedContextAsync(_ =>
            {
                execution = update ? statement.ExecuteUpdateAsync() : statement.ExecuteQueryAsync().AsTask();
                statement.Cancel();
            });

            Assert.True(await Task.WhenAny(execution!, Task.Delay(s_waitLimit)) == execution, "The cancellation was lost.");
            await Assert.ThrowsAsync<TimeoutException>(() => execution!);
            scenario.Dispose();
        }

        private static MockServerScenario Create(bool standard)
        {
            MockServerScenario scenario = standard ? HiveMockServer.CreateStandard() : HiveMockServer.Create();
            scenario.Stub.OnGetCatalogs = _ => MockResult.Builder().String("TABLE_CAT", "main").Build();
            scenario.Stub.OnGetTableTypes = _ => MockResult.Builder().String("TABLE_TYPE", "TABLE").Build();
            scenario.Stub.OnGetColumns = _ => MockResult.Builder()
                .String("TABLE_CAT", "main")
                .String("TABLE_SCHEM", "public")
                .String("TABLE_NAME", "events")
                .String("COLUMN_NAME", "id")
                .Int("DATA_TYPE", -5)
                .String("TYPE_NAME", "BIGINT")
                .Int("COLUMN_SIZE", 19)
                .Tinyint("BUFFER_LENGTH", 8)
                .Int("DECIMAL_DIGITS", 0)
                .Int("NUM_PREC_RADIX", 10)
                .Int("NULLABLE", 1)
                .Build();
            return scenario;
        }

        /// <summary>
        /// Does whatever the call needs beforehand, so that only the call itself runs on the blocked thread.
        /// The call returns anything that has to be disposed afterwards.
        /// </summary>
        private static async Task<Func<IDisposable?>> PrepareAsync(MockServerScenario scenario, Call call)
        {
            AdbcConnection connection = scenario.Connection;
            AdbcStatement statement = connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";
            switch (call)
            {
                case Call.Connect:
                    return () => scenario.Database.Connect(null);
                case Call.ExecuteQuery:
                    return () => statement.ExecuteQuery().Stream;
                case Call.ExecuteUpdate:
                    return () => NoResult(() => statement.ExecuteUpdate());
                case Call.GetObjects:
                    return () => connection.GetObjects(AdbcConnection.GetObjectsDepth.Catalogs, null, null, null, null, null);
                case Call.GetTableSchema:
                    return () => NoResult(() => connection.GetTableSchema("main", "public", "events"));
                case Call.GetTableTypes:
                    return () => connection.GetTableTypes();
                case Call.GetInfo:
                    return () => connection.GetInfo(new[] { AdbcInfoCode.VendorName });
                case Call.DisposeReader:
                    IArrowArrayStream stream = (await statement.ExecuteQueryAsync()).Stream!;
                    return () => NoResult(stream.Dispose);
                case Call.DisposeConnection:
                    return () => NoResult(connection.Dispose);
                case Call.ConnectAsync:
                    return () => scenario.Database.ConnectAsync(null).GetAwaiter().GetResult();
                case Call.ExecuteQueryAsync:
                    return () => statement.ExecuteQueryAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().Stream;
                case Call.ExecuteUpdateAsync:
                    return () => NoResult(() => statement.ExecuteUpdateAsync(CancellationToken.None).GetAwaiter().GetResult());
                case Call.GetObjectsAsync:
                    return () => connection.GetObjectsAsync(AdbcConnection.GetObjectsDepth.Catalogs, null, null, null, null, null).GetAwaiter().GetResult();
                case Call.GetTableSchemaAsync:
                    return () => NoResult(() => connection.GetTableSchemaAsync("main", "public", "events").GetAwaiter().GetResult());
                case Call.GetTableTypesAsync:
                    return () => connection.GetTableTypesAsync().GetAwaiter().GetResult();
                case Call.GetInfoAsync:
                    return () => connection.GetInfoAsync(new[] { AdbcInfoCode.VendorName }).GetAwaiter().GetResult();
                case Call.ReadNextRecordBatchAsync:
                    IArrowArrayStream results = (await statement.ExecuteQueryAsync()).Stream!;
                    return () => results.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult();
                default:
                    throw new ArgumentOutOfRangeException(nameof(call));
            }
        }

        private static IDisposable? NoResult(Action action)
        {
            action();
            return null;
        }

        private static async Task RunOnBlockedContextAsync(Action<SynchronizationContext> action)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var context = new BlockedContext();
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    action(context);
                    completion.SetResult(true);
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            })
            { IsBackground = true };
            thread.Start();
            await CompletesAsync(completion.Task);
        }

        private static async Task CompletesAsync(Task task)
        {
            Assert.True(await Task.WhenAny(task, Task.Delay(s_waitLimit)) == task, "The call deadlocked.");
            await task;
        }

        /// <summary>Stands in for a UI thread that is blocked: whatever is posted to it never runs.</summary>
        private sealed class BlockedContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) { }
        }
    }
}
