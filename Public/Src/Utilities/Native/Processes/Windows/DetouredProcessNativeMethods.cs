// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if !FEATURE_SAFE_PROCESS_HANDLE
using SafeProcessHandle = BuildXL.Interop.Windows.SafeProcessHandle;
#endif
using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using BuildXL.Utilities.Core;
using Microsoft.Win32.SafeHandles;

namespace BuildXL.Native.Processes.Windows
{
    /// <summary>
    /// Fixed native bindings for Windows Detours injector implementations.
    /// </summary>
    internal static class DetouredProcessNativeMethods
    {
        internal static readonly IDetouredProcessNativeMethods WinDetours = new WinDetoursNativeMethods();
        internal static readonly IDetouredProcessNativeMethods WinDetours2 = new WinDetours2NativeMethods();

        /// <summary>Selects the V2 bridge only for WinDetours2; other kinds use the legacy bindings.</summary>
        internal static IDetouredProcessNativeMethods GetForSandboxKind(SandboxKind sandboxKind)
        {
            return sandboxKind == SandboxKind.WinDetours2 ? WinDetours2 : WinDetours;
        }

        /// <summary>Binds injector operations to the legacy BuildXLNatives DLL.</summary>
        private sealed class WinDetoursNativeMethods : IDetouredProcessNativeMethods
        {
            /// <inheritdoc />
            public IntPtr CreateInjector(
                ref Guid payloadGuid,
                SafeHandle remoteInjectorPipe,
                SafeHandle reportPipe,
                string dllX86,
                string dllX64,
                string dllArm64,
                int payloadSize,
                IntPtr payload)
            {
                return DetouredProcessInjector_CreateWithArchitecturePaths64(
                    ref payloadGuid,
                    remoteInjectorPipe,
                    reportPipe,
                    dllX86,
                    dllX64,
                    dllArm64,
                    payloadSize,
                    payload);
            }

            /// <inheritdoc />
            public uint Inject(IntPtr injector, uint processId, bool inheritedHandles)
            {
                return DetouredProcessInjector_Inject64(injector, processId, inheritedHandles);
            }

            /// <inheritdoc />
            public CreateDetouredProcessStatus CreateDetouredProcess(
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
                out int errorCode)
            {
                var status = ExternCreateDetouredProcess(
                    lpcwCommandLine,
                    dwCreationFlags,
                    lpEnvironment,
                    lpcwWorkingDirectory,
                    hStdInput,
                    hStdOutput,
                    hStdError,
                    hJob,
                    injector,
                    out phProcess,
                    out phThread,
                    out pdwProcessId);

                errorCode = status == CreateDetouredProcessStatus.Succeeded ? 0 : Marshal.GetLastWin32Error();
                return status;
            }

            /// <inheritdoc />
            public void Destroy(IntPtr injector)
            {
                DetouredProcessInjector_Destroy64(injector);
            }

            /// <inheritdoc />
            public bool ApplyDriveMappings(PathMapping[] mappings)
            {
                return ExternRemapDevices(mappings.Length, mappings);
            }

            [SuppressMessage("Microsoft.Globalization", "CA2101:SpecifyMarshalingForPInvokeStringArguments")]
            [DllImport(ExternDll.BuildXLNatives64, EntryPoint = "DetouredProcessInjector_CreateWithArchitecturePaths", SetLastError = true)]
            private static extern IntPtr DetouredProcessInjector_CreateWithArchitecturePaths64(
                ref Guid payloadGuid,
                SafeHandle remoteInterjectorPipe,
                SafeHandle reportPipe,
                [MarshalAs(UnmanagedType.LPStr)]
                string dllX86,
                [MarshalAs(UnmanagedType.LPStr)]
                string dllX64,
                [MarshalAs(UnmanagedType.LPStr)]
                string dllArm64,
                [MarshalAs(UnmanagedType.U4)]
                int payloadSize,
                IntPtr payload);

            [DllImport(ExternDll.BuildXLNatives64, EntryPoint = "DetouredProcessInjector_Destroy", SetLastError = true)]
            private static extern void DetouredProcessInjector_Destroy64(IntPtr injector);

            [DllImport(ExternDll.BuildXLNatives64, EntryPoint = "DetouredProcessInjector_Inject", CharSet = CharSet.Ansi, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.U4)]
            private static extern uint DetouredProcessInjector_Inject64(
                IntPtr injector,
                [MarshalAs(UnmanagedType.U4)]
                uint processId,
                [MarshalAs(UnmanagedType.Bool)]
                bool inheritedHandles);

