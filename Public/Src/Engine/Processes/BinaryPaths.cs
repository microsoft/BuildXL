// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Reflection;
using BuildXL.Native.Processes.Windows;
using BuildXL.Utilities.Core;

#nullable enable

namespace BuildXL.Processes
{
    /// <summary>
    /// Collections of binary paths used by the process detouring infrastructure.
    /// </summary>
    public sealed class BinaryPaths
    {
        private static readonly Lazy<BinaryPaths> s_winDetoursPaths = new(() => new BinaryPaths(SandboxKind.WinDetours));
        private static readonly Lazy<BinaryPaths> s_winDetours2Paths = new(() => new BinaryPaths(SandboxKind.WinDetours2));

        /// <summary>
        /// Full path to the native bridge for the selected Windows Detours implementation.
        /// </summary>
        public readonly string NativeBridgePath;

        /// <summary>
        /// The name of the detours services X64-bit DLL.
        /// </summary>
        public readonly string DllNameX64;

        /// <summary>
        /// The name of the detours services X86-bit DLL.
        /// </summary>
        public readonly string DllNameX86;

        /// <summary>
        /// The name of the detours services ARM64 DLL, or an empty string for the fork implementation.
        /// </summary>
        public readonly string DllNameArm64;

        /// <summary>
        /// Directory containing the X64-bit DLL.
        /// </summary>
        public readonly string DllDirectoryX64;

        /// <summary>
        /// Directory containing the X86-bit DLL.
        /// </summary>
        public readonly string DllDirectoryX86;

        /// <summary>
        /// Directory containing the ARM64 DLL, or an empty string for the fork implementation.
        /// </summary>
        public readonly string DllDirectoryArm64;

        /// <summary>
        /// Resolves the binary paths for the selected Windows Detours implementation.
        /// </summary>
        public BinaryPaths(SandboxKind sandboxKind)
        {
            string directory = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(typeof(BinaryPaths).GetTypeInfo().Assembly)) ?? string.Empty;
            bool useDetours2 = sandboxKind == SandboxKind.WinDetours2;
            SandboxKind selectedKind = useDetours2 ? SandboxKind.WinDetours2 : SandboxKind.WinDetours;
            DetoursKind = selectedKind;

            NativeBridgePath = Path.Combine(directory, useDetours2 ? ExternDll.BuildXLNatives64V2 : ExternDll.BuildXLNatives64);
            DllNameX86 = Path.Combine(directory, useDetours2 ? ExternDll.DetoursServices32V2 : ExternDll.DetoursServices32);
            DllNameX64 = Path.Combine(directory, useDetours2 ? ExternDll.DetoursServices64V2 : ExternDll.DetoursServices64);
            DllNameArm64 = useDetours2
                ? Path.Combine(directory, ExternDll.DetoursServicesArm64V2)
                : string.Empty;

            VerifyFileExists(DllNameX86, selectedKind);
            VerifyFileExists(DllNameX64, selectedKind);
            if (useDetours2)
            {
                VerifyFileExists(DllNameArm64, selectedKind);
            }

            VerifyFileExists(NativeBridgePath, selectedKind);

            DllDirectoryX86 = Path.GetDirectoryName(DllNameX86) ?? string.Empty;
            DllDirectoryX64 = Path.GetDirectoryName(DllNameX64) ?? string.Empty;
            DllDirectoryArm64 = GetOptionalDirectory(DllNameArm64);
        }

        internal SandboxKind DetoursKind { get; }

        internal static BinaryPaths GetForSandboxKind(SandboxKind sandboxKind)
        {
            return sandboxKind == SandboxKind.WinDetours2 ? s_winDetours2Paths.Value : s_winDetoursPaths.Value;
        }

        private static string GetOptionalDirectory(string fileName)
        {
            return string.IsNullOrEmpty(fileName)
                ? string.Empty
                : Path.GetDirectoryName(fileName) ?? string.Empty;
        }

        private static void VerifyFileExists(string fileName, SandboxKind sandboxKind)
        {
            if (!File.Exists(fileName))
            {
                throw new BuildXLException($"Cannot find file '{fileName}' for the {sandboxKind} Windows Detours implementation. Did you build all configurations?", rootCause: ExceptionRootCause.MissingRuntimeDependency);
            }
        }
    }
}
