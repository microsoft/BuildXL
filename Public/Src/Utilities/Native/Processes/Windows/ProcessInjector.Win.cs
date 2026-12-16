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
using static BuildXL.Native.Processes.Windows.ProcessUtilitiesWin;

namespace BuildXL.Native.Processes.Windows
{
    /// <nodoc />
    public sealed class ProcessInjectorWin : IDetouredProcessInjector, IDisposable
    {
        [SuppressMessage("Microsoft.Reliability", "CA2006:UseSafeHandleToEncapsulateNativeResources")]
        private IntPtr m_injector;

        private readonly IDetouredProcessNativeMethods m_nativeMethods;

        /// <nodoc />
        public ProcessInjectorWin(
            Guid payloadGuid,
            SafeHandle remoteInjectorPipe,
            SafeHandle reportPipe,
            string dllX86,
            string dllX64,
            string dllArm64,
            ArraySegment<byte> payload)
            : this(DetouredProcessNativeMethods.WinDetours, payloadGuid, remoteInjectorPipe, reportPipe, dllX86, dllX64, dllArm64, payload)
        {
        }

        internal ProcessInjectorWin(
            SandboxKind sandboxKind,
            Guid payloadGuid,
            SafeHandle remoteInjectorPipe,
            SafeHandle reportPipe,
            string dllX86,
            string dllX64,
            string dllArm64,
            ArraySegment<byte> payload)
            : this(DetouredProcessNativeMethods.GetForSandboxKind(sandboxKind), payloadGuid, remoteInjectorPipe, reportPipe, dllX86, dllX64, dllArm64, payload)
        {
        }

        internal ProcessInjectorWin(
            IDetouredProcessNativeMethods nativeMethods,
            Guid payloadGuid,
            SafeHandle remoteInjectorPipe,
            SafeHandle reportPipe,
            string dllX86,
            string dllX64,
            string dllArm64,
            ArraySegment<byte> payload)
        {
            m_nativeMethods = nativeMethods ?? throw new ArgumentNullException(nameof(nativeMethods));
            var payloadPtr = IntPtr.Zero;
            var payloadHandle = default(GCHandle);
            var payloadSize = 0;
            if (payload.Array != null)
            {
                payloadHandle = GCHandle.Alloc(payload.Array, GCHandleType.Pinned);
                payloadPtr = payloadHandle.AddrOfPinnedObject();
                payloadPtr = IntPtr.Add(payloadPtr, payload.Offset);
                payloadSize = payload.Count;
            }

            try
            {
                Assert64Process();
                m_injector = m_nativeMethods.CreateInjector(
                    ref payloadGuid,
                    remoteInjectorPipe,
                    reportPipe,
                    dllX86,
                    dllX64,
                    dllArm64,
                    payloadSize,
                    payloadPtr);
            }
            finally
            {
                if (payloadHandle.IsAllocated)
                {
                    payloadHandle.Free();
                }
            }
        }

        /// <inheritdoc />
        public bool IsDisposed => m_injector == IntPtr.Zero;

        /// <inheritdoc />
        public IntPtr Injector() => m_injector;

        /// <inheritdoc />
        public uint Inject(uint processId, bool inheritedHandles)
        {
            Assert64Process();
            return m_nativeMethods.Inject(m_injector, processId, inheritedHandles);
        }

        /// <inheritdoc />
        CreateDetouredProcessStatus IDetouredProcessInjector.CreateDetouredProcess(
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
            out int errorCode)
        {
            Assert64Process();
            return m_nativeMethods.CreateDetouredProcess(
                lpcwCommandLine,
                dwCreationFlags,
                lpEnvironment,
                lpcwWorkingDirectory,
                hStdInput,
                hStdOutput,
                hStdError,
                hJob,
                m_injector,
                out phProcess,
                out phThread,
                out pdwProcessId,
                out errorCode);
        }

        /// <nodoc />
        public void Dispose()
        {
            InternalDispose();
            GC.SuppressFinalize(this);
        }

        private void InternalDispose()
        {
            // Dispose unmanaged resources
            if (!IsDisposed)
            {
                Assert64Process();
                m_nativeMethods.Destroy(m_injector);

                m_injector = IntPtr.Zero;
            }
        }

        /// <nodoc />
        ~ProcessInjectorWin()
        {
            InternalDispose();
        }
    }
}
