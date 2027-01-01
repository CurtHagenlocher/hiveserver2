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
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Adbc;
using Apache.Arrow.Adbc.Tracing;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Apache.Hive.Service.Rpc.Thrift;
using Thrift.Transport;

namespace AdbcDrivers.HiveServer2.Hive2
{
    internal class HiveServer2Statement : TracingStatement, IHiveServer2Statement
    {
        private const string GetPrimaryKeysCommandName = "getprimarykeys";
        private const string GetCrossReferenceCommandName = "getcrossreference";
        private const string GetCatalogsCommandName = "getcatalogs";
        private const string GetSchemasCommandName = "getschemas";
        private const string GetTablesCommandName = "gettables";
        private const string GetColumnsCommandName = "getcolumns";
        private const string GetColumnsExtendedCommandName = "getcolumnsextended";
        private const string SupportedMetadataCommands =
            GetCatalogsCommandName + "," +
            GetSchemasCommandName + "," +
            GetTablesCommandName + "," +
            GetColumnsCommandName + "," +
            GetPrimaryKeysCommandName + "," +
            GetCrossReferenceCommandName + "," +
            GetColumnsExtendedCommandName;

        protected static readonly string[] PrimaryKeyFields = MetadataColumnNames.PrimaryKeyFields;
        protected static readonly string[] ForeignKeyFields = MetadataColumnNames.ForeignKeyFields;
        protected const string PrimaryKeyPrefix = MetadataColumnNames.PrimaryKeyPrefix;
        protected const string ForeignKeyPrefix = MetadataColumnNames.ForeignKeyPrefix;
        private const string ClassName = nameof(HiveServer2Statement);

        // Lock to ensure consistent access to TokenSource
        private readonly object _tokenSourceLock = new();
        private TimeoutOrCallerTokenSource? _executeTokenSource;

        // Carries the caller's token from ExecuteQueryAsync/ExecuteUpdateAsync(CancellationToken) to
        // SetTokenSource, through any override of the parameterless overload.
        private readonly AsyncLocal<CancellationToken> _callerToken = new();

        internal HiveServer2Statement(HiveServer2Connection connection)
            : base(connection)
        {
            Connection = connection;
            ValidateOptions(connection.Properties);
        }

        protected virtual void SetStatementProperties(TExecuteStatementReq statement)
        {
            statement.QueryTimeout = QueryTimeoutSeconds;
            // Return the operation handle as soon as the statement is running rather than when it
            // completes; without the handle, the statement can't be cancelled on the server.
            statement.RunAsync = true;
        }

        /// <summary>
        /// Gets the schema from metadata response. Base implementation uses traditional Thrift schema.
        /// Subclasses can override to support Arrow schema parsing.
        /// </summary>
        /// <param name="metadata">The metadata response containing schema information</param>
        /// <returns>The Arrow schema</returns>
        protected virtual Schema GetSchemaFromMetadata(TGetResultSetMetadataResp metadata)
        {
            return Connection.SchemaParser.GetArrowSchema(metadata.Schema, Connection.DataTypeConversion);
        }

        public override QueryResult ExecuteQuery()
        {
            TimeoutOrCallerTokenSource ts = SetTokenSource();
            try
            {
                return ContextFree.Run(() => ExecuteQueryAsyncInternal(ts.Token));
            }
            catch (Exception ex) when (IsCancellation(ex, ts.Token))
            {
                throw new TimeoutException("The query execution timed out or was cancelled. Consider increasing the query timeout value.", ex);
            }
            catch (Exception ex) when (ex is not HiveServer2Exception)
            {
                throw new HiveServer2Exception($"An unexpected error occurred while fetching results. '{ApacheUtility.FormatExceptionMessage(ex)}'", ex);
            }
            finally
            {
                DisposeTokenSource();
            }
        }

        public override UpdateResult ExecuteUpdate()
        {
            TimeoutOrCallerTokenSource ts = SetTokenSource();
            try
            {
                return ContextFree.Run(() => ExecuteUpdateAsyncInternal(ts.Token));
            }
            catch (Exception ex) when (IsCancellation(ex, ts.Token))
            {
                throw new TimeoutException("The query execution timed out or was cancelled. Consider increasing the query timeout value.", ex);
            }
            catch (Exception ex) when (ex is not HiveServer2Exception)
            {
                throw new HiveServer2Exception($"An unexpected error occurred while fetching results. '{ApacheUtility.FormatExceptionMessage(ex)}'", ex);
            }
            finally
            {
                DisposeTokenSource();
            }
        }

