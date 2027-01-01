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
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AdbcDrivers.HiveServer2;
using AdbcDrivers.HiveServer2.Hive2;
using AdbcDrivers.HiveServer2.TestServer;
using AdbcDrivers.Tests.HiveServer2.MockServer;
using Apache.Arrow;
using Apache.Arrow.Adbc;
using Apache.Hive.Service.Rpc.Thrift;
using Thrift.Protocol;
using Thrift.Protocol.Entities;
using Thrift.Transport;
using Xunit;
using Reference = Apache.Hive.Service.Rpc.Thrift.Reference;

namespace AdbcDrivers.Tests.HiveServer2.Hive2.MockServer
{
    [Trait("Category", "MockServer")]
    public class MockServerCancellationTests
    {
        [Fact]
        public async Task ConcurrentHttpQueries_DoNotInterleaveRequests()
        {
            var headerWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler
            {
                OnExecuteStatement = request => request.Statement switch
                {
                    "SELECT 1" => MockResult.SingleBigint(1),
                    "SELECT 2" => MockResult.SingleBigint(2),
                    _ => throw new InvalidOperationException($"Unexpected statement: {request.Statement}"),
                },
            };
            using var server = new HiveServer2TestServer(stub);
            var parameters = MockServerScenario.CopyParameters(HiveMockServer.DefaultParameters);
            parameters[AdbcOptions.Uri] = server.Uri.AbsoluteUri;
            parameters[ApacheParameters.QueryTimeoutSeconds] = "5";
            using var connection = new CancellationTestConnection(parameters);
            await connection.OpenAsync();
            int executeRequests = 0;
            connection.Protocol.AfterMessageBeginAsync = async message =>
            {
                if (message == "ExecuteStatement" && Interlocked.Increment(ref executeRequests) == 1)
                {
                    headerWritten.SetResult(true);
                    await releaseRequest.Task;
                }
            };
            using var firstStatement = connection.CreateStatement();
            using var secondStatement = connection.CreateStatement();
            firstStatement.SqlQuery = "SELECT 1";
            secondStatement.SqlQuery = "SELECT 2";
            Task<QueryResult> first = firstStatement.ExecuteQueryAsync().AsTask();
            Task<QueryResult> second;
            try
            {
                Assert.Same(headerWritten.Task,
                    await Task.WhenAny(headerWritten.Task, Task.Delay(TimeSpan.FromSeconds(10))));
                second = secondStatement.ExecuteQueryAsync().AsTask();
            }
            finally
            {
                releaseRequest.SetResult(true);
            }

            QueryResult[] results = await Task.WhenAll(first, second);
            using var firstStream = results[0].Stream!;
            using var secondStream = results[1].Stream!;
            using var firstBatch = await firstStream.ReadNextRecordBatchAsync();
            using var secondBatch = await secondStream.ReadNextRecordBatchAsync();
            Assert.NotNull(firstBatch);
            Assert.NotNull(secondBatch);
            Assert.Equal(1L, Assert.IsType<Int64Array>(firstBatch.Column(0)).GetValue(0));
            Assert.Equal(2L, Assert.IsType<Int64Array>(secondBatch.Column(0)).GetValue(0));
        }

        [Theory]
        [InlineData("ExecuteStatement", false)]
        [InlineData("ExecuteStatement", true)]
        [InlineData("GetOperationStatus", false)]
        [InlineData("GetOperationStatus", true)]
        public async Task CancelDuringSerialization_PreservesCleanupAndNextQuery(string method, bool afterField)
        {
            var statements = new List<string>();
            var stub = new HiveServer2StubHandler
            {
                OnExecuteStatement = request =>
                {
                    statements.Add(request.Statement);
                    return MockResult.SingleBigint(42);
                },
            };
            using var server = new HiveServer2TestServer(stub);
            var parameters = MockServerScenario.CopyParameters(HiveMockServer.DefaultParameters);
            parameters[AdbcOptions.Uri] = server.Uri.AbsoluteUri;
            using var connection = new CancellationTestConnection(parameters);
            await connection.OpenAsync();
            using var statement = CreateStatement(connection, runAsync: false);
            statement.SqlQuery = "SELECT cancelled";

            bool cancelled = false;
            connection.Protocol.OnWrite = (message, fieldWritten) =>
            {
                if (!cancelled && message == method && fieldWritten == afterField)
                {
                    cancelled = true;
                    statement.Cancel();
                }
            };

            await Assert.ThrowsAsync<TimeoutException>(() => statement.ExecuteQueryAsync().AsTask());
            Assert.True(cancelled);
            if (method == "GetOperationStatus")
            {
                // The driver's best-effort CancelOperation catches failures, so
                // require a real Thrift reply, not merely a cancellation exception.
                Assert.Contains("CancelOperation", connection.Protocol.Responses);
            }
            Assert.Equal(method == "ExecuteStatement" ? 0 : 1, statements.Count);

            statement.SqlQuery = "SELECT 42";
            QueryResult result = await statement.ExecuteQueryAsync();
            using var stream = result.Stream!;
            using var batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
            Assert.Equal(42L, Assert.IsType<Int64Array>(batch.Column(0)).GetValue(0));
            Assert.Equal("SELECT 42", statements[statements.Count - 1]);
        }

