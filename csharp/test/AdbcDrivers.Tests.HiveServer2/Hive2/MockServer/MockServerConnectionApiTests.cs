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

using System.Linq;
using System.Threading.Tasks;
using AdbcDrivers.HiveServer2.TestServer;
using Apache.Arrow;
using Apache.Arrow.Adbc;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Xunit;

namespace AdbcDrivers.Tests.HiveServer2.Hive2.MockServer
{
    /// <summary>
    /// Exercises top-level <see cref="AdbcConnection"/> APIs against the mock:
    /// <c>GetTableSchema</c>, <c>GetInfo</c>, <c>SetOption</c>, <c>GetObjects</c>.
    /// These hit large stretches of HiveServer2Connection that the
    /// statement-only tests don't reach.
    /// </summary>
    [Trait("Category", "MockServer")]
    public class MockServerConnectionApiTests
    {
        [Fact]
        public void GetTableSchema_RoundTripsServerColumns()
        {
            using var scenario = HiveMockServer.Create();
            scenario.Stub.OnGetColumns = _ =>
                MockResult.Builder()
                    .String("TABLE_CAT", "main")
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_NAME", "events")
                    .String("COLUMN_NAME", "id")
                    .Int("DATA_TYPE", (int)TestServerColumnTypes.Bigint)
                    .String("TYPE_NAME", "BIGINT")
                    .Int("COLUMN_SIZE", 19)
                    .Tinyint("BUFFER_LENGTH", 8)
                    .Int("DECIMAL_DIGITS", 0)
                    .Int("NUM_PREC_RADIX", 10)
                    .Int("NULLABLE", 1)
                    .Build();

            Schema schema = scenario.Connection.GetTableSchema("main", "public", "events");
            Assert.Single(schema.FieldsList);
            Assert.Equal("id", schema.FieldsList[0].Name);
            Assert.IsType<Int64Type>(schema.FieldsList[0].DataType);
            Assert.True(schema.FieldsList[0].IsNullable);
        }

        [Fact]
        public async Task GetInfo_ReturnsExpectedDriverValues()
        {
            using var scenario = HiveMockServer.Create();
            using IArrowArrayStream stream = scenario.Connection.GetInfo(new[]
            {
                AdbcInfoCode.DriverName,
                AdbcInfoCode.DriverVersion,
                AdbcInfoCode.DriverArrowVersion,
                AdbcInfoCode.VendorName,
                AdbcInfoCode.VendorSql,
            });
            // We don't pin the exact strings (DriverVersion floats with assembly
            // version), only that GetInfo produces a non-empty info batch
            // covering each requested code without throwing.
            using RecordBatch batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
            Assert.True(batch.Length >= 4);
        }

        [Fact]
        public async Task GetInfo_EmptyCodes_FallsBackToDefaults()
        {
            // With an empty codes list, GetInfo substitutes its internal
            // supported-codes set — exercise that branch.
            using var scenario = HiveMockServer.Create();
            using IArrowArrayStream stream = scenario.Connection.GetInfo(System.Array.Empty<AdbcInfoCode>());
            using RecordBatch batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
        }

        [Fact]
        public void SetOption_TraceParent_AcceptedAfterConnect()
        {
            using var scenario = HiveMockServer.Create();
            // TraceParent is one of the two paths that may be set even after
            // the session is open — exercise the early-return.
            scenario.Connection.SetOption(AdbcOptions.Telemetry.TraceParent, "00-1234-5678-01");
            scenario.Connection.SetOption(AdbcOptions.Telemetry.TraceParent, "");
        }

        [Fact]
        public void SetOption_NonTraceOption_AfterConnect_Throws()
        {
            using var scenario = HiveMockServer.Create();
            // Anything other than the TraceParent fast-path is rejected once
            // SessionHandle is populated.
            AdbcException ex = Assert.Throws<AdbcException>(
                () => scenario.Connection.SetOption("adbc.bogus.unknown", "x"));
            Assert.Equal(AdbcStatusCode.InvalidState, ex.Status);
        }

