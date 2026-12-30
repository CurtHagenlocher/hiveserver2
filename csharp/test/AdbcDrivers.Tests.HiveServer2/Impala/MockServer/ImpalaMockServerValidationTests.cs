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
using AdbcDrivers.HiveServer2.Hive2;
using AdbcDrivers.HiveServer2.Impala;
using Apache.Arrow.Adbc;
using Xunit;

namespace AdbcDrivers.Tests.HiveServer2.Impala.MockServer
{
    /// <summary>
    /// Drives ValidateConnection / ValidateAuthentication / ValidateOptions
    /// branches on ImpalaHttpConnection + ImpalaStandardConnection.
    /// </summary>
    [Trait("Category", "MockServer")]
    public class ImpalaMockServerValidationTests
    {
        private static void OpenAndConnect(AdbcDriver driver, IReadOnlyDictionary<string, string> props)
        {
            using var database = driver.Open(props);
            using var connection = database.Connect(props);
        }

        private static Dictionary<string, string> HttpParams(string authType)
        {
            return new Dictionary<string, string>
            {
                { ImpalaParameters.Type, ImpalaServerTypeConstants.Http },
                { ImpalaParameters.AuthType, authType },
                { AdbcOptions.Uri, "http://127.0.0.1:1/" },
            };
        }

        [Fact]
        public void Http_UnknownAuthType_Throws()
        {
            using var driver = new ImpalaDriver();
            Assert.Throws<ArgumentOutOfRangeException>(
                () => OpenAndConnect(driver, HttpParams("nonsense")));
        }

        [Fact]
        public void Http_Basic_MissingPassword_Throws()
        {
            using var driver = new ImpalaDriver();
            var props = HttpParams(ImpalaAuthTypeConstants.Basic);
            props[AdbcOptions.Username] = "u";
            Assert.Throws<ArgumentException>(() => OpenAndConnect(driver, props));
        }

        [Fact]
        public void Http_UsernameOnly_MissingUsername_Throws()
        {
            using var driver = new ImpalaDriver();
            Assert.Throws<ArgumentException>(
                () => OpenAndConnect(driver, HttpParams(ImpalaAuthTypeConstants.UsernameOnly)));
        }

        [Fact]
        public void Standard_UnknownAuthType_Throws()
        {
            using var driver = new ImpalaDriver();
            var props = new Dictionary<string, string>
            {
                { ImpalaParameters.Type, ImpalaServerTypeConstants.Standard },
                { ImpalaParameters.AuthType, "nonsense" },
                { ImpalaParameters.HostName, "127.0.0.1" },
                { ImpalaParameters.Port, "65535" },
                { StandardTlsOptions.IsTlsEnabled, "false" },
            };
            Assert.Throws<ArgumentOutOfRangeException>(() => OpenAndConnect(driver, props));
        }

        [Fact]
        public void Standard_Basic_MissingPassword_Throws()
        {
            using var driver = new ImpalaDriver();
            var props = new Dictionary<string, string>
            {
                { ImpalaParameters.Type, ImpalaServerTypeConstants.Standard },
                { ImpalaParameters.AuthType, ImpalaAuthTypeConstants.Basic },
                { ImpalaParameters.HostName, "127.0.0.1" },
                { ImpalaParameters.Port, "65535" },
                { StandardTlsOptions.IsTlsEnabled, "false" },
                { AdbcOptions.Username, "u" },
            };
            Assert.Throws<ArgumentException>(() => OpenAndConnect(driver, props));
        }

        // The names are spelled out because they are what users put in their configuration.
        [Theory]
        [InlineData(ImpalaServerTypeConstants.Http, null, null, 30000)]
        [InlineData(ImpalaServerTypeConstants.Http, "1234", null, 1234)]
        [InlineData(ImpalaServerTypeConstants.Http, null, "5678", 5678)]
        [InlineData(ImpalaServerTypeConstants.Http, "1234", "5678", 1234)]
        [InlineData(ImpalaServerTypeConstants.Standard, null, null, 30000)]
        [InlineData(ImpalaServerTypeConstants.Standard, "1234", null, 1234)]
        [InlineData(ImpalaServerTypeConstants.Standard, null, "5678", 5678)]
        [InlineData(ImpalaServerTypeConstants.Standard, "1234", "5678", 1234)]
        public void ConnectTimeout_AcceptsCurrentAndLegacyNames(string type, string? current, string? legacy, int expected)
        {
            using ImpalaConnection connection = ImpalaConnectionFactory.NewConnection(ConnectTimeoutParams(type, current, legacy));
            Assert.Equal(expected, connection.ConnectTimeoutMilliseconds);
        }

        [Theory]
        [InlineData(ImpalaServerTypeConstants.Http, "-5", null, "adbc.impala.connect_timeout_ms")]
        [InlineData(ImpalaServerTypeConstants.Http, null, "soon", "adbc.spark.connect_timeout_ms")]
        [InlineData(ImpalaServerTypeConstants.Standard, "-5", null, "adbc.impala.connect_timeout_ms")]
        [InlineData(ImpalaServerTypeConstants.Standard, null, "soon", "adbc.spark.connect_timeout_ms")]
        public void ConnectTimeout_Invalid_ThrowsWithNameInUse(string type, string? current, string? legacy, string expectedName)
        {
            var ex = Assert.Throws<ArgumentOutOfRangeException>(
                () => ImpalaConnectionFactory.NewConnection(ConnectTimeoutParams(type, current, legacy)));
            Assert.Equal(expectedName, ex.ParamName);
        }

        private static Dictionary<string, string> ConnectTimeoutParams(string type, string? current, string? legacy)
        {
            var props = new Dictionary<string, string>
            {
                { ImpalaParameters.Type, type },
                { ImpalaParameters.AuthType, ImpalaAuthTypeConstants.None },
                { ImpalaParameters.HostName, "127.0.0.1" },
                { ImpalaParameters.Port, "21050" },
            };
            if (current != null) props["adbc.impala.connect_timeout_ms"] = current;
            if (legacy != null) props["adbc.spark.connect_timeout_ms"] = legacy;
            return props;
        }
    }
}
