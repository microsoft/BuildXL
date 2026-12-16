// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if !FEATURE_SAFE_PROCESS_HANDLE
using SafeProcessHandle = BuildXL.Interop.Windows.SafeProcessHandle;
#endif
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BuildXL.Native.Processes.Windows
{
    /// <summary>
    /// Native operations belonging to one Windows Detours injector implementation.
    /// </summary>
    internal interface IDetouredProcessNativeMethods
    {
        /// <summary>
        /// Creates an injector with architecture-specific payload paths and pipe/payload inputs; Destroy releases the returned native pointer.
        /// </summary>
        IntPtr CreateInjector(
            ref Guid payloadGuid,
            SafeHandle remoteInjectorPipe,
            SafeHandle reportPipe,
            string dllX86,
            string dllX64,
            string dllArm64,
            int payloadSize,
            IntPtr payload);

        /// <summary>
        /// Injects the process identified by processId through this bridge, returning a Win32 error code.
        /// </summary>
        uint Inject(IntPtr injector, uint processId, bool inheritedHandles);

        /// <summary>
        /// Creates a monitored root process with the selected injector; returns status, handles, process ID and the captured Win32 error.
        /// </summary>
        CreateDetouredProcessStatus CreateDetouredProcess(
            string lpcwCommandLine,
            int dwCreationFlags,
            IntPtr lpEnvironment,
            string lpcwWorkingDirectory,
            SafeHandle hStdInput,
            SafeHandle hStdOutput,
            SafeHandle hStdError,
            SafeHandle hJob,
            IntPtr injector,
            out SafeProcessHandle phProcess,
            out SafeThreadHandle phThread,
            out int pdwProcessId,
            out int errorCode);

        /// <summary>Releases the native injector created by this implementation.</summary>
        void Destroy(IntPtr injector);

        /// <summary>
        /// Builds this implementation's device map and retains it for its injector. Only the BuildXL fork also applies it to the current process.
        /// </summary>
        bool ApplyDriveMappings(PathMapping[] mappings);
    }
}