        [Fact]
        public async Task GetObjects_CatalogsDepth_ReturnsCatalogList()
        {
            using var scenario = HiveMockServer.Create();
            scenario.Stub.OnGetCatalogs = _ =>
                MockResult.Builder()
                    .String("TABLE_CAT", "main", "secondary")
                    .Build();
            using IArrowArrayStream stream = scenario.Connection.GetObjects(
                depth: AdbcConnection.GetObjectsDepth.Catalogs,
                catalogPattern: null,
                dbSchemaPattern: null,
                tableNamePattern: null,
                tableTypes: null,
                columnNamePattern: null);
            using RecordBatch batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
            Assert.True(batch.Length >= 1);
        }

        [Fact]
        public async Task GetObjects_DbSchemasDepth_RoutesToBothCatalogsAndSchemas()
        {
            bool calledGetCatalogs = false, calledGetSchemas = false;
            using var scenario = HiveMockServer.Create();
            scenario.Stub.OnGetCatalogs = _ =>
            {
                calledGetCatalogs = true;
                return MockResult.Builder().String("TABLE_CAT", "main").Build();
            };
            scenario.Stub.OnGetSchemas = _ =>
            {
                calledGetSchemas = true;
                return MockResult.Builder()
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_CATALOG", "main")
                    .Build();
            };
            using IArrowArrayStream stream = scenario.Connection.GetObjects(
                depth: AdbcConnection.GetObjectsDepth.DbSchemas,
                catalogPattern: null,
                dbSchemaPattern: null,
                tableNamePattern: null,
                tableTypes: null,
                columnNamePattern: null);
            // Force materialization.
            while (true)
            {
                using RecordBatch? batch = await stream.ReadNextRecordBatchAsync();
                if (batch == null) break;
            }
            Assert.True(calledGetCatalogs);
            Assert.True(calledGetSchemas);
        }

        [Fact]
        public async Task GetObjects_TablesDepth_DrivesTablesBranch()
        {
            using var scenario = HiveMockServer.Create();
            scenario.Stub.OnGetCatalogs = _ =>
                MockResult.Builder().String("TABLE_CAT", "main").Build();
            scenario.Stub.OnGetSchemas = _ =>
                MockResult.Builder()
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_CATALOG", "main")
                    .Build();
            scenario.Stub.OnGetTables = _ =>
                MockResult.Builder()
                    .String("TABLE_CAT", "main")
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_NAME", "events")
                    .String("TABLE_TYPE", "TABLE")
                    .String("REMARKS", "")
                    .Build();
            using IArrowArrayStream stream = scenario.Connection.GetObjects(
                depth: AdbcConnection.GetObjectsDepth.Tables,
                catalogPattern: null,
                dbSchemaPattern: null,
                tableNamePattern: null,
                tableTypes: null,
                columnNamePattern: null);
            using RecordBatch batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);
        }

