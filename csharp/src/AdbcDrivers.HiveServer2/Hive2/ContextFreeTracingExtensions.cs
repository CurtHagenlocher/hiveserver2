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
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Apache.Arrow.Adbc.Tracing;

namespace AdbcDrivers.HiveServer2.Hive2
{
    /// <summary>
    /// Traces asynchronous work without resuming on the caller's context (see <see cref="ContextFree"/>).
    /// In ADBC 1.0.0, <c>TraceActivityAsync</c> does resume on it. Once the driver references a release
    /// that includes https://github.com/apache/arrow-adbc/pull/5154, that can be used directly instead.
    /// </summary>
    internal static class ContextFreeTracingExtensions
    {
        internal static Task TraceContextFreeAsync(this IActivityTracer tracer, Func<Activity?, Task> call, [CallerMemberName] string? activityName = null) =>
            ContextFree.RunAsync(() => tracer.Trace.TraceActivityAsync(call, activityName, tracer.TraceParent));

        internal static Task<T> TraceContextFreeAsync<T>(this IActivityTracer tracer, Func<Activity?, Task<T>> call, [CallerMemberName] string? activityName = null) =>
            ContextFree.RunAsync(() => tracer.Trace.TraceActivityAsync(call, activityName, tracer.TraceParent));
    }
}
