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

namespace AdbcDrivers.HiveServer2
{
    /// <summary>
    /// Runs asynchronous work so that nothing in it resumes on the caller's
    /// <see cref="SynchronizationContext"/> or <see cref="TaskScheduler"/>. Blocking on work that does
    /// so deadlocks when the caller is, for example, a UI thread. Using <c>ConfigureAwait(false)</c> in
    /// the driver isn't enough, because the Thrift library and the code it generates don't use it.
    /// </summary>
    internal static class ContextFree
    {
        /// <summary>Runs the work and blocks until it completes.</summary>
        public static T Run<T>(Func<Task<T>> work) => RunAsync(work).GetAwaiter().GetResult();

        /// <summary>Runs the work and blocks until it completes.</summary>
        public static void Run(Func<Task> work) => RunAsync(work).GetAwaiter().GetResult();

        /// <summary>Starts the work, on a thread-pool thread if the caller has a context to avoid.</summary>
        public static Task<T> RunAsync<T>(Func<Task<T>> work) => HasContext ? Task.Run(work) : work();

        /// <inheritdoc cref="RunAsync{T}(Func{Task{T}})"/>
        public static Task RunAsync(Func<Task> work) => HasContext ? Task.Run(work) : work();

        private static bool HasContext =>
            SynchronizationContext.Current != null || TaskScheduler.Current != TaskScheduler.Default;
    }
}