        [Fact]
        public async Task GetObjects_AllDepth_DrivesBuildColumnsPath()
        {
            // depth=All forces GetObjectsResultBuilder.BuildColumns to fire on
            // each table's column list, exercising the otherwise-dormant
            // ~80-line column-aggregation block.
            using var scenario = HiveMockServer.Create();
            scenario.Stub.OnGetCatalogs = _ =>
                MockResult.Builder().String("TABLE_CAT", "main").Build();
            scenario.Stub.OnGetSchemas = _ =>
                MockResult.Builder()
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_CATALOG", "main")
                    .Build();
            scenario.Stub.OnGetTables = _ =>
                MockResult.Builder()
                    .String("TABLE_CAT", "main")
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_NAME", "events")
                    .String("TABLE_TYPE", "TABLE")
                    .String("REMARKS", "")
                    .Build();
            scenario.Stub.OnGetColumns = _ =>
                MockResult.Builder()
                    .String("TABLE_CAT", "main", "main")
                    .String("TABLE_SCHEM", "public", "public")
                    .String("TABLE_NAME", "events", "events")
                    .String("COLUMN_NAME", "id", "name")
                    .Int("DATA_TYPE", (int)TestServerColumnTypes.Bigint, (int)TestServerColumnTypes.Varchar)
                    .String("TYPE_NAME", "BIGINT", "STRING")
                    .Int("COLUMN_SIZE", 19, 255)
                    .Tinyint("BUFFER_LENGTH", 8, 1)
                    .Int("DECIMAL_DIGITS", 0, 0)
                    .Int("NUM_PREC_RADIX", 10, 0)
                    .Int("NULLABLE", 1, 1)
                    .String("REMARKS", "", "")
                    .String("COLUMN_DEF", "", "")
                    .Int("SQL_DATA_TYPE", 0, 0)
                    .Int("SQL_DATETIME_SUB", 0, 0)
                    .Int("CHAR_OCTET_LENGTH", 0, 255)
                    .Int("ORDINAL_POSITION", 1, 2)
                    .String("IS_NULLABLE", "YES", "YES")
                    .String("SCOPE_CATALOG", "", "")
                    .String("SCOPE_SCHEMA", "", "")
                    .String("SCOPE_TABLE", "", "")
                    .Smallint("SOURCE_DATA_TYPE", 0, 0)
                    .String("IS_AUTO_INCREMENT", "NO", "NO")
                    .Build();
            using IArrowArrayStream stream = scenario.Connection.GetObjects(
                depth: AdbcConnection.GetObjectsDepth.All,
                catalogPattern: null,
                dbSchemaPattern: null,
                tableNamePattern: null,
                tableTypes: null,
                columnNamePattern: null);
            // Drain so column-build runs to completion.
            while (true)
            {
                using RecordBatch? batch = await stream.ReadNextRecordBatchAsync();
                if (batch == null) break;
            }
        }

