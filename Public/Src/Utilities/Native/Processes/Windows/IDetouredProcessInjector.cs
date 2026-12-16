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
    /// Creates a root process through the native implementation that owns the injector.
    /// </summary>
    internal interface IDetouredProcessInjector : IProcessInjector
    {
        /// <summary>
        /// Starts a root process with this injector's native bridge; returns the creation status and Win32 error with process/thread handles.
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
            out SafeProcessHandle phProcess,
            out SafeThreadHandle phThread,
            out int pdwProcessId,
            out int errorCode);
    }
}