        private async Task<QueryResult> ExecuteQueryAsyncInternal(CancellationToken cancellationToken = default)
        {
            return await this.TraceContextFreeAsync(async activity =>
            {
                if (IsMetadataCommand)
                {
                    return await ExecuteMetadataCommandQuery(cancellationToken).ConfigureAwait(false);
                }

                // this could either:
                // take QueryTimeoutSeconds * 3
                // OR
                // take QueryTimeoutSeconds (but this could be restricting)
                IResponse response = await ExecuteStatementAsync(cancellationToken).ConfigureAwait(false); // --> get QueryTimeout +

                TGetResultSetMetadataResp metadata;
                if (response.DirectResults?.OperationStatus?.OperationState == TOperationState.FINISHED_STATE)
                {
                    // The initial response has result data so we don't need to poll
                    metadata = response.DirectResults.ResultSetMetadata;
                }
                else
                {
                    try
                    {
                        await Connection.PollForResponseAsync(response.OperationHandle!, Connection.Client, PollTimeMilliseconds, cancellationToken).ConfigureAwait(false); // + poll, up to QueryTimeout
                        metadata = await Connection.GetResultSetMetadataAsync(response.OperationHandle!, Connection.Client, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ApacheUtility.ContainsException(ex, out OperationAbandonedException? _))
                    {
                        // The outcome is known; a cancellation during the cleanup must not change it.
                        SettleTokenSource();
                        // There won't be a reader to close the operation. If it was cancelled, it may also
                        // still be running on the server.
                        await CleanUpOperationAsync(response, cancel: IsCancellation(ex, cancellationToken)).ConfigureAwait(false);
                        throw;
                    }
                }
                Schema schema = GetSchemaFromMetadata(metadata);
                return new QueryResult(-1, Connection.NewReader(this, schema, response, metadata));
            }, ClassName + "." + nameof(ExecuteQueryAsyncInternal)).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Calls the parameterless overload so that derived drivers only need to override that one. The
        /// base class does too, but it cancels by calling <see cref="Cancel"/>, which has no effect if the
        /// token fires before the execution has set up its token source.
        /// </remarks>
        public override async ValueTask<QueryResult> ExecuteQueryAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only visible to the calls made from here; reverts when this method returns.
            _callerToken.Value = cancellationToken;
            return await ExecuteQueryAsync().ConfigureAwait(false);
        }

        public override async ValueTask<QueryResult> ExecuteQueryAsync()
        {
            TimeoutOrCallerTokenSource ts = SetTokenSource();
            try
            {
                return await ExecuteQueryAsyncInternal(ts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ts.IsCancelledByCaller && IsCancellation(ex, ts.Token))
            {
                throw ExecutionCancelled(ex, ts.CallerToken);
            }
            catch (Exception ex) when (IsCancellation(ex, ts.Token))
            {
                throw new TimeoutException("The query execution timed out or was cancelled. Consider increasing the query timeout value.", ex);
            }
            catch (Exception ex) when (ex is not HiveServer2Exception)
            {
                throw new HiveServer2Exception($"An unexpected error occurred while fetching results. '{ApacheUtility.FormatExceptionMessage(ex)}'", ex);
            }
            finally
            {
                DisposeTokenSource();
            }
        }

        private async Task<UpdateResult> ExecuteUpdateAsyncInternal(CancellationToken cancellationToken = default)
        {
            return await this.TraceContextFreeAsync(async activity =>
            {
                long? affectedRows = null;
                try
                {
                    const string NumberOfAffectedRowsColumnName = "num_affected_rows";
                    QueryResult queryResult = await ExecuteQueryAsyncInternal(cancellationToken).ConfigureAwait(false);
                    if (queryResult.Stream == null)
                    {
                        throw new AdbcException("no data found");
                    }

                    using IArrowArrayStream stream = queryResult.Stream;

                    // Check if the affected rows columns are returned in the result.
                    Field affectedRowsField = stream.Schema.GetFieldByName(NumberOfAffectedRowsColumnName);
                    if (affectedRowsField != null && affectedRowsField.DataType.TypeId != ArrowTypeId.Int64)
                    {
                        throw new AdbcException($"Unexpected data type for column: '{NumberOfAffectedRowsColumnName}'", new ArgumentException(NumberOfAffectedRowsColumnName));
                    }

                    // The default is -1.
                    if (affectedRowsField == null)
                    {
                        affectedRows = -1;
                        return new UpdateResult(affectedRows.Value);
                    }

                    while (true)
                    {
                        using RecordBatch nextBatch = await stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                        if (nextBatch == null) { break; }
                        Int64Array numOfModifiedArray = (Int64Array)nextBatch.Column(NumberOfAffectedRowsColumnName);
                        // Note: should only have one item, but iterate for completeness
                        for (int i = 0; i < numOfModifiedArray.Length; i++)
                        {
                            // Note: handle the case where the affected rows are zero (0).
                            affectedRows = (affectedRows ?? 0) + numOfModifiedArray.GetValue(i).GetValueOrDefault(0);
                        }
                    }

                    // If no altered rows, i.e. DDC statements, then -1 is the default.
                    affectedRows ??= -1;
                    return new UpdateResult(affectedRows.Value);
                }
                finally
                {
                    // Only tag when we have a real affected-row count. The `-1` sentinel
                    // (Thrift returned no `num_affected_rows` column, e.g. DDL paths) is
                    // misleading in APM dashboards — omit the tag entirely instead.
                    // Backends naturally interpret absent-tag as "unknown".
                    if (affectedRows.HasValue && affectedRows.Value >= 0)
                    {
                        activity?.AddTag(SemanticConventions.Db.Response.ReturnedRows, affectedRows.Value);
                    }
                }
            }, ClassName + "." + nameof(ExecuteUpdateAsyncInternal)).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        /// <remarks>See <see cref="ExecuteQueryAsync(CancellationToken)"/>.</remarks>
        public override async Task<UpdateResult> ExecuteUpdateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _callerToken.Value = cancellationToken;
            return await ExecuteUpdateAsync().ConfigureAwait(false);
        }

        public override async Task<UpdateResult> ExecuteUpdateAsync()
        {
            // Set this up before anything can run on another thread, so that Cancel() works as soon as
            // this returns.
            TimeoutOrCallerTokenSource ts = SetTokenSource();
            try
            {
                return await this.TraceContextFreeAsync(async activity =>
                {
                    try
                    {
                        return await ExecuteUpdateAsyncInternal(ts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ts.IsCancelledByCaller && IsCancellation(ex, ts.Token))
                    {
                        throw ExecutionCancelled(ex, ts.CallerToken);
                    }
                    catch (Exception ex) when (IsCancellation(ex, ts.Token))
                    {
                        // We can't safely distinguish query_timeout from user_cancel
                        // here: the statement-level CTS has a CancelAfter timer AND
                        // the parent driver can call Statement.Cancel() (which also
                        // triggers ts.Token). Disambiguating requires cross-layer
                        // state and is deferred per adbc-drivers/databricks#481.
                        throw new TimeoutException("The query execution timed out or was cancelled. Consider increasing the query timeout value.", ex);
                    }
                    catch (Exception ex) when (ex is not HiveServer2Exception)
                    {
                        ErrorKindClassifier.Tag(activity, ex);
                        throw new HiveServer2Exception($"An unexpected error occurred while fetching results. '{ApacheUtility.FormatExceptionMessage(ex)}'", ex);
                    }
                }, ClassName + "." + nameof(ExecuteUpdateAsync)).ConfigureAwait(false);
            }
            finally
            {
                DisposeTokenSource();
            }
        }

        public override void SetOption(string key, string value)
        {
            switch (key)
            {
                case ApacheParameters.PollTimeMilliseconds:
                    UpdatePollTimeIfValid(key, value);
                    break;
                case ApacheParameters.BatchSize:
                    UpdateBatchSizeIfValid(key, value);
                    break;
                case ApacheParameters.BatchSizeStopCondition:
                    if (ApacheUtility.BooleanIsValid(key, value, out bool enableBatchSizeStopCondition))
                    {
                        EnableBatchSizeStopCondition = enableBatchSizeStopCondition;
                    }
                    break;
                case ApacheParameters.QueryTimeoutSeconds:
                    if (ApacheUtility.QueryTimeoutIsValid(key, value, out int queryTimeoutSeconds))
                    {
                        QueryTimeoutSeconds = queryTimeoutSeconds;
                    }
                    break;
                case ApacheParameters.IsMetadataCommand:
                    if (ApacheUtility.BooleanIsValid(key, value, out bool isMetadataCommand))
                    {
                        IsMetadataCommand = isMetadataCommand;
                    }
                    break;
                case ApacheParameters.CatalogName:
                    this.CatalogName = value;
                    break;
                case ApacheParameters.SchemaName:
                    this.SchemaName = value;
                    break;
                case ApacheParameters.TableName:
                    this.TableName = value;
                    break;
                case ApacheParameters.TableTypes:
                    this.TableTypes = value;
                    break;
                case ApacheParameters.ColumnName:
                    this.ColumnName = value;
                    break;
                case ApacheParameters.ForeignCatalogName:
                    this.ForeignCatalogName = value;
                    break;
                case ApacheParameters.ForeignSchemaName:
                    this.ForeignSchemaName = value;
                    break;
                case ApacheParameters.ForeignTableName:
                    this.ForeignTableName = value;
                    break;
                case ApacheParameters.EscapePatternWildcards:
                    if (ApacheUtility.BooleanIsValid(key, value, out bool escapePatternWildcards))
                    {
                        this.EscapePatternWildcards = escapePatternWildcards;
                    }
                    break;
                case AdbcOptions.Telemetry.TraceParent:
                    SetTraceParent(string.IsNullOrWhiteSpace(value) ? null : value);
                    break;
                default:
                    throw AdbcException.NotImplemented($"Option '{key}' is not implemented.");
            }
        }

        protected async Task<IResponse> ExecuteStatementAsync(CancellationToken cancellationToken = default)
        {
            return await this.TraceContextFreeAsync(async activity =>
            {
                if (Connection.SessionHandle == null)
                {
                    throw new InvalidOperationException("Invalid session");
                }

                activity?.AddTag(SemanticConventions.Db.Client.Connection.SessionId, Connection.SessionHandle.SessionId.Guid, "N");
                TExecuteStatementReq executeRequest = new TExecuteStatementReq(Connection.SessionHandle, SqlQuery!);
                SetStatementProperties(executeRequest);
                IResponse response = await Connection.Client.ExecuteStatement(executeRequest, cancellationToken).ConfigureAwait(false);
                HiveServer2Connection.HandleThriftResponse(response.Status!, activity);
                activity?.AddTag(SemanticConventions.Db.Response.OperationId, response.OperationHandle!.OperationId.Guid, "N");

                // Capture direct results if they're available
                if (response.DirectResults != null)
                {
                    if (!string.IsNullOrEmpty(response.DirectResults.OperationStatus.DisplayMessage))
                    {
                        ErrorKindClassifier.Tag(activity, HiveServer2.ActivityKeys.Db.ErrorKindValues.ServerError);
                        // Pass InternalError explicitly: this is a server-side execution failure,
                        // the same class as HandleThriftResponse's ThrowErrorResponse (which
                        // defaults to InternalError). Omitting the status left it at the base
                        // AdbcException default (UnknownError), making this DirectResults path the
                        // only server-error throw that disagreed — both with the other Thrift path
                        // and with the SEA path (DatabricksException(..., InternalError)).
                        throw new HiveServer2Exception(response.DirectResults.OperationStatus.DisplayMessage, AdbcStatusCode.InternalError)
                            .SetSqlState(response.DirectResults.OperationStatus.SqlState)
                            .SetNativeError(response.DirectResults.OperationStatus.ErrorCode);
                    }
                }
                return response;
            }, ClassName + "." + nameof(ExecuteStatementAsync)).ConfigureAwait(false);
        }

        protected internal int PollTimeMilliseconds { get; private set; } = HiveServer2Connection.PollTimeMillisecondsDefault;

        public virtual long BatchSize { get; protected set; } = HiveServer2Connection.BatchSizeDefault;

        public bool EnableBatchSizeStopCondition { get; protected set; } = HiveServer2Connection.EnableBatchSizeStopConditionDefault;

        public int QueryTimeoutSeconds
        {
            // Coordinate updates with the connection
            get => Connection.QueryTimeoutSeconds;
            set => Connection.QueryTimeoutSeconds = value;
        }

        protected internal bool IsMetadataCommand { get; set; } = false;
        protected internal string? CatalogName { get; set; }
        protected internal string? SchemaName { get; set; }
        protected internal string? TableName { get; set; }
        protected internal string? TableTypes { get; set; }
        protected internal string? ColumnName { get; set; }
        protected internal string? ForeignCatalogName { get; set; }
        protected internal string? ForeignSchemaName { get; set; }
        protected internal string? ForeignTableName { get; set; }
        protected internal bool EscapePatternWildcards { get; set; } = false;

        public HiveServer2Connection Connection { get; private set; }

        // Keep the original Client property for internal use
        public TCLIService.IAsync Client => Connection.Client;

        public override string AssemblyName => HiveServer2Connection.s_assemblyName;

        public override string AssemblyVersion => HiveServer2Connection.s_assemblyVersion;

        private void UpdatePollTimeIfValid(string key, string value) => PollTimeMilliseconds = !string.IsNullOrEmpty(key) && int.TryParse(value, result: out int pollTimeMilliseconds) && pollTimeMilliseconds >= 0
            ? pollTimeMilliseconds
            : throw new ArgumentOutOfRangeException(key, value, $"The value '{value}' for option '{key}' is invalid. Must be a numeric value greater than or equal to 0.");

        private void UpdateBatchSizeIfValid(string key, string value) => BatchSize = !string.IsNullOrEmpty(value) && long.TryParse(value, out long batchSize) && batchSize > 0
            ? batchSize
            : throw new ArgumentOutOfRangeException(key, value, $"The value '{value}' for option '{key}' is invalid. Must be a numeric value greater than zero.");

        private string? EscapePatternWildcardsInName(string? name)
        {
            if (!EscapePatternWildcards || name == null)
                return name;
            // Escape both _ and %
            return name.Replace("_", "\\_").Replace("%", "\\%");
        }

        protected void ValidateOptions(IReadOnlyDictionary<string, string> properties)
        {
            foreach (KeyValuePair<string, string> kvp in properties)
            {
                switch (kvp.Key)
                {
                    case ApacheParameters.BatchSize:
                    case ApacheParameters.PollTimeMilliseconds:
                    case ApacheParameters.QueryTimeoutSeconds:
                        {
                            SetOption(kvp.Key, kvp.Value);
                            break;
                        }
                }
            }
        }

        private async Task<QueryResult> ExecuteMetadataCommandQuery(CancellationToken cancellationToken)
        {
            return await this.TraceContextFreeAsync(async activity =>
            {
                activity?.AddTag(SemanticConventions.Db.Query.Text, SqlQuery ?? "<null>");
                return SqlQuery?.ToLowerInvariant() switch
                {
                    GetCatalogsCommandName => await GetCatalogsAsync(cancellationToken).ConfigureAwait(false),
                    GetSchemasCommandName => await GetSchemasAsync(cancellationToken).ConfigureAwait(false),
                    GetTablesCommandName => await GetTablesAsync(cancellationToken).ConfigureAwait(false),
                    GetColumnsCommandName => await GetColumnsAsync(cancellationToken).ConfigureAwait(false),
                    GetPrimaryKeysCommandName => await GetPrimaryKeysAsync(cancellationToken).ConfigureAwait(false),
                    GetCrossReferenceCommandName => await GetCrossReferenceAsync(cancellationToken).ConfigureAwait(false),
                    GetColumnsExtendedCommandName => await GetColumnsExtendedAsync(cancellationToken).ConfigureAwait(false),
                    null or "" => throw new ArgumentNullException(nameof(SqlQuery), $"Metadata command for property 'SqlQuery' must not be empty or null. Supported metadata commands: {SupportedMetadataCommands}"),
                    _ => throw new NotSupportedException($"Metadata command '{SqlQuery}' is not supported. Supported metadata commands: {SupportedMetadataCommands}"),
                };
            }, ClassName + "." + nameof(ExecuteMetadataCommandQuery)).ConfigureAwait(false);
        }
        // This method is for internal use only and is not available for external use.
        // It retrieves cross-reference data where the current table is treated as a foreign table.
        // This is used in GetColumnsExtendedAsync to fetch foreign key relationships.
        /// Note: Unlike other metadata queries, this method does not escape underscores in names
        /// since the backend treats these as exact match queries rather than pattern matches.
        protected virtual async Task<QueryResult> GetCrossReferenceAsForeignTableAsync(CancellationToken cancellationToken = default)
        {
            IResponse response = await Connection.GetCrossReferenceAsync(
                null,
                null,
                null,
                CatalogName,
                SchemaName,
                TableName,
                cancellationToken).ConfigureAwait(false);

            return await GetQueryResult(response, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the cross reference (foreign key) information for the specified tables.
        /// Note: Unlike other metadata queries, this method does not escape underscores in names
        /// since the backend treats these as exact match queries rather than pattern matches.
        /// </summary>
        protected virtual async Task<QueryResult> GetCrossReferenceAsync(CancellationToken cancellationToken = default)
        {
            IResponse response = await Connection.GetCrossReferenceAsync(
                CatalogName,
                SchemaName,
                TableName,
                ForeignCatalogName,
                ForeignSchemaName,
                ForeignTableName,
                cancellationToken).ConfigureAwait(false);

            return await GetQueryResult(response, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the primary key information for the specified table.
        /// Note: Unlike other metadata queries, this method does not escape underscores in names
        /// since the backend treats these as exact match queries rather than pattern matches.
        /// </summary>
        protected virtual async Task<QueryResult> GetPrimaryKeysAsync(CancellationToken cancellationToken = default)
        {
            IResponse response = await Connection.GetPrimaryKeysAsync(
                CatalogName,
                SchemaName,
                TableName,
                cancellationToken).ConfigureAwait(false);

            return await GetQueryResult(response, cancellationToken).ConfigureAwait(false);
        }

        protected virtual async Task<QueryResult> GetCatalogsAsync(CancellationToken cancellationToken = default)
        {
            IResponse response = await Connection.GetCatalogsAsync(cancellationToken).ConfigureAwait(false);

            return await GetQueryResult(response, cancellationToken).ConfigureAwait(false);
        }

        protected virtual async Task<QueryResult> GetSchemasAsync(CancellationToken cancellationToken = default)
        {
            IResponse response = await Connection.GetSchemasAsync(
                EscapePatternWildcardsInName(CatalogName),
                EscapePatternWildcardsInName(SchemaName),
                cancellationToken).ConfigureAwait(false);

            return await GetQueryResult(response, cancellationToken).ConfigureAwait(false);
        }

        protected virtual async Task<QueryResult> GetTablesAsync(CancellationToken cancellationToken = default)
        {
            // Distinguish an UNSET types filter (null → all types) from an EMPTY one
            // (empty string → match NO types). An empty, non-null filter short-circuits
            // to an empty result without an RPC — mirroring databricks-jdbc's
            // listTables — because the Thrift server treats an empty TableTypes list as
            // "unset" (returns all), so it cannot enforce empty→none itself. Follows
            // java.sql.DatabaseMetaData.getTables (null = all types).
            if (this.TableTypes != null && this.TableTypes.Length == 0)
            {
                return MetadataSchemaFactory.CreateEmptyTablesResult();
            }

            // TableTypes is now either null (no filter → all) or non-empty. The empty
            // case is handled by the short-circuit above.
            List<string>? tableTypesList = this.TableTypes?.Split(',').ToList();
            IResponse response = await Connection.GetTablesAsync(
                EscapePatternWildcardsInName(CatalogName),
                EscapePatternWildcardsInName(SchemaName),
                EscapePatternWildcardsInName(TableName),
                tableTypesList,
                cancellationToken).ConfigureAwait(false);

            return await GetQueryResult(response, cancellationToken).ConfigureAwait(false);
        }

        protected virtual async Task<QueryResult> GetColumnsAsync(CancellationToken cancellationToken = default)
        {
            IResponse response = await Connection.GetColumnsAsync(
                EscapePatternWildcardsInName(CatalogName),
                EscapePatternWildcardsInName(SchemaName),
                EscapePatternWildcardsInName(TableName),
                EscapePatternWildcardsInName(ColumnName),
                cancellationToken).ConfigureAwait(false);

            // For GetColumns, we need to enhance the result with BASE_TYPE_NAME
            if (!Connection.TryGetDirectResults(response.DirectResults, out TGetResultSetMetadataResp? metadata, out TRowSet? rowSet))
            {
                // Poll and fetch results
                await Connection.PollForResponseAsync(response.OperationHandle!, Connection.Client, PollTimeMilliseconds, cancellationToken).ConfigureAwait(false);

                // Get metadata
                metadata = await Connection.GetResultSetMetadataAsync(response.OperationHandle!, Connection.Client, cancellationToken).ConfigureAwait(false);

                // Fetch the results
                rowSet = await Connection.FetchResultsAsync(response.OperationHandle!, BatchSize, cancellationToken).ConfigureAwait(false);
            }

            // Common processing for both paths
            Schema schema = Connection.SchemaParser.GetArrowSchema(metadata!.Schema, Connection.DataTypeConversion);
            int columnCount = HiveServer2Reader.GetColumnCount(rowSet);
            int rowCount = HiveServer2Reader.GetRowCount(rowSet, columnCount);
            IReadOnlyList<IArrowArray> data = HiveServer2Reader.GetArrowArrayData(rowSet, columnCount, schema, Connection.DataTypeConversion);

            // Return the enhanced result with added BASE_TYPE_NAME column
            return EnhanceGetColumnsResult(schema, data, rowCount, metadata, rowSet);
        }

        private async Task<Schema> GetResultSetSchemaAsync(TOperationHandle operationHandle, TCLIService.IAsync client, CancellationToken cancellationToken = default)
        {
            TGetResultSetMetadataResp response = await Connection.GetResultSetMetadataAsync(operationHandle, client, cancellationToken).ConfigureAwait(false);
            return GetSchemaFromMetadata(response);
        }

        private async Task<QueryResult> GetQueryResult(IResponse response, CancellationToken cancellationToken)
        {
            return await this.TraceContextFreeAsync(async activity =>
            {
                HiveServer2Connection.HandleThriftResponse(response.Status!, activity);
                if (Connection.TryGetDirectResults(response.DirectResults, out QueryResult? result))
                {
                    return result!;
                }

                await Connection.PollForResponseAsync(response.OperationHandle!, Connection.Client, PollTimeMilliseconds, cancellationToken).ConfigureAwait(false);
                Schema schema = await GetResultSetSchemaAsync(response.OperationHandle!, Connection.Client, cancellationToken).ConfigureAwait(false);

                return new QueryResult(-1, Connection.NewReader(this, schema, response));
            }, ClassName + "." + nameof(GetQueryResult)).ConfigureAwait(false);
        }

        protected internal QueryResult EnhanceGetColumnsResult(Schema originalSchema, IReadOnlyList<IArrowArray> originalData,
            int rowCount, TGetResultSetMetadataResp metadata, TRowSet rowSet)
        {
            var columnMap = Connection.GetColumnIndexMap(metadata.Schema.Columns);
            int typeNameIndex = columnMap["TYPE_NAME"];
            int dataTypeIndex = columnMap["DATA_TYPE"];
            int columnSizeIndex = columnMap["COLUMN_SIZE"];
            int decimalDigitsIndex = columnMap["DECIMAL_DIGITS"];

            StringArray typeNames = (StringArray)originalData[typeNameIndex];
            Int32Array originalColumnSizes = (Int32Array)originalData[columnSizeIndex];
            Int32Array originalDecimalDigits = (Int32Array)originalData[decimalDigitsIndex];
            ReadOnlySpan<int> rawDataTypes = rowSet.Columns[dataTypeIndex].I32Val.Values.Values;

            var enhancedFields = originalSchema.FieldsList.ToList();
            enhancedFields.Add(new Field(MetadataColumnNames.BaseTypeName, StringType.Default, true));
            Schema enhancedSchema = new Schema(enhancedFields, originalSchema.Metadata);

            int length = typeNames.Length;
            var baseTypeNames = new List<string>(length);
            var columnSizeValues = new List<int>(length);
            var decimalDigitsValues = new List<int>(length);

            for (int i = 0; i < length; i++)
            {
                string typeName = typeNames.GetString(i) ?? string.Empty;
                short colType = (short)rawDataTypes[i];
                int columnSize = originalColumnSizes.GetValue(i).GetValueOrDefault();
                int decimalDigits = originalDecimalDigits.GetValue(i).GetValueOrDefault();

                var tableInfo = new TableInfo(string.Empty);
                Connection.SetPrecisionScaleAndTypeName(colType, typeName, tableInfo, columnSize, decimalDigits);

                baseTypeNames.Add(
                    tableInfo.BaseTypeName.Count > 0
                        ? tableInfo.BaseTypeName[0] ?? typeName
                        : typeName);

                columnSizeValues.Add(
                    tableInfo.Precision.Count > 0
                        ? tableInfo.Precision[0].GetValueOrDefault(columnSize)
                        : columnSize);

                decimalDigitsValues.Add(
                    tableInfo.Scale.Count > 0
                        ? tableInfo.Scale[0].GetValueOrDefault((short)decimalDigits)
                        : decimalDigits);
            }

            StringArray baseTypeNameArray = new StringArray.Builder().AppendRange(baseTypeNames).Build();
            Int32Array columnSizeArray = new Int32Array.Builder().AppendRange(columnSizeValues).Build();
            Int32Array decimalDigitsArray = new Int32Array.Builder().AppendRange(decimalDigitsValues).Build();

            var enhancedData = new List<IArrowArray>(originalData);
            enhancedData[columnSizeIndex] = columnSizeArray;
            enhancedData[decimalDigitsIndex] = decimalDigitsArray;
            enhancedData.Add(baseTypeNameArray);

            return new QueryResult(rowCount, new HiveInfoArrowStream(enhancedSchema, enhancedData));
        }

        // Helper method to read all batches from a stream
        private async Task<(List<RecordBatch> Batches, Schema Schema, int TotalRows)> ReadAllBatchesAsync(
            IArrowArrayStream stream, CancellationToken cancellationToken)
        {
            List<RecordBatch> batches = new List<RecordBatch>();
            int totalRows = 0;
            Schema schema = stream.Schema;

            // Read all batches
            while (true)
            {
                var batch = await stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                if (batch == null) break;

                if (batch.Length > 0)
                {
                    batches.Add(batch);
                    totalRows += batch.Length;
                }
                else
                {
                    batch.Dispose();
                }
            }

            return (batches, schema, totalRows);
        }

        protected virtual async Task<QueryResult> GetColumnsExtendedAsync(CancellationToken cancellationToken = default)
        {
            // 1. Get all three results at once
            var columnsResult = await GetColumnsAsync(cancellationToken).ConfigureAwait(false);
            if (columnsResult.Stream == null)
            {
                // TODO: Add log or throw
                return columnsResult;
            }

            var pkResult = await GetPrimaryKeysAsync(cancellationToken).ConfigureAwait(false);

            // For FK lookup, we need to pass in the current catalog/schema/table as the foreign table
            var fkResult = await GetCrossReferenceAsForeignTableAsync(cancellationToken).ConfigureAwait(false);

            // 2. Read all batches into memory
            List<RecordBatch> columnsBatches;
            int totalRows;
            Schema columnsSchema;
            StringArray? columnNames = null;
            int colNameIndex = -1;

            // Extract column data
            using (var stream = columnsResult.Stream)
            {
                colNameIndex = stream.Schema.GetFieldIndex("COLUMN_NAME");
                if (colNameIndex < 0)
                {
                    // TODO: Add log or throw
                    return columnsResult; // Can't match without column names
                }

                var batchResult = await ReadAllBatchesAsync(stream, cancellationToken).ConfigureAwait(false);
                columnsBatches = batchResult.Batches;
                columnsSchema = batchResult.Schema;
                totalRows = batchResult.TotalRows;

                if (columnsBatches.Count == 0)
                {
                    // Return empty result with complete schema
                    return CreateEmptyExtendedColumnsResult(columnsSchema);
                }

                // Create column names array from all batches using ArrayDataConcatenator.Concatenate
                List<ArrayData> columnNameArrayDataList = columnsBatches.Select(batch =>
                    batch.Column(colNameIndex).Data).ToList();
                ArrayData? concatenatedColumnNames = ArrayDataConcatenator.Concatenate(columnNameArrayDataList);
                columnNames = (StringArray)ArrowArrayFactory.BuildArray(concatenatedColumnNames!);
            }

            // 3. Create combined schema and prepare data
            var allFields = new List<Field>(columnsSchema.FieldsList);
            var combinedData = new List<IArrowArray>();

            // 4. Add all columns data by combining all batches
            for (int colIdx = 0; colIdx < columnsSchema.FieldsList.Count; colIdx++)
            {
                if (columnsBatches.Count == 0)
                    continue;

                var field = columnsSchema.GetFieldByIndex(colIdx);

                // Collect arrays for this column from all batches
                var columnArrays = new List<IArrowArray>();
                foreach (var batch in columnsBatches)
                {
                    columnArrays.Add(batch.Column(colIdx));
                }

                List<ArrayData> arrayDataList = columnArrays.Select(arr => arr.Data).ToList();
                ArrayData? concatenatedData = ArrayDataConcatenator.Concatenate(arrayDataList);
                IArrowArray array = ArrowArrayFactory.BuildArray(concatenatedData);
                combinedData.Add(array);
            }

            // 5. Process PK and FK data using helper methods with selected fields
            await ProcessRelationshipDataSafe(pkResult, PrimaryKeyPrefix, "COLUMN_NAME",
                PrimaryKeyFields, // Selected PK fields
                columnNames, totalRows,
                allFields, combinedData, cancellationToken).ConfigureAwait(false);

            await ProcessRelationshipDataSafe(fkResult, ForeignKeyPrefix, "FKCOLUMN_NAME",
                ForeignKeyFields, // Selected FK fields
                columnNames, totalRows,
                allFields, combinedData, cancellationToken).ConfigureAwait(false);

            // 6. Return the combined result
            var combinedSchema = new Schema(allFields, columnsSchema.Metadata);

            return new QueryResult(totalRows, new HiveInfoArrowStream(combinedSchema, combinedData));
        }

        // Helper method to create an empty result with the complete extended columns schema
        protected static QueryResult CreateEmptyExtendedColumnsResult(Schema baseSchema)
        {
            // Create the complete schema with all fields
            var allFields = new List<Field>(baseSchema.FieldsList);
            // Add PK fields
            foreach (var field in PrimaryKeyFields)
            {
                allFields.Add(new Field(PrimaryKeyPrefix + field, StringType.Default, true));
            }
            // Add FK fields
            foreach (var field in ForeignKeyFields)
            {
                IArrowType fieldType = field != "KEQ_SEQ" ? StringType.Default : Int32Type.Default;
                allFields.Add(new Field(ForeignKeyPrefix + field, fieldType, true));
            }

            var combinedSchema = new Schema(allFields, baseSchema.Metadata);

            // Create empty arrays for all fields
            var combinedData = new List<IArrowArray>();
            foreach (var field in allFields)
            {
                switch (field.DataType.TypeId)
                {
                    case ArrowTypeId.String:
                        combinedData.Add(new StringArray.Builder().Build());
                        break;
                    case ArrowTypeId.Int8:
                        combinedData.Add(new Int8Array.Builder().Build());
                        break;
                    case ArrowTypeId.Int16:
                        combinedData.Add(new Int16Array.Builder().Build());
                        break;
                    case ArrowTypeId.Int32:
                        combinedData.Add(new Int32Array.Builder().Build());
                        break;
                    case ArrowTypeId.Int64:
                        combinedData.Add(new Int64Array.Builder().Build());
                        break;
                    case ArrowTypeId.Boolean:
                        combinedData.Add(new BooleanArray.Builder().Build());
                        break;
                    case ArrowTypeId.Float:
                        combinedData.Add(new FloatArray.Builder().Build());
                        break;
                    case ArrowTypeId.Double:
                        combinedData.Add(new DoubleArray.Builder().Build());
                        break;
                    case ArrowTypeId.Date32:
                        combinedData.Add(new Date32Array.Builder().Build());
                        break;
                    case ArrowTypeId.Date64:
                        combinedData.Add(new Date64Array.Builder().Build());
                        break;
                    case ArrowTypeId.Timestamp:
                        combinedData.Add(new TimestampArray.Builder().Build());
                        break;
                    case ArrowTypeId.Decimal128:
                        combinedData.Add(new Decimal128Array.Builder((Decimal128Type)field.DataType).Build());
                        break;
                    default:
                        throw AdbcException.NotImplemented(
                            $"Data type '{field.DataType}' is not supported for empty extended columns result.");
                }
            }

            return new QueryResult(0, new HiveInfoArrowStream(combinedSchema, combinedData));
        }

        /**
         * Process relationship data (primary/foreign keys) from query results and add to the output.
         * This method handles data from PK/FK queries and correlates it with column data.
         *
         * How it works:
         * 1. Add relationship columns to the schema (PK/FK columns with prefixed names)
         * 2. Read relationship data from source records
         * 3. Build a mapping of column names to their relationship values
         * 4. Create arrays for each field, aligning values with the main column result
         */
        internal async Task ProcessRelationshipDataSafe(QueryResult result, string prefix, string relationColNameField,
            string[] includeFields, StringArray colNames, int rowCount,
            List<Field> allFields, List<IArrowArray> combinedData, CancellationToken cancellationToken)
        {
            // STEP 1: Add relationship fields to the output schema
            // Each field name is prefixed (e.g., "PK_" for primary keys, "FK_" for foreign keys)
            if (result.Stream != null)
            {
                var schema = result.Stream.Schema;
                foreach (var fieldName in includeFields)
                {
                    int fieldIndex = schema.GetFieldIndex(fieldName);
                    IArrowType arrowType = StringType.Default; // fallback
                    if (fieldIndex >= 0)
                    {
                        arrowType = schema.GetFieldByIndex(fieldIndex).DataType;
                    }
                    allFields.Add(new Field(prefix + fieldName, arrowType, true));
                }
            }
            else
            {
                // fallback: if no stream, add as string
                foreach (var fieldName in includeFields)
                {
                    allFields.Add(new Field(prefix + fieldName, StringType.Default, true));
                }
            }

            // STEP 2: Create a dictionary to map column names to their relationship values
            // Structure: Dictionary<fieldName, Dictionary<columnName, relationshipValue>>
            // For primary keys - only columns that are PKs are stored:
            // {"COLUMN_NAME": {"id": "id"}}
            // For foreign keys - only columns that are FKs are stored:
            // {"FKCOLUMN_NAME": {"DOLocationId": "LocationId"}}
            var relationData = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);

            // STEP 3: Extract relationship data from the query result
            if (result.Stream != null)
            {
                using (var stream = result.Stream)
                {
                    // Find the column index that contains our key values (e.g., COLUMN_NAME for PK or FKCOLUMN_NAME for FK)
                    int keyColIndex = stream.Schema.GetFieldIndex(relationColNameField);
                    if (keyColIndex >= 0)
                    {
                        // STEP 3.1: Process each record batch from the relationship data source
                        while (true)
                        {
                            var batch = await stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                            if (batch == null) break;

                            // STEP 3.2: Map field names to their column indices for quick lookup
                            Dictionary<string, int> fieldIndices = new Dictionary<string, int>();
                            foreach (var fieldName in includeFields)
                            {
                                int index = stream.Schema.GetFieldIndex(fieldName);
                                if (index >= 0) fieldIndices[fieldName] = index;
                            }

                            // STEP 3.3: Process each row in the batch
                            for (int i = 0; i < batch.Length; i++)
                            {
                                // Get the key column value (e.g., column name this relationship applies to)
                                StringArray keyCol = (StringArray)batch.Column(keyColIndex);
                                if (keyCol.IsNull(i)) continue;

                                string keyValue = keyCol.GetString(i);

                                if (string.IsNullOrEmpty(keyValue)) continue;

                                // STEP 3.4: For each included field, extract its value and store in our map
                                foreach (var pair in fieldIndices)
                                {
                                    // Ensure we have an entry for this field
                                    if (!relationData.TryGetValue(pair.Key, out var fieldData))
                                    {
                                        fieldData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                                        relationData[pair.Key] = fieldData;
                                    }
                                    // Store the relationship value: columnName -> value
                                    IArrowArray fieldArray = batch.Column(pair.Value);
                                    if (fieldArray is Int32Array int32ArrayField)
                                    {
                                        var val = int32ArrayField.GetValue(i);
                                        relationData[pair.Key][keyValue] = val.GetValueOrDefault();
                                    }
                                    else
                                    {
                                        // Default: treat as string array
                                        var stringArrayFallback = (StringArray)fieldArray;
                                        relationData[pair.Key][keyValue] = stringArrayFallback.GetString(i);
                                    }

                                }
                            }
                        }
                    }
                }
            }

            // STEP 4: Build Arrow arrays for each relationship field
            foreach (var fieldName in includeFields)
            {
                relationData.TryGetValue(fieldName, out var fieldData);
                IArrowType arrowType = StringType.Default;
                if (result.Stream != null)
                {
                    int fieldIndex = result.Stream.Schema.GetFieldIndex(fieldName);
                    if (fieldIndex >= 0)
                        arrowType = result.Stream.Schema.GetFieldByIndex(fieldIndex).DataType;
                }

                if (arrowType.TypeId == ArrowTypeId.Int32)
                {
                    var builder = new Int32Array.Builder();
                    for (int i = 0; i < colNames.Length; i++)
                    {
                        string? colName = colNames.GetString(i);
                        if (!string.IsNullOrEmpty(colName) && fieldData != null && fieldData.TryGetValue(colName!, out var fieldValue))
                        {
                            if (fieldValue is int intVal)
                            {
                                builder.Append(intVal);
                            }
                            else if (fieldValue is string strVal && int.TryParse(strVal, out int parsed))
                            {
                                builder.Append(parsed);
                            }
                            else
                            {
                                builder.AppendNull();
                            }
                        }
                        else
                        {
                            builder.AppendNull();
                        }
                    }
                    combinedData.Add(builder.Build());
                }
                else
                {
                    var builder = new StringArray.Builder();
                    for (int i = 0; i < colNames.Length; i++)
                    {
                        string? colName = colNames.GetString(i);
                        string? value = null;
                        if (!string.IsNullOrEmpty(colName) &&
                            fieldData != null &&
                            fieldData.TryGetValue(colName!, out var fieldValue))
                        {
                            value = (string?)fieldValue;
                        }
                        builder.Append(value);
                    }
                    combinedData.Add(builder.Build());
                }
            }
        }

        /// <inheritdoc/>
        public virtual bool HasDirectResults(IResponse response) => response?.DirectResults?.ResultSet != null && response.DirectResults.ResultSetMetadata != null;

        /// <inheritdoc/>
        public bool TryGetDirectResults(IResponse response, out TSparkDirectResults? directResults)
        {
            if (HasDirectResults(response))
            {
                directResults = response!.DirectResults;
                return true;
            }
            directResults = null;
            return false;
        }

        /// <inheritdoc/>
        public override void Cancel()
        {
            this.TraceActivity(_ =>
            {
                // This will cancel any operation using the current token source
                CancelTokenSource();
            }, ClassName + "." + nameof(Cancel));
        }

        private async Task CleanUpOperationAsync(IResponse response, bool cancel)
        {
            // Direct results can report that the server has already closed the operation.
            if (response.OperationHandle == null ||
                response.DirectResults?.CloseOperation?.Status?.StatusCode == TStatusCode.SUCCESS_STATUS)
            {
                return;
            }
            using CancellationTokenSource queueLimit = ApacheUtility.GetCancellationTokenSource(QueryTimeoutSeconds, ApacheUtility.TimeUnit.Seconds);
            // A derived connection can provide its own client.
            ThreadSafeClient client = Client as ThreadSafeClient ?? new ThreadSafeClient(Client);
            await client.CleanUpOperationAsync(response.OperationHandle, cancel, queueLimit.Token).ConfigureAwait(false);
        }

        private TimeoutOrCallerTokenSource SetTokenSource()
        {
            lock (_tokenSourceLock)
            {
                if (_executeTokenSource != null)
                {
                    throw new InvalidOperationException("Simultaneous query or update execution is not allowed. Ensure to complete the query or update before starting a new one.");
                }

                _executeTokenSource = ApacheUtility.GetTimeoutOrCallerTokenSource(QueryTimeoutSeconds, ApacheUtility.TimeUnit.Seconds, _callerToken.Value);
                return _executeTokenSource;
            }
        }

        /// <summary>
        /// Whether the current execution has timed out or been cancelled, even if it is still waiting for
        /// the server. Lets tests wait for the timeout itself, since a busy machine can delay it.
        /// </summary>
        internal bool IsExecutionCancellationRequested
        {
            get
            {
                lock (_tokenSourceLock)
                {
                    return _executeTokenSource?.Token.IsCancellationRequested ?? false;
                }
            }
        }

        private void CancelTokenSource()
        {
            lock (_tokenSourceLock)
            {
                // Cancel any running execution
                _executeTokenSource?.Cancel();
            }
        }

        private void SettleTokenSource()
        {
            lock (_tokenSourceLock)
            {
                _executeTokenSource?.Settle();
            }
        }

        private void DisposeTokenSource()
        {
            TimeoutOrCallerTokenSource? tokenSource;
            lock (_tokenSourceLock)
            {
                tokenSource = _executeTokenSource;
                _executeTokenSource = null;
            }
            // Waits for a cancellation in progress, whose callbacks might need the lock.
            tokenSource?.Dispose();
        }

        private static OperationCanceledException ExecutionCancelled(Exception ex, CancellationToken callerToken) =>
            new OperationCanceledException("The query execution was cancelled.", ex, callerToken);

        private static bool IsCancellation(Exception ex, CancellationToken cancellationToken) =>
            ApacheUtility.ContainsException(ex, out OperationCanceledException? _) ||
            ApacheUtility.ContainsException(ex, out TTransportException? _) && cancellationToken.IsCancellationRequested;
    }
}
