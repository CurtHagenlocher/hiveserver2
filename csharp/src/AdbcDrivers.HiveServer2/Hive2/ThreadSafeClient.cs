/*
 * Copyright (c) 2025 ADBC Drivers Contributors
 *
 * This file has been modified from its original version, which is
 * under the Apache License:
 *
 * Licensed to the Apache Software Foundation (ASF) under one or more
 * contributor license agreements.  See the NOTICE file distributed with
 * this work for additional information regarding copyright ownership.
 * The ASF licenses this file to You under the Apache License, Version 2.0
 * (the "License"); you may not use this file except in compliance with
 * the License.  You may obtain a copy of the License at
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
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow.Adbc;
using Apache.Arrow.Adbc.Tracing;
using Apache.Hive.Service.Rpc.Thrift;
using Thrift.Transport;

namespace AdbcDrivers.HiveServer2.Hive2
{
    /// <summary>
    /// A thread-safe wrapper for TCLIService.IAsync client that ensures all operations
    /// are properly synchronized to prevent concurrent access issues.
    /// </summary>
    internal class ThreadSafeClient : IDisposable, TCLIService.IAsync
    {
        private readonly TCLIService.IAsync _client;
        private readonly TTransport? _transport;
        private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);
        private int _invalidated;
        private bool _disposed = false;

        /// <summary>
        /// How long a request that has already started may keep running after its token is cancelled, if
        /// abandoning it immediately would leave no way to stop the statement on the server. This applies
        /// to <c>ExecuteStatement</c>, when the server is expected to answer before the statement
        /// completes, because only the response has the operation handle. It also applies to
        /// <c>GetOperationStatus</c> on a socket, because abandoning that closes the connection needed to
        /// cancel the operation. Cancelling the operation once the response has arrived is limited to the
        /// same amount of time again, so that an unresponsive server can't block the caller indefinitely.
        /// </summary>
        internal TimeSpan CancellationGracePeriod { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Initializes a new instance of the <see cref="ThreadSafeClient"/> class.
        /// </summary>
        /// <param name="client">The TCLIService client to wrap.</param>
        /// <param name="transport">An optional socket transport to invalidate if an active RPC is cancelled.</param>
        internal ThreadSafeClient(TCLIService.IAsync client, TTransport? transport = null)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _transport = transport;
        }

        internal bool IsInvalidated => Volatile.Read(ref _invalidated) != 0;

        /// <summary>
        /// Executes a client operation in a thread-safe manner.
        /// </summary>
        /// <typeparam name="TResult">The type of the result.</typeparam>
        /// <param name="operation">The operation to execute.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="abandonResult">
        /// If set, a cancellation that arrives after the operation has started doesn't interrupt it until
        /// <see cref="CancellationGracePeriod"/> has passed. If the operation completes in
        /// that time, this is called to clean up its result, before any other operation can use the
        /// connection. Cancellation before the operation starts always takes effect immediately.
        /// </param>
        /// <returns>A task representing the asynchronous operation with the result.</returns>
        /// <remarks>
        /// A blocking call has to wait for a request that is already using the connection, so a request
        /// must never need the thread that started it in order to complete.
        /// </remarks>
        private Task<TResult> ExecuteOperationAsync<TResult>(
            Func<TCLIService.IAsync, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken,
            Func<TResult, CancellationToken, Task>? abandonResult = null) =>
            ContextFree.RunAsync(() => ExecuteOperationCoreAsync(operation, cancellationToken, abandonResult));

        private async Task<TResult> ExecuteOperationCoreAsync<TResult>(
            Func<TCLIService.IAsync, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken,
            Func<TResult, CancellationToken, Task>? abandonResult)
        {
            ThrowIfDisposed();
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsInvalidated)
                {
                    throw new HiveServer2Exception(
                        "The connection cannot be reused after an RPC was cancelled. Create a new connection.",
                        AdbcStatusCode.InvalidState);
                }

                TimeSpan gracePeriod = CancellationGracePeriod;
                using CancellationTokenSource? deferred = abandonResult != null ? new CancellationTokenSource() : null;
                using CancellationTokenRegistration deferral = deferred != null
                    ? cancellationToken.Register(() => deferred.CancelAfter(gracePeriod))
                    : default;
                CancellationToken operationToken = deferred?.Token ?? cancellationToken;

                // Closing the socket also interrupts reads on frameworks where
                // NetworkStream does not observe cancellation once a read starts.
                using CancellationTokenRegistration registration = _transport != null
                    ? operationToken.Register(Invalidate)
                    : default;
                TResult result;
                try
                {
                    result = await operation(_client, operationToken).ConfigureAwait(false);
                    if (_transport != null) operationToken.ThrowIfCancellationRequested();
                }
                // Check the original token: if the operation fails after a deferred cancellation, the
                // stream can't be trusted even though the grace period hasn't run out.
                catch (Exception ex) when (_transport != null &&
                    (cancellationToken.IsCancellationRequested ||
                     ApacheUtility.ContainsException(ex, out OperationCanceledException? _)))
                {
                    Invalidate();
                    // Closing an interrupted stream can surface as IOException or
                    // ObjectDisposedException rather than OperationCanceledException.
                    throw new OperationCanceledException("The RPC was cancelled and the connection was closed.", ex, cancellationToken);
                }

                if (abandonResult != null && cancellationToken.IsCancellationRequested)
                {
                    // Restart the timer so that the cleanup gets its own time limit.
                    deferred!.CancelAfter(gracePeriod);
                    await abandonResult(result, operationToken).ConfigureAwait(false);
                    throw new OperationAbandonedException(cancellationToken);
                }
                return result;
            }
            finally
            {
                _semaphore.Release();
            }
        }

        /// <summary>
        /// Cancels and closes the operation started by a statement whose execution was cancelled. This is
        /// best effort, so that a failure here doesn't replace the cancellation reported to the caller.
        /// Must only be called while holding the semaphore.
        /// </summary>
        private async Task AbandonStatementAsync(TExecuteStatementResp response, CancellationToken cancellationToken)
        {
            // Direct results can report that the server has already closed the operation.
            if (response.OperationHandle != null &&
                response.DirectResults?.CloseOperation?.Status?.StatusCode != TStatusCode.SUCCESS_STATUS)
            {
                await CancelAndCloseAsync(response.OperationHandle, cancel: true, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Closes an operation that didn't produce a usable result, optionally cancelling it first. This is
        /// best effort and doesn't throw, so that it can't replace the original error.
        /// </summary>
        /// <param name="operationHandle">The operation to clean up.</param>
        /// <param name="cancel">Whether the operation may still be running and has to be cancelled.</param>
        /// <param name="queueToken">
        /// Limits how long to wait for other requests on the connection. Once this has the connection, it
        /// takes at most <see cref="CancellationGracePeriod"/>. The limits are separate so that a busy
        /// connection doesn't use up the time allowed for cancelling the operation.
        /// </param>
        internal Task CleanUpOperationAsync(TOperationHandle operationHandle, bool cancel, CancellationToken queueToken) =>
            ContextFree.RunAsync(() => CleanUpOperationCoreAsync(operationHandle, cancel, queueToken));

        private async Task CleanUpOperationCoreAsync(TOperationHandle operationHandle, bool cancel, CancellationToken queueToken)
        {
            try
            {
                await _semaphore.WaitAsync(queueToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                Activity.Current?.AddException(ex);
                return;
            }

            try
            {
                using CancellationTokenSource limit = new(CancellationGracePeriod);
                // As in ExecuteOperationAsync, closing the socket interrupts reads that don't observe the token.
                using CancellationTokenRegistration registration = _transport != null
                    ? limit.Token.Register(Invalidate)
                    : default;
                await CancelAndCloseAsync(operationHandle, cancel, limit.Token).ConfigureAwait(false);
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private async Task CancelAndCloseAsync(TOperationHandle operationHandle, bool cancel, CancellationToken cancellationToken)
        {
            if (cancel)
            {
                await TryCleanupAsync("cancel_operation", operationHandle, async () =>
                    (await _client.CancelOperation(new TCancelOperationReq(operationHandle), cancellationToken).ConfigureAwait(false)).Status).ConfigureAwait(false);
            }
            // Neither cancelling an operation nor its failure releases the server's resources for it.
            await TryCleanupAsync("close_operation", operationHandle, async () =>
                (await _client.CloseOperation(new TCloseOperationReq(operationHandle), cancellationToken).ConfigureAwait(false)).Status).ConfigureAwait(false);
        }

        private async Task TryCleanupAsync(string name, TOperationHandle operationHandle, Func<Task<TStatus>> cleanup)
        {
            if (IsInvalidated) return;

            Activity? activity = Activity.Current;
            try
            {
                activity?.AddEvent($"db.operation.{name}.starting",
                    [new(SemanticConventions.Db.Operation.OperationId, new Guid(operationHandle.OperationId.Guid).ToString("N"))]);
                TStatus status = await cleanup().ConfigureAwait(false);
                activity?.AddEvent($"db.operation.{name}.completed",
                    [new(SemanticConventions.Db.Response.StatusCode, status.StatusCode.ToString())]);
            }
            catch (Exception ex)
            {
                activity?.AddException(ex);
                // A socket stream can't be reused after an incomplete RPC.
                if (_transport != null) Invalidate();
            }
        }

        private void Invalidate()
        {
            if (Interlocked.Exchange(ref _invalidated, 1) == 0)
            {
                _transport?.Close();
            }
        }

        #region TCLIService.IAsync Implementation

        /// <inheritdoc/>
        public Task<TOpenSessionResp> OpenSession(TOpenSessionReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.OpenSession(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TCloseSessionResp> CloseSession(TCloseSessionReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.CloseSession(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetInfoResp> GetInfo(TGetInfoReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetInfo(req, token), cancellationToken);
        }

        /// <summary>
        /// Executes a statement. If <paramref name="cancellationToken"/> is cancelled once the request has
        /// started, this waits up to <see cref="CancellationGracePeriod"/> for the response
        /// so that the operation can be cancelled and closed on the server before reporting the cancellation.
        /// </summary>
        /// <remarks>
        /// This only applies to requests that use <c>runAsync</c> or direct results. For any other request
        /// the server may not respond until the statement completes, so waiting is unlikely to help and
        /// cancellation interrupts the request immediately.
        /// </remarks>
        public Task<TExecuteStatementResp> ExecuteStatement(TExecuteStatementReq req, CancellationToken cancellationToken = default)
        {
            bool respondsBeforeCompletion = req.RunAsync || req.GetDirectResults != null;
            return ExecuteOperationAsync(
                (client, token) => client.ExecuteStatement(req, token),
                cancellationToken,
                respondsBeforeCompletion ? AbandonStatementAsync : null);
        }

        /// <inheritdoc/>
        public Task<TGetTypeInfoResp> GetTypeInfo(TGetTypeInfoReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetTypeInfo(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetCatalogsResp> GetCatalogs(TGetCatalogsReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetCatalogs(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetSchemasResp> GetSchemas(TGetSchemasReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetSchemas(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetTablesResp> GetTables(TGetTablesReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetTables(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetTableTypesResp> GetTableTypes(TGetTableTypesReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetTableTypes(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetColumnsResp> GetColumns(TGetColumnsReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetColumns(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetFunctionsResp> GetFunctions(TGetFunctionsReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetFunctions(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetPrimaryKeysResp> GetPrimaryKeys(TGetPrimaryKeysReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetPrimaryKeys(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetCrossReferenceResp> GetCrossReference(TGetCrossReferenceReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetCrossReference(req, token), cancellationToken);
        }

        /// <summary>
        /// Gets the status of an operation. On a socket, if <paramref name="cancellationToken"/> is cancelled
        /// once the request has started, this waits up to <see cref="CancellationGracePeriod"/> for the
        /// response, so that the connection can still be used to cancel and close the operation before
        /// reporting the cancellation.
        /// </summary>
        /// <remarks>
        /// Hive holds the request open for up to <c>hive.server2.long.polling.timeout</c> (5 seconds by
        /// default) while the operation is running. Over HTTP, abandoning the request doesn't affect later
        /// ones, so cancellation interrupts it immediately.
        /// </remarks>
        public Task<TGetOperationStatusResp> GetOperationStatus(TGetOperationStatusReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync(
                (client, token) => client.GetOperationStatus(req, token),
                cancellationToken,
                _transport != null ? (_, token) => CancelAndCloseAsync(req.OperationHandle, cancel: true, token) : null);
        }

        /// <inheritdoc/>
        public Task<TCancelOperationResp> CancelOperation(TCancelOperationReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.CancelOperation(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TCloseOperationResp> CloseOperation(TCloseOperationReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.CloseOperation(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetResultSetMetadataResp> GetResultSetMetadata(TGetResultSetMetadataReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetResultSetMetadata(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TFetchResultsResp> FetchResults(TFetchResultsReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.FetchResults(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetDelegationTokenResp> GetDelegationToken(TGetDelegationTokenReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetDelegationToken(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TCancelDelegationTokenResp> CancelDelegationToken(TCancelDelegationTokenReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.CancelDelegationToken(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TRenewDelegationTokenResp> RenewDelegationToken(TRenewDelegationTokenReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.RenewDelegationToken(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TGetQueryIdResp> GetQueryId(TGetQueryIdReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.GetQueryId(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TSetClientInfoResp> SetClientInfo(TSetClientInfoReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.SetClientInfo(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TUploadDataResp> UploadData(TUploadDataReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.UploadData(req, token), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<TDownloadDataResp> DownloadData(TDownloadDataReq req, CancellationToken cancellationToken = default)
        {
            return ExecuteOperationAsync((client, token) => client.DownloadData(req, token), cancellationToken);
        }

        #endregion

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ThreadSafeClient));
            }
        }

        /// <summary>
        /// Disposes the resources used by the client.
        /// </summary>
        public void Dispose()
        {
            if (!_disposed)
            {
                if (_client is IDisposable disposableClient)
                {
                    disposableClient.Dispose();
                }
                _semaphore.Dispose();
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// Reports a cancellation after <see cref="ThreadSafeClient"/> has already tried to cancel and close the
    /// operation on the server, so that the caller doesn't have to.
    /// </summary>
    internal sealed class OperationAbandonedException : OperationCanceledException
    {
        internal OperationAbandonedException(CancellationToken cancellationToken)
            : base("The operation was cancelled.", cancellationToken)
        {
        }
    }
}
