// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BuildXL.Processes
{
    /// <summary>
    /// Data-structure that identifies paths to certain files required to realize Detours monitoring
    /// </summary>
    public sealed class FileAccessSetup
    {
        /// <summary>
        /// Path to report file; use "#1234" format to denote a handle to an existing file
        /// </summary>
        public string ReportPath { get; set; }

        /// <summary>
        /// Path to X64 .dll that contains detours instrumentation code
        /// </summary>
        public string DllNameX64 { get; set; }

        /// <summary>
        /// Path to X86 .dll that contains detours instrumentation code
        /// </summary>
        public string DllNameX86 { get; set; }

        /// <summary>
        /// Path to ARM64 .dll that contains detours instrumentation code
        /// </summary>
        public string DllNameArm64 { get; set; } = string.Empty;
    }
}
