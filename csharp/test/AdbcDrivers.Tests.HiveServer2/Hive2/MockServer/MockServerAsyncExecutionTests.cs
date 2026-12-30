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
using AdbcDrivers.HiveServer2.TestServer;
using AdbcDrivers.Tests.HiveServer2.Impala.MockServer;
using AdbcDrivers.Tests.HiveServer2.MockServer;
using AdbcDrivers.Tests.HiveServer2.Spark.MockServer;
using Apache.Arrow;
using Apache.Arrow.Adbc;
using Apache.Hive.Service.Rpc.Thrift.Reference;
using Xunit;

namespace AdbcDrivers.Tests.HiveServer2.Hive2.MockServer
{
    /// <summary>
    /// Statements are submitted with <c>runAsync</c> so that the server returns the
    /// operation handle before the statement completes; the driver then polls for the
    /// outcome.
    /// </summary>
    [Trait("Category", "MockServer")]
    public class MockServerAsyncExecutionTests
    {
        public enum Flavor
        {
            Hive,
            Impala,
            Spark,
        }

        [Theory]
        [InlineData(Flavor.Hive)]
        [InlineData(Flavor.Impala)]
        [InlineData(Flavor.Spark)]
        public async Task ExecuteStatement_RequestsAsyncExecution(Flavor flavor)
        {
            TExecuteStatementReq? request = null;
            var stub = new HiveServer2StubHandler
            {
                OnExecuteStatement = req =>
                {
                    request = req;
                    return MockResult.SingleBigint(42);
                },
            };
            using MockServerScenario scenario = flavor switch
            {
                Flavor.Hive => HiveMockServer.Create(stub),
                Flavor.Impala => ImpalaMockServer.Create(stub),
                Flavor.Spark => SparkMockServer.Create(stub),
                _ => throw new ArgumentOutOfRangeException(nameof(flavor)),
            };
            await AssertQueryReturns42(scenario);
            Assert.NotNull(request);
            Assert.True(request!.RunAsync);
        }

        [Fact]
        public async Task ShortOperation_DoesNotWaitForFullPollInterval()
        {
            var parameters = MockServerScenario.CopyParameters(HiveMockServer.DefaultParameters);
            parameters[ApacheParameters.PollTimeMilliseconds] = "60000";
            int polls = 0;
            var stub = new HiveServer2StubHandler
            {
                OnGetOperationStatus = _ => Interlocked.Increment(ref polls) switch
                {
                    1 => TOperationState.PENDING_STATE,
                    2 or 3 => TOperationState.RUNNING_STATE,
                    _ => null,
                },
            };
            using var scenario = HiveMockServer.Create(stub, parameters);

            Task query = AssertQueryReturns42(scenario);
            Assert.Same(query, await Task.WhenAny(query, Task.Delay(TimeSpan.FromSeconds(10))));
            await query;
            Assert.True(polls >= 4, $"Expected the driver to poll until the operation finished, but it polled {polls} time(s).");
        }

        /// <summary>
        /// The server enforces the query timeout too, so it can report the timeout before the driver's own
        /// timer fires. Callers should see the same exception either way.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OperationTimedOutOnServer_ThrowsTimeoutException(bool update)
        {
            var stub = new HiveServer2StubHandler { OnGetOperationStatus = _ => TOperationState.TIMEDOUT_STATE };
            using var scenario = HiveMockServer.Create(stub);
            using var statement = scenario.NewStatement();
            statement.SqlQuery = "SELECT 42";

            await Assert.ThrowsAsync<TimeoutException>(async () =>
            {
                if (update) await statement.ExecuteUpdateAsync();
                else await statement.ExecuteQueryAsync();
            });
        }

        private static async Task AssertQueryReturns42(MockServerScenario scenario)
        {
            using var statement = scenario.NewStatement();
            statement.SqlQuery = "SELECT 42";
            QueryResult result = await statement.ExecuteQueryAsync();
            using var stream = result.Stream!;
            using var batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
            Assert.Equal(42L, Assert.IsType<Int64Array>(batch!.Column(0)).GetValue(0));
        }
    }
}