        /// <summary>
        /// GetColumns has no table type filter and runs after GetTables, so it can
        /// return columns of tables that GetTables did not list. Those columns must
        /// be left out, without disturbing the columns of the listed tables.
        /// </summary>
        [Theory]
        // The type filter excludes "orders", but GetColumns still returns its columns.
        [InlineData("VIEW", true, "recent(id,name)")]
        // An empty type filter matches no tables at all.
        [InlineData("", true, "")]
        // "orders" was created between the GetTables and GetColumns requests.
        [InlineData(null, false, "recent(id,name)")]
        // Everything is listed.
        [InlineData(null, true, "orders(id,total);recent(id,name)")]
        public async Task GetObjects_AllDepth_IgnoresColumnsOfUnlistedTables(string? tableType, bool ordersExists, string expected)
        {
            using var scenario = HiveMockServer.Create();
            scenario.Stub.OnGetCatalogs = _ =>
                MockResult.Builder().String("TABLE_CAT", "main").Build();
            scenario.Stub.OnGetSchemas = _ =>
                MockResult.Builder()
                    .String("TABLE_SCHEM", "public")
                    .String("TABLE_CATALOG", "main")
                    .Build();
            scenario.Stub.OnGetTables = req =>
            {
                (string Name, string Type)[] tables = new[] { (Name: "orders", Type: "TABLE"), (Name: "recent", Type: "VIEW") }
                    .Where(t => ordersExists || t.Name != "orders")
                    .Where(t => req.TableTypes == null || req.TableTypes.Count == 0 || req.TableTypes.Contains(t.Type))
                    .ToArray();
                return MockResult.Builder()
                    .String("TABLE_CAT", tables.Select(_ => "main").ToArray())
                    .String("TABLE_SCHEM", tables.Select(_ => "public").ToArray())
                    .String("TABLE_NAME", tables.Select(t => t.Name).ToArray())
                    .String("TABLE_TYPE", tables.Select(t => t.Type).ToArray())
                    .String("REMARKS", tables.Select(_ => "").ToArray())
                    .Build();
            };
            scenario.Stub.OnGetColumns = _ =>
                MockResult.Builder()
                    .String("TABLE_CAT", "main", "main", "main", "main")
                    .String("TABLE_SCHEM", "public", "public", "public", "public")
                    .String("TABLE_NAME", "orders", "recent", "orders", "recent")
                    .String("COLUMN_NAME", "id", "id", "total", "name")
                    .Int("DATA_TYPE", (int)TestServerColumnTypes.Bigint, (int)TestServerColumnTypes.Bigint, (int)TestServerColumnTypes.Bigint, (int)TestServerColumnTypes.Varchar)
                    .String("TYPE_NAME", "BIGINT", "BIGINT", "BIGINT", "STRING")
                    .Int("COLUMN_SIZE", 19, 19, 19, 255)
                    .Tinyint("BUFFER_LENGTH", 8, 8, 8, 1)
                    .Int("DECIMAL_DIGITS", 0, 0, 0, 0)
                    .Int("NUM_PREC_RADIX", 10, 10, 10, 0)
                    .Int("NULLABLE", 1, 1, 1, 1)
                    .String("REMARKS", "", "", "", "")
                    .String("COLUMN_DEF", "", "", "", "")
                    .Int("SQL_DATA_TYPE", 0, 0, 0, 0)
                    .Int("SQL_DATETIME_SUB", 0, 0, 0, 0)
                    .Int("CHAR_OCTET_LENGTH", 0, 0, 0, 255)
                    .Int("ORDINAL_POSITION", 1, 1, 2, 2)
                    .String("IS_NULLABLE", "YES", "YES", "YES", "YES")
                    .String("SCOPE_CATALOG", "", "", "", "")
                    .String("SCOPE_SCHEMA", "", "", "", "")
                    .String("SCOPE_TABLE", "", "", "", "")
                    .Smallint("SOURCE_DATA_TYPE", 0, 0, 0, 0)
                    .String("IS_AUTO_INCREMENT", "NO", "NO", "NO", "NO")
                    .Build();

            string[]? tableTypes = tableType switch { null => null, "" => System.Array.Empty<string>(), _ => new[] { tableType } };
            using IArrowArrayStream stream = scenario.Connection.GetObjects(
                depth: AdbcConnection.GetObjectsDepth.All,
                catalogPattern: null,
                dbSchemaPattern: null,
                tableNamePattern: null,
                tableTypes: tableTypes,
                columnNamePattern: null);
            using RecordBatch? batch = await stream.ReadNextRecordBatchAsync();
            Assert.NotNull(batch);

            var schemas = (StructArray)((ListArray)batch.Column(1)).GetSlicedValues(0);
            var tables = (StructArray)((ListArray)schemas.Fields[1]).GetSlicedValues(0);
            var tableNames = (StringArray)tables.Fields[0];
            var tableColumns = (ListArray)tables.Fields[2];
            string actual = string.Join(";", Enumerable.Range(0, tables.Length).Select(i =>
            {
                var columnNames = (StringArray)((StructArray)tableColumns.GetSlicedValues(i)).Fields[0];
                return $"{tableNames.GetString(i)}({string.Join(",", Enumerable.Range(0, columnNames.Length).Select(j => columnNames.GetString(j)))})";
            }));
            Assert.Equal(expected, actual);
        }

        // Local copy of the well-known java.sql.Types codes the driver uses to
        // map server column types — kept here (rather than reaching into the
        // internal HiveServer2Connection.ColumnTypeId enum) so this test class
        // stays public without pulling internal types into its public surface.
        private enum TestServerColumnTypes
        {
            Bigint = -5,
            Varchar = 12,
        }
    }
}