            [DllImport(ExternDll.BuildXLNatives64, EntryPoint = "CreateDetouredProcess", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
            [return: MarshalAs(UnmanagedType.I4)]
            private static extern CreateDetouredProcessStatus ExternCreateDetouredProcess(
                [MarshalAs(UnmanagedType.LPWStr)] string lpcwCommandLine,
                int dwCreationFlags,
                IntPtr lpEnvironment,
                [MarshalAs(UnmanagedType.LPWStr)] string lpcwWorkingDirectory,
                SafeHandle hStdInput,
                SafeHandle hStdOutput,
                SafeHandle hStdError,
                SafeHandle hJob,
                IntPtr injector,
                out SafeProcessHandle phProcess,
                out SafeThreadHandle phThread,
                out int pdwProcessId);

            [DllImport(ExternDll.BuildXLNatives64, EntryPoint = "RemapDevices", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool ExternRemapDevices(
                int mapCount,
                [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)]
                PathMapping[] mappings);
        }

        /// <summary>Binds injector operations to the pinned public Detours BuildXLNatives2 DLL.</summary>
        private sealed class WinDetours2NativeMethods : IDetouredProcessNativeMethods
        {
            /// <inheritdoc />
            public IntPtr CreateInjector(
                ref Guid payloadGuid,
                SafeHandle remoteInjectorPipe,
                SafeHandle reportPipe,
                string dllX86,
                string dllX64,
                string dllArm64,
                int payloadSize,
                IntPtr payload)
            {
                return DetouredProcessInjector_CreateWithArchitecturePaths64(
                    ref payloadGuid,
                    remoteInjectorPipe,
                    reportPipe,
                    dllX86,
                    dllX64,
                    dllArm64,
                    payloadSize,
                    payload);
            }

            /// <inheritdoc />
            public uint Inject(IntPtr injector, uint processId, bool inheritedHandles)
            {
                return DetouredProcessInjector_Inject64(injector, processId, inheritedHandles);
            }

            /// <inheritdoc />
            public CreateDetouredProcessStatus CreateDetouredProcess(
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
                out int errorCode)
            {
                var status = ExternCreateDetouredProcess(
                    lpcwCommandLine,
                    dwCreationFlags,
                    lpEnvironment,
                    lpcwWorkingDirectory,
                    hStdInput,
                    hStdOutput,
                    hStdError,
                    hJob,
                    injector,
                    out phProcess,
                    out phThread,
                    out pdwProcessId);

                errorCode = status == CreateDetouredProcessStatus.Succeeded ? 0 : Marshal.GetLastWin32Error();
                return status;
            }

            /// <inheritdoc />
            public void Destroy(IntPtr injector)
            {
                DetouredProcessInjector_Destroy64(injector);
            }

            /// <inheritdoc />
            public bool ApplyDriveMappings(PathMapping[] mappings)
            {
                return ExternRemapDevices(mappings.Length, mappings);
            }

            [SuppressMessage("Microsoft.Globalization", "CA2101:SpecifyMarshalingForPInvokeStringArguments")]
            [DllImport(ExternDll.BuildXLNatives64V2, EntryPoint = "DetouredProcessInjector_CreateWithArchitecturePaths", SetLastError = true)]
            private static extern IntPtr DetouredProcessInjector_CreateWithArchitecturePaths64(
                ref Guid payloadGuid,
                SafeHandle remoteInterjectorPipe,
                SafeHandle reportPipe,
                [MarshalAs(UnmanagedType.LPStr)]
                string dllX86,
                [MarshalAs(UnmanagedType.LPStr)]
                string dllX64,
                [MarshalAs(UnmanagedType.LPStr)]
                string dllArm64,
                [MarshalAs(UnmanagedType.U4)]
                int payloadSize,
                IntPtr payload);

            [DllImport(ExternDll.BuildXLNatives64V2, EntryPoint = "DetouredProcessInjector_Destroy", SetLastError = true)]
            private static extern void DetouredProcessInjector_Destroy64(IntPtr injector);

            [DllImport(ExternDll.BuildXLNatives64V2, EntryPoint = "DetouredProcessInjector_Inject", CharSet = CharSet.Ansi, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.U4)]
            private static extern uint DetouredProcessInjector_Inject64(
                IntPtr injector,
                [MarshalAs(UnmanagedType.U4)]
                uint processId,
                [MarshalAs(UnmanagedType.Bool)]
                bool inheritedHandles);

            [DllImport(ExternDll.BuildXLNatives64V2, EntryPoint = "CreateDetouredProcess", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
            [return: MarshalAs(UnmanagedType.I4)]
            private static extern CreateDetouredProcessStatus ExternCreateDetouredProcess(
                [MarshalAs(UnmanagedType.LPWStr)] string lpcwCommandLine,
                int dwCreationFlags,
                IntPtr lpEnvironment,
                [MarshalAs(UnmanagedType.LPWStr)] string lpcwWorkingDirectory,
                SafeHandle hStdInput,
                SafeHandle hStdOutput,
                SafeHandle hStdError,
                SafeHandle hJob,
                IntPtr injector,
                out SafeProcessHandle phProcess,
                out SafeThreadHandle phThread,
                out int pdwProcessId);

            [DllImport(ExternDll.BuildXLNatives64V2, EntryPoint = "RemapDevices", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool ExternRemapDevices(
                int mapCount,
                [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)]
                PathMapping[] mappings);
        }
    }
}