        [Fact]
        public async Task CancelDuringHttpRequest_DoesNotWaitForServerResponse()
        {
            var requestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler
            {
                OnExecuteStatement = _ =>
                {
                    requestReceived.SetResult(true);
                    if (!releaseResponse.Task.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("The test did not release the server response.");
                    }
                    return MockResult.SingleBigint(42);
                },
            };
            using var scenario = HiveMockServer.Create(stub);
            using var statement = CreateStatement(scenario.Connection, runAsync: false);
            statement.SqlQuery = "SELECT 42";
            Task<QueryResult> execution = statement.ExecuteQueryAsync().AsTask();
            try
            {
                Assert.Same(requestReceived.Task,
                    await Task.WhenAny(requestReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));
                statement.Cancel();
                Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(10))));
                await Assert.ThrowsAsync<TimeoutException>(() => execution);
            }
            finally
            {
                releaseResponse.SetResult(true);
            }
        }

        // Regression tests for https://github.com/adbc-drivers/hiveserver2/issues/126:
        // a statement cancelled while ExecuteStatement is in flight must be cancelled on
        // the server, which requires waiting for the response that carries its handle.
        // The driver only waits when the request uses runAsync or direct results; the
        // tests that pass runAsync: false cover requests that are interrupted at once.

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task CancelWhileAwaitingExecuteResponse_CancelsOnServerAndPreservesConnection(bool standard, bool update)
        {
            using var gate = new ExecuteGate();
            using var scenario = CreateScenario(standard, gate.Stub);
            using var statement = CreateStatement(scenario.Connection);
            statement.SqlQuery = "SELECT 42";
            Task execution = update
                ? statement.ExecuteUpdateAsync()
                : statement.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();
            statement.Cancel();
            Assert.NotSame(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromMilliseconds(200))));
            Assert.Empty(gate.Stub.CancelledOperations);

            gate.Release();
            await Assert.ThrowsAsync<TimeoutException>(() => execution);
            Assert.Single(gate.Stub.ExecutedOperations);
            Assert.Equal(gate.Stub.ExecutedOperations, gate.Stub.CancelledOperations);
            Assert.Equal(gate.Stub.ExecutedOperations, gate.Stub.ClosedOperations);

            await AssertQuerySucceeds(scenario.Connection);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task QueryTimeoutWhileAwaitingExecuteResponse_CancelsOnServer(bool standard)
        {
            using var gate = new ExecuteGate();
            using var scenario = CreateScenario(standard, gate.Stub, queryTimeoutSeconds: "1");
            using var statement = CreateStatement(scenario.Connection);
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();
            await WaitForTimeoutAsync(statement);
            Assert.NotSame(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromMilliseconds(200))));
            Assert.Empty(gate.Stub.CancelledOperations);

            gate.Release();
            await Assert.ThrowsAsync<TimeoutException>(() => execution);
            Assert.Single(gate.Stub.ExecutedOperations);
            Assert.Equal(gate.Stub.ExecutedOperations, gate.Stub.CancelledOperations);
        }

        [Fact]
        public async Task CancelWhileStatementIsRunning_CancelsOnServer()
        {
            var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int polls = 0;
            var stub = new HiveServer2StubHandler();
            stub.OnGetOperationStatus = _ =>
            {
                if (Interlocked.Increment(ref polls) == 3) running.TrySetResult(true);
                return Reference.TOperationState.RUNNING_STATE;
            };
            using var scenario = CreateScenario(standard: false, stub);
            using var statement = scenario.NewStatement();
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            Assert.Same(running.Task, await Task.WhenAny(running.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            statement.Cancel();

            await Assert.ThrowsAsync<TimeoutException>(() => execution);
            Assert.Single(stub.ExecutedOperations);
            Assert.Equal(stub.ExecutedOperations, stub.CancelledOperations);
            Assert.Equal(stub.ExecutedOperations, stub.ClosedOperations);

            stub.OnGetOperationStatus = _ => null;
            await AssertQuerySucceeds(scenario.Connection);
        }

        // Hive holds a status request open while the operation runs, so over a socket a cancellation
        // often arrives during one. CancelOperation can only be sent once that request is answered.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CancelWhileAwaitingStandardOperationStatus_CancelsOnServer(bool serverAnswers)
        {
            var polling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler();
            stub.OnGetOperationStatus = _ =>
            {
                polling.TrySetResult(true);
                if (!release.Task.Wait(TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("The test did not release the server response.");
                }
                return Reference.TOperationState.RUNNING_STATE;
            };
            using var scenario = CreateScenario(standard: true, stub);
            var connection = (HiveServer2Connection)scenario.Connection;
            if (!serverAnswers) ShortenGracePeriod(connection);
            using var statement = scenario.NewStatement();
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            try
            {
                Assert.Same(polling.Task, await Task.WhenAny(polling.Task, Task.Delay(TimeSpan.FromSeconds(10))));
                statement.Cancel();
                if (serverAnswers) release.SetResult(true);

                Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(5))));
                await Assert.ThrowsAsync<TimeoutException>(() => execution);
                Assert.Equal(!serverAnswers, ((ThreadSafeClient)connection.Client).IsInvalidated);
                if (serverAnswers)
                {
                    Assert.Equal(stub.ExecutedOperations, stub.CancelledOperations);
                    Assert.Equal(stub.ExecutedOperations, stub.ClosedOperations);
                    stub.OnGetOperationStatus = _ => null;
                    await AssertQuerySucceeds(connection);
                }
                else
                {
                    Assert.Empty(stub.CancelledOperations);
                }
            }
            finally
            {
                release.TrySetResult(true);
            }
        }

        [Fact]
        public async Task CancelWhileAwaitingStandardOperationStatus_CancelsOnServerBeforeQueuedStatementRuns()
        {
            var polling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler();
            stub.OnGetOperationStatus = _ =>
            {
                if (polling.Task.IsCompleted) return null;
                polling.SetResult(true);
                if (!release.Task.Wait(TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("The test did not release the server response.");
                }
                return Reference.TOperationState.RUNNING_STATE;
            };
            int cancelledBeforeQueued = -1;
            stub.OnExecuteStatement = request =>
            {
                if (request.Statement == "SELECT queued") cancelledBeforeQueued = stub.CancelledOperations.Count;
                return MockResult.SingleBigint(42);
            };
            using var scenario = CreateScenario(standard: true, stub);
            using var cancelled = scenario.NewStatement();
            using var queued = scenario.NewStatement();
            cancelled.SqlQuery = "SELECT cancelled";
            queued.SqlQuery = "SELECT queued";
            Task cancelledExecution = cancelled.ExecuteQueryAsync().AsTask();
            Assert.Same(polling.Task, await Task.WhenAny(polling.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Task<QueryResult> queuedExecution = queued.ExecuteQueryAsync().AsTask();
            cancelled.Cancel();
            release.SetResult(true);

            await Assert.ThrowsAsync<TimeoutException>(() => cancelledExecution);
            using var stream = (await queuedExecution).Stream!;
            Assert.Equal(1, cancelledBeforeQueued);
            Assert.Single(stub.CancelledOperations);
        }

        // Time spent waiting for another statement's request must not use up the time allowed for
        // cancelling, or the cancellation would never be sent.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelWhileConnectionIsBusy_StillCancelsOnServer(bool standard)
        {
            var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler();
            stub.OnGetOperationStatus = _ =>
            {
                if (release.Task.IsCompleted) return null;
                running.TrySetResult(true);
                return Reference.TOperationState.RUNNING_STATE;
            };
            stub.OnExecuteStatement = request =>
            {
                if (request.Statement == "SELECT busy")
                {
                    busy.SetResult(true);
                    if (!release.Task.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("The test did not release the server response.");
                    }
                }
                return MockResult.SingleBigint(42);
            };
            using var scenario = CreateScenario(standard, stub);
            ShortenGracePeriod((HiveServer2Connection)scenario.Connection);
            using var cancelled = scenario.NewStatement();
            using var other = scenario.NewStatement();
            cancelled.SqlQuery = "SELECT cancelled";
            other.SqlQuery = "SELECT busy";
            Task cancelledExecution = cancelled.ExecuteQueryAsync().AsTask();
            Assert.Same(running.Task, await Task.WhenAny(running.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Task<QueryResult> otherExecution = other.ExecuteQueryAsync().AsTask();
            Assert.Same(busy.Task, await Task.WhenAny(busy.Task, Task.Delay(TimeSpan.FromSeconds(10))));

            cancelled.Cancel();
            // Much longer than the shortened grace period.
            await Task.Delay(TimeSpan.FromSeconds(1));
            release.SetResult(true);

            await Assert.ThrowsAsync<TimeoutException>(() => cancelledExecution);
            using var stream = (await otherExecution).Stream!;
            Assert.True(stub.ExecutedOperations.TryPeek(out Guid first));
            Assert.Equal(new[] { first }, stub.CancelledOperations);
            Assert.Equal(new[] { first }, stub.ClosedOperations);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelWhileStatementIsRunning_DoesNotWaitIndefinitelyForServerToCancel(bool standard)
        {
            var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler { OnCancelOperation = () => releaseCancel.Task };
            stub.OnGetOperationStatus = _ =>
            {
                running.TrySetResult(true);
                return Reference.TOperationState.RUNNING_STATE;
            };
            using var scenario = CreateScenario(standard, stub, queryTimeoutSeconds: "0");
            var connection = (HiveServer2Connection)scenario.Connection;
            // Long enough for a status request that is in progress to be answered.
            Assert.IsType<ThreadSafeClient>(connection.Client).CancellationGracePeriod = TimeSpan.FromSeconds(1);
            using var statement = scenario.NewStatement();
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            try
            {
                Assert.Same(running.Task, await Task.WhenAny(running.Task, Task.Delay(TimeSpan.FromSeconds(10))));
                statement.Cancel();
                Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(5))));
                await Assert.ThrowsAsync<TimeoutException>(() => execution);
                Assert.Single(stub.CancelledOperations);
            }
            finally
            {
                releaseCancel.SetResult(true);
            }
        }

        public enum ExecuteOutcome
        {
            FinishedDirectResults,
            ClosedDirectResults,
            FailedDirectResults,
            ErrorStatus,
        }

        // Whatever the response says, a cancellation that was already requested must win: it is
        // reported as such, and any operation the server left open is cancelled and closed.
        [Theory]
        [InlineData(ExecuteOutcome.FinishedDirectResults)]
        [InlineData(ExecuteOutcome.ClosedDirectResults)]
        [InlineData(ExecuteOutcome.FailedDirectResults)]
        [InlineData(ExecuteOutcome.ErrorStatus)]
        public async Task CancelWhileAwaitingExecuteResponse_TakesPrecedenceOverOutcome(ExecuteOutcome outcome)
        {
            using var gate = new ExecuteGate();
            using var server = new HiveServer2TestServer(gate.Stub);
            var parameters = MockServerScenario.CopyParameters(HiveMockServer.DefaultParameters);
            parameters[AdbcOptions.Uri] = server.Uri.AbsoluteUri;
            using var connection = new CancellationTestConnection(parameters)
            {
                OnExecuteResponse = response => ApplyOutcome(response, outcome),
            };
            await connection.OpenAsync();
            using var statement = new ConfiguredStatement(
                connection, request => request.GetDirectResults = new TSparkGetDirectResults(maxRows: 100));
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();
            statement.Cancel();
            gate.Release();

            await Assert.ThrowsAsync<TimeoutException>(() => execution);
            Assert.Single(gate.Stub.ExecutedOperations);
            Assert.DoesNotContain("GetOperationStatus", connection.Protocol.Requests);
            // Direct results can report that the server has already closed the operation.
            int expected = outcome == ExecuteOutcome.ClosedDirectResults ? 0 : 1;
            Assert.Equal(expected, gate.Stub.CancelledOperations.Count);
            Assert.Equal(expected, gate.Stub.ClosedOperations.Count);
        }

        [Fact]
        public async Task CancelWhileAwaitingExecuteResponse_CancelsOnServerBeforeQueuedStatementRuns()
        {
            using var gate = new ExecuteGate();
            using var scenario = CreateScenario(standard: false, gate.Stub);
            using var cancelled = CreateStatement(scenario.Connection);
            using var queued = CreateStatement(scenario.Connection);
            cancelled.SqlQuery = "SELECT cancelled";
            queued.SqlQuery = "SELECT queued";
            Func<Reference.TExecuteStatementReq, MockResult> respond = gate.Stub.OnExecuteStatement;
            int cancelledBeforeQueued = -1;
            gate.Stub.OnExecuteStatement = request =>
            {
                if (request.Statement == queued.SqlQuery) cancelledBeforeQueued = gate.Stub.CancelledOperations.Count;
                return respond(request);
            };

            Task cancelledExecution = cancelled.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();
            Task<QueryResult> queuedExecution = queued.ExecuteQueryAsync().AsTask();
            cancelled.Cancel();
            gate.Release();

            await Assert.ThrowsAsync<TimeoutException>(() => cancelledExecution);
            using var stream = (await queuedExecution).Stream!;
            Assert.Equal(1, cancelledBeforeQueued);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelWhileAwaitingExecuteResponse_DoesNotWaitIndefinitelyForServerToCancel(bool standard)
        {
            using var gate = new ExecuteGate();
            var releaseCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gate.Stub.OnCancelOperation = () => releaseCancel.Task;
            using var scenario = CreateScenario(standard, gate.Stub, queryTimeoutSeconds: "0");
            var connection = (HiveServer2Connection)scenario.Connection;
            // Long enough for the ExecuteStatement response to arrive in time.
            Assert.IsType<ThreadSafeClient>(connection.Client).CancellationGracePeriod = TimeSpan.FromSeconds(1);
            using var statement = CreateStatement(connection);
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();
            statement.Cancel();
            gate.Release();
            try
            {
                Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(5))));
                await Assert.ThrowsAsync<TimeoutException>(() => execution);
                Assert.Single(gate.Stub.CancelledOperations);
                // The interrupted CancelOperation leaves a socket stream in an unknown state.
                Assert.Equal(standard, ((ThreadSafeClient)connection.Client).IsInvalidated);
            }
            finally
            {
                releaseCancel.SetResult(true);
            }
        }

        [Fact]
        public async Task StandardExecuteResponseFailsAfterCancel_InvalidatesConnection()
        {
            using var server = new HiveServer2StandardTestServer(new HiveServer2StubHandler());
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = CreateStatement(connection);
            statement.SqlQuery = "SELECT 42";
            connection.Protocol.OnRead = message =>
            {
                if (message == "ExecuteStatement")
                {
                    statement.Cancel();
                    throw new TTransportException(TTransportException.ExceptionType.EndOfFile, "connection lost");
                }
            };

            await Assert.ThrowsAsync<TimeoutException>(() => statement.ExecuteQueryAsync().AsTask());
            await AssertStandardConnectionInvalidated(connection);
        }

        private static void ApplyOutcome(TExecuteStatementResp response, ExecuteOutcome outcome)
        {
            var success = new TStatus(TStatusCode.SUCCESS_STATUS);
            switch (outcome)
            {
                case ExecuteOutcome.FinishedDirectResults:
                case ExecuteOutcome.ClosedDirectResults:
                    response.DirectResults = new TSparkDirectResults
                    {
                        OperationStatus = new TGetOperationStatusResp(success) { OperationState = TOperationState.FINISHED_STATE },
                        ResultSetMetadata = new TGetResultSetMetadataResp(success) { Schema = new TTableSchema(new List<TColumnDesc>()) },
                    };
                    if (outcome == ExecuteOutcome.ClosedDirectResults)
                    {
                        response.DirectResults.CloseOperation = new TCloseOperationResp(success);
                    }
                    break;
                case ExecuteOutcome.FailedDirectResults:
                    response.DirectResults = new TSparkDirectResults
                    {
                        OperationStatus = new TGetOperationStatusResp(success)
                        {
                            OperationState = TOperationState.ERROR_STATE,
                            DisplayMessage = "statement failed",
                        },
                    };
                    break;
                case ExecuteOutcome.ErrorStatus:
                    response.Status = new TStatus(TStatusCode.ERROR_STATUS) { ErrorMessage = "statement failed" };
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(outcome));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelWhileAwaitingExecuteResponse_GivesUpAfterGracePeriod(bool standard)
        {
            using var gate = new ExecuteGate();
            using var scenario = CreateScenario(standard, gate.Stub);
            ShortenGracePeriod((HiveServer2Connection)scenario.Connection);
            using var statement = CreateStatement(scenario.Connection);
            statement.SqlQuery = "SELECT 42";
            Task execution = statement.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();
            statement.Cancel();
            // The server never answers while the gate is closed.
            Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(5))));
            await Assert.ThrowsAsync<TimeoutException>(() => execution);
            Assert.Empty(gate.Stub.CancelledOperations);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelQueuedStatement_TakesEffectImmediatelyWithoutReachingServer(bool standard)
        {
            using var gate = new ExecuteGate();
            using var scenario = CreateScenario(standard, gate.Stub);
            using var first = CreateStatement(scenario.Connection);
            using var queued = CreateStatement(scenario.Connection);
            first.SqlQuery = "SELECT 1";
            queued.SqlQuery = "SELECT 2";
            Task<QueryResult> firstExecution = first.ExecuteQueryAsync().AsTask();
            await gate.WaitForRequestAsync();

            Task queuedExecution = queued.ExecuteQueryAsync().AsTask();
            queued.Cancel();
            Assert.Same(queuedExecution, await Task.WhenAny(queuedExecution, Task.Delay(TimeSpan.FromSeconds(5))));
            await Assert.ThrowsAsync<TimeoutException>(() => queuedExecution);

            gate.Release();
            using var stream = (await firstExecution).Stream!;
            Assert.Single(gate.Stub.ExecutedOperations);
            Assert.Empty(gate.Stub.CancelledOperations);
        }

        [Theory]
        [InlineData("ExecuteStatement", false)]
        [InlineData("ExecuteStatement", true)]
        [InlineData("GetOperationStatus", false)]
        [InlineData("GetOperationStatus", true)]
        public async Task CancelDuringStandardRpc_CancelsOnServerAndPreservesConnection(string method, bool duringResponse)
        {
            var stub = new HiveServer2StubHandler();
            using var server = new HiveServer2StandardTestServer(stub);
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = CreateStatement(connection);
            statement.SqlQuery = "SELECT 42";
            bool cancelled = false;
            void CancelRpc(string? message)
            {
                if (!cancelled && message == method)
                {
                    cancelled = true;
                    statement.Cancel();
                }
            }
            if (duringResponse)
            {
                connection.Protocol.OnRead = CancelRpc;
            }
            else
            {
                connection.Protocol.OnWrite = (message, _) => CancelRpc(message);
            }

            await Assert.ThrowsAsync<TimeoutException>(() => statement.ExecuteQueryAsync().AsTask());
            Assert.True(cancelled);
            Assert.Single(stub.ExecutedOperations);
            Assert.Equal(stub.ExecutedOperations, stub.CancelledOperations);
            await AssertQuerySucceeds(connection);
        }

        [Theory]
        [InlineData("ExecuteStatement", false)]
        [InlineData("ExecuteStatement", true)]
        [InlineData("GetResultSetMetadata", false)]
        [InlineData("GetResultSetMetadata", true)]
        public async Task CancelDuringStandardSerialization_InvalidatesConnection(string method, bool afterField)
        {
            using var server = new HiveServer2StandardTestServer(new HiveServer2StubHandler());
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = CreateStatement(connection, runAsync: false);
            statement.SqlQuery = "SELECT 42";
            bool cancelled = false;
            connection.Protocol.OnWrite = (message, fieldWritten) =>
            {
                if (!cancelled && message == method && fieldWritten == afterField)
                {
                    cancelled = true;
                    statement.Cancel();
                }
            };

            await Assert.ThrowsAsync<TimeoutException>(() => statement.ExecuteQueryAsync().AsTask());
            Assert.True(cancelled);
            await AssertStandardConnectionInvalidated(connection);
        }

        [Theory]
        [InlineData("ExecuteStatement")]
        [InlineData("GetResultSetMetadata")]
        public async Task CancelDuringStandardResponse_InvalidatesConnection(string method)
        {
            using var server = new HiveServer2StandardTestServer(new HiveServer2StubHandler());
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = CreateStatement(connection, runAsync: false);
            statement.SqlQuery = "SELECT 42";
            bool cancelled = false;
            connection.Protocol.OnRead = message =>
            {
                if (!cancelled && message == method)
                {
                    cancelled = true;
                    statement.Cancel();
                }
            };

            await Assert.ThrowsAsync<TimeoutException>(() => statement.ExecuteQueryAsync().AsTask());
            Assert.True(cancelled);
            await AssertStandardConnectionInvalidated(connection);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task CancelDuringStandardFetch_ReaderDisposalPreservesCancellation(
            bool duringResponse, bool disposeWhileUnwinding)
        {
            using var server = new HiveServer2StandardTestServer(new HiveServer2StubHandler());
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";
            QueryResult result = await statement.ExecuteQueryAsync();
            using var cancellation = new CancellationTokenSource();
            bool cancelled = false;
            void CancelFetch(string? message)
            {
                if (!cancelled && message == "FetchResults")
                {
                    cancelled = true;
                    cancellation.Cancel();
                }
            }
            if (duringResponse)
            {
                connection.Protocol.OnRead = CancelFetch;
            }
            else
            {
                connection.Protocol.OnWrite = (message, _) => CancelFetch(message);
            }

            var stream = result.Stream!;
            if (disposeWhileUnwinding)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    using (stream)
                    {
                        await stream.ReadNextRecordBatchAsync(cancellation.Token);
                    }
                });
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => stream.ReadNextRecordBatchAsync(cancellation.Token).AsTask());
            }
            Assert.True(cancelled);
            stream.Dispose();
            Assert.DoesNotContain("CloseOperation", connection.Protocol.Requests);
            await AssertStandardConnectionInvalidated(connection);
        }

        [Fact]
        public async Task CancelWhileAwaitingStandardResponse_AbortsReadAndInvalidatesConnection()
        {
            var requestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler
            {
                OnExecuteStatement = _ =>
                {
                    requestReceived.SetResult(true);
                    if (!releaseResponse.Task.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("The test did not release the server response.");
                    }
                    return MockResult.SingleBigint(42);
                },
            };
            using var server = new HiveServer2StandardTestServer(stub);
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = CreateStatement(connection, runAsync: false);
            statement.SqlQuery = "SELECT 42";
            Task<QueryResult> execution = statement.ExecuteQueryAsync().AsTask();
            try
            {
                Assert.Same(requestReceived.Task,
                    await Task.WhenAny(requestReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));
                statement.Cancel();
                Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(10))));
                await Assert.ThrowsAsync<TimeoutException>(() => execution);
                await AssertStandardConnectionInvalidated(connection);
            }
            finally
            {
                releaseResponse.SetResult(true);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelBeforeStandardRpcStarts_PreservesConnection(bool cancelWhileQueued)
        {
            var requestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stub = new HiveServer2StubHandler
            {
                OnExecuteStatement = _ =>
                {
                    requestReceived.SetResult(true);
                    if (!releaseResponse.Task.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("The test did not release the server response.");
                    }
                    return MockResult.SingleBigint(42);
                },
            };
            using var server = new HiveServer2StandardTestServer(stub);
            using var connection = new StandardCancellationTestConnection(StandardParameters(server));
            await connection.OpenAsync();
            using var statement = connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";
            Task<QueryResult> execution = statement.ExecuteQueryAsync().AsTask();
            try
            {
                Assert.Same(requestReceived.Task,
                    await Task.WhenAny(requestReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));
                using var cancellation = new CancellationTokenSource();
                if (!cancelWhileQueued) cancellation.Cancel();
                Task<TGetInfoResp> queued = connection.Client.GetInfo(
                    new TGetInfoReq(connection.SessionHandle!, TGetInfoType.CLI_DBMS_NAME), cancellation.Token);
                if (cancelWhileQueued)
                {
                    Assert.False(queued.IsCompleted);
                    cancellation.Cancel();
                }
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
                Assert.True(connection.Protocol.Transport.IsOpen);
            }
            finally
            {
                releaseResponse.SetResult(true);
            }

            QueryResult result = await execution;
            using var stream = result.Stream!;
            using var batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
            Assert.Equal(42L, Assert.IsType<Int64Array>(batch.Column(0)).GetValue(0));
            TGetInfoResp info = await connection.Client.GetInfo(
                new TGetInfoReq(connection.SessionHandle!, TGetInfoType.CLI_DBMS_NAME));
            Assert.Equal("Test Hive", info.InfoValue.StringValue);
        }

        private static MockServerScenario CreateScenario(
            bool standard, HiveServer2StubHandler stub, string queryTimeoutSeconds = "30")
        {
            var parameters = MockServerScenario.CopyParameters(
                standard ? HiveMockServer.DefaultStandardParameters : HiveMockServer.DefaultParameters);
            parameters[ApacheParameters.QueryTimeoutSeconds] = queryTimeoutSeconds;
            return standard
                ? HiveMockServer.CreateStandard(stub, parameters)
                : HiveMockServer.Create(stub, parameters);
        }

        private static async Task WaitForTimeoutAsync(HiveServer2Statement statement)
        {
            var elapsed = Stopwatch.StartNew();
            while (!statement.IsExecutionCancellationRequested)
            {
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "The query timeout did not fire.");
                await Task.Delay(TimeSpan.FromMilliseconds(20));
            }
        }

        private static void ShortenGracePeriod(HiveServer2Connection connection) =>
            Assert.IsType<ThreadSafeClient>(connection.Client).CancellationGracePeriod = TimeSpan.FromMilliseconds(100);

        private static async Task AssertQuerySucceeds(AdbcConnection connection)
        {
            using var statement = connection.CreateStatement();
            statement.SqlQuery = "SELECT 42";
            QueryResult result = await statement.ExecuteQueryAsync();
            using var stream = result.Stream!;
            using var batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
            Assert.Equal(42L, Assert.IsType<Int64Array>(batch.Column(0)).GetValue(0));
        }

        /// <summary>Holds ExecuteStatement responses on the server until released.</summary>
        private sealed class ExecuteGate : IDisposable
        {
            private readonly TaskCompletionSource<bool> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ExecuteGate()
            {
                Stub = new HiveServer2StubHandler
                {
                    OnExecuteStatement = _ =>
                    {
                        _received.TrySetResult(true);
                        if (!_release.Task.Wait(TimeSpan.FromSeconds(15)))
                        {
                            throw new TimeoutException("The test did not release the server response.");
                        }
                        return MockResult.SingleBigint(42);
                    },
                };
            }

            public HiveServer2StubHandler Stub { get; }

            public async Task WaitForRequestAsync() =>
                Assert.Same(_received.Task, await Task.WhenAny(_received.Task, Task.Delay(TimeSpan.FromSeconds(10))));

            public void Release() => _release.TrySetResult(true);

            public void Dispose() => Release();
        }

        private static HiveServer2Statement CreateStatement(AdbcConnection connection, bool runAsync = true) =>
            new ConfiguredStatement((HiveServer2Connection)connection, request => request.RunAsync = runAsync);

        /// <summary>A statement whose ExecuteStatement request can be customized, as derived drivers do.</summary>
        private sealed class ConfiguredStatement : HiveServer2Statement
        {
            private readonly Action<TExecuteStatementReq> _configure;

            public ConfiguredStatement(HiveServer2Connection connection, Action<TExecuteStatementReq> configure) : base(connection)
            {
                _configure = configure;
            }

            protected override void SetStatementProperties(TExecuteStatementReq statement)
            {
                base.SetStatementProperties(statement);
                _configure(statement);
            }
        }

        private static Dictionary<string, string> StandardParameters(HiveServer2StandardTestServer server)
        {
            var parameters = MockServerScenario.CopyParameters(HiveMockServer.DefaultStandardParameters);
            parameters[HiveServer2Parameters.HostName] = server.HostName;
            parameters[HiveServer2Parameters.Port] = server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            parameters[ApacheParameters.QueryTimeoutSeconds] = "5";
            return parameters;
        }

        private static async Task AssertStandardConnectionInvalidated(StandardCancellationTestConnection connection)
        {
            Assert.False(connection.Protocol.Transport.IsOpen);
            Assert.DoesNotContain("CancelOperation", connection.Protocol.Requests);
            int requests = connection.Protocol.Requests.Count;
            using var nextStatement = connection.CreateStatement();
            nextStatement.SqlQuery = "SELECT 99";
            HiveServer2Exception error = await Assert.ThrowsAsync<HiveServer2Exception>(
                () => nextStatement.ExecuteQueryAsync().AsTask());
            Assert.Equal(AdbcStatusCode.InvalidState, error.Status);
            Assert.Contains("new connection", error.Message);
            Assert.Equal(requests, connection.Protocol.Requests.Count);
        }

        private sealed class StandardCancellationTestConnection : HiveServer2StandardConnection
        {
            public StandardCancellationTestConnection(IReadOnlyDictionary<string, string> properties) : base(properties)
            {
            }

            public CancellationTestProtocol Protocol { get; private set; } = null!;

            protected override async Task<TProtocol> CreateProtocolAsync(
                TTransport transport, CancellationToken cancellationToken = default)
            {
                Protocol = new CancellationTestProtocol(await base.CreateProtocolAsync(transport, cancellationToken));
                return Protocol;
            }
        }

        private sealed class CancellationTestConnection : HiveServer2HttpConnection
        {
            public CancellationTestConnection(IReadOnlyDictionary<string, string> properties) : base(properties)
            {
            }

            public CancellationTestProtocol Protocol { get; private set; } = null!;

            /// <summary>
            /// Alters ExecuteStatement responses as they are received. The test server's Thrift
            /// definitions don't include direct results, so it can't send them itself.
            /// </summary>
            public Action<TExecuteStatementResp>? OnExecuteResponse { get; set; }

            protected override TCLIService.IAsync CreateTCLIServiceClient(TProtocol protocol) =>
                OnExecuteResponse == null
                    ? base.CreateTCLIServiceClient(protocol)
                    : new ThreadSafeClient(new ResponseAlteringClient(protocol, OnExecuteResponse));

            protected override async Task<TProtocol> CreateProtocolAsync(
                TTransport transport, CancellationToken cancellationToken = default)
            {
                Protocol = new CancellationTestProtocol(await base.CreateProtocolAsync(transport, cancellationToken));
                return Protocol;
            }
        }

        private sealed class ResponseAlteringClient : TCLIService.Client, TCLIService.IAsync
        {
            private readonly Action<TExecuteStatementResp> _alter;

            public ResponseAlteringClient(TProtocol protocol, Action<TExecuteStatementResp> alter) : base(protocol)
            {
                _alter = alter;
            }

            async Task<TExecuteStatementResp> TCLIService.IAsync.ExecuteStatement(
                TExecuteStatementReq request, CancellationToken cancellationToken)
            {
                TExecuteStatementResp response = await ExecuteStatement(request, cancellationToken);
                _alter(response);
                return response;
            }
        }

        private sealed class CancellationTestProtocol : TProtocolDecorator
        {
            private string? _message;

            public CancellationTestProtocol(TProtocol protocol) : base(protocol)
            {
            }

            public Action<string?, bool>? OnWrite { get; set; }
            public Action<string>? OnRead { get; set; }
            public Func<string, Task>? AfterMessageBeginAsync { get; set; }
            public List<string> Requests { get; } = new();
            public List<string> Responses { get; } = new();

            public override async Task WriteMessageBeginAsync(TMessage message, CancellationToken cancellationToken)
            {
                await base.WriteMessageBeginAsync(message, cancellationToken);
                _message = message.Name;
                Requests.Add(message.Name);
                // Cancel only after real bytes have reached the transport's buffer.
                OnWrite?.Invoke(_message, false);
                if (AfterMessageBeginAsync != null)
                {
                    await AfterMessageBeginAsync(message.Name);
                }
            }

            public override async Task WriteFieldBeginAsync(TField field, CancellationToken cancellationToken)
            {
                await base.WriteFieldBeginAsync(field, cancellationToken);
                OnWrite?.Invoke(_message, true);
            }

            public override async ValueTask<TMessage> ReadMessageBeginAsync(CancellationToken cancellationToken)
            {
                TMessage message = await base.ReadMessageBeginAsync(cancellationToken);
                Responses.Add(message.Name);
                OnRead?.Invoke(message.Name);
                return message;
            }
        }
    }
}
