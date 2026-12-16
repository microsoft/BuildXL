// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if TEST_PLATFORM_X64
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using BuildXL.Native.IO;
using BuildXL.Native.IO.Windows;
using BuildXL.Native.Processes;
using BuildXL.Native.Processes.Windows;
using BuildXL.Pips.Graph;
using BuildXL.Processes;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Processes.Detours
{
    /// <summary>Exercises native-host fingerprint identity and real WinDetours2 ARM64 policy/plugin behavior before child main.</summary>
    public sealed class Arm64DetoursTest : SandboxedProcessTestBase
    {
        /// <inheritdoc />
        public Arm64DetoursTest(ITestOutputHelper output)
            : base(output)
        {
        }

        [DllImport(ExternDll.Kernel32, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        /// <summary>Checks the V2 fingerprint salt records the physical Windows ISA even when the test runner is emulated.</summary>
        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public void WinDetours2PipSaltUsesNativeWindowsMachine()
        {
            ushort nativeMachine;
            try
            {
                XAssert.IsTrue(IsWow64Process2(ProcessUtilities.GetCurrentProcess(), out _, out nativeMachine));
            }
            catch (EntryPointNotFoundException)
            {
                Assert.Skip("Windows does not export IsWow64Process2.");
                return;
            }

            var configuration = new ConfigurationImpl();
            ((UnsafeSandboxConfiguration)configuration.Sandbox.UnsafeSandboxConfiguration).SandboxKind = SandboxKind.WinDetours2;

            var salts = new ExtraFingerprintSalts(configuration, null, null, null);
            Assert.Equal((Machine)nativeMachine, salts.HostCpuArchitecture switch
            {
                HostCpuArchitecture.X86 => Machine.I386,
                HostCpuArchitecture.X64 => Machine.Amd64,
                HostCpuArchitecture.Arm64 => Machine.Arm64,
                _ => Machine.Unknown,
            });
        }

        /// <summary>Checks an ARM64 child rejects either configured substitution-plugin path before its initialization probe executes.</summary>
        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Arm64PayloadRejectsSubstitutionDecisionPluginBeforeMain(bool useX86PluginPath, bool shimAllProcesses)
        {
            RequireWindows11Arm64Host();

            string deployment = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(typeof(Arm64DetoursTest).Assembly));
            string executable = Path.Combine(deployment, "ARM64", "Arm64DetoursTest.exe");
            string payload = Path.Combine(deployment, ExternDll.DetoursServicesArm64V2);
            string shim = Path.Combine(deployment, "TestSubstituteProcessExecutionShim.exe");
            string plugin = Path.Combine(deployment, "SubstitutePlugin", useX86PluginPath ? "x86" : "x64", "SubstituteProcessExecutionPlugin.dll");
            XAssert.IsTrue(File.Exists(executable), "The native ARM64 initialization fixture must be deployed.");
            XAssert.IsTrue(File.Exists(payload), "The real pinned-public ARM64 payload must be deployed.");
            XAssert.IsTrue(File.Exists(shim), "The substitution shim must be deployed.");
            XAssert.IsTrue(File.Exists(plugin), "The selected decision plugin must be deployed.");

            string input = Path.Combine(TemporaryDirectory, "plugin-input.txt");
            string outputFile = Path.Combine(TemporaryDirectory, "plugin-output.txt");
            byte[] expectedOutput = Encoding.ASCII.GetBytes("ARM64 pre-main output");
            await FileUtilities.WriteAllTextAsync(input, "readable before main", Encoding.UTF8);
            var environment = BuildParameters.GetFactory().PopulateFromEnvironment().ToDictionary()
                .ToDictionary(variable => variable.Key, variable => variable.Value);
            environment["BUILDXL_ARM64_PROBE_INPUT"] = input;
            environment["BUILDXL_ARM64_PROBE_OUTPUT"] = outputFile;

            SandboxedProcessInfo createInfo(bool configurePlugin)
            {
                var info = new SandboxedProcessInfo(
                    Context.PathTable,
                    this,
                    executable,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext)
                {
                    SandboxKind = SandboxKind.WinDetours2,
                    Arguments = "allow-read",
                    WorkingDirectory = TemporaryDirectory,
                    PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                    PipSemiStableHash = 0x1234,
                    Timeout = TimeSpan.FromSeconds(30),
                    EnvironmentVariables = BuildParameters.GetFactory().PopulateFromDictionary(environment),
                };
                info.FileAccessManifest.FailUnexpectedFileAccesses = true;
                info.FileAccessManifest.ReportFileAccesses = true;
                info.FileAccessManifest.LogProcessData = true;
                info.FileAccessManifest.AddScope(
                    AbsolutePath.Invalid,
                    mask: FileAccessPolicy.MaskNothing,
                    values: FileAccessPolicy.AllowAll);
                info.FileAccessManifest.SubstituteProcessExecutionInfo = new SubstituteProcessExecutionInfo(
                    AbsolutePath.Create(Context.PathTable, shim),
                    shimAllProcesses: shimAllProcesses,
                    processMatches: Array.Empty<ShimProcessMatch>())
                {
                    SubstituteProcessExecutionPluginDll32Path = configurePlugin && useX86PluginPath
                        ? AbsolutePath.Create(Context.PathTable, plugin)
                        : AbsolutePath.Invalid,
                    SubstituteProcessExecutionPluginDll64Path = configurePlugin && !useX86PluginPath
                        ? AbsolutePath.Create(Context.PathTable, plugin)
                        : AbsolutePath.Invalid,
                };
                return info;
            }

            SandboxedProcessResult control = await RunProcess(createInfo(configurePlugin: false));
            string controlOutput = await control.StandardOutput.ReadValueAsync();
            string controlError = await control.StandardError.ReadValueAsync();
            XAssert.IsFalse(control.Killed, controlOutput);
            XAssert.AreEqual(0, control.ExitCode, $"{controlOutput}{Environment.NewLine}{controlError}{Environment.NewLine}{control.DiagnosticMessage}");
            XAssert.Contains(controlOutput, "child-machine=AA64", "payload-machine=AA64", "child-chpe=0", "payload-chpe=0", "ordinal-one=1", "before-main=1", "read-error=0", "write-before-main=1", "write-error=0");
            XAssert.IsTrue(controlOutput.IndexOf("payload-path=" + payload, StringComparison.OrdinalIgnoreCase) >= 0, controlOutput);
            Assert.Equal(expectedOutput, await ReadFixtureBytesAsync(outputFile));
            ReportedProcess controlProcess = Assert.Single(control.Processes.Where(
                process => string.Equals(process.Path, executable, StringComparison.OrdinalIgnoreCase)));
            Assert.NotEqual(ExitCodes.UninitializedProcessExitCode, controlProcess.ExitCode);
            File.Delete(outputFile);
            XAssert.IsFalse(File.Exists(outputFile), "The control output must not satisfy the rejected run.");

            SandboxedProcessResult result = await RunProcess(createInfo(configurePlugin: true));
            string output = await result.StandardOutput.ReadValueAsync();
            string error = await result.StandardError.ReadValueAsync();
            XAssert.IsFalse(result.Killed, output);
            XAssert.AreEqual(
                unchecked((int)NtStatusCode.StatusDllInitFailed),
                result.ExitCode,
                $"{output}{Environment.NewLine}{error}{Environment.NewLine}{result.DiagnosticMessage}");
            XAssert.ContainsNot(output, "child-machine=");
            XAssert.IsFalse(File.Exists(outputFile), "Rejected plugin configuration must prevent the ARM64 initializer from writing.");
        }

        /// <summary>Checks the deployed ARM64 payload observes allowed/denied reads and requested writes during child CRT initialization.</summary>
        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task Arm64PayloadEnforcesPolicyBeforeMain(bool allowRead, bool writeOutput)
        {
            RequireWindows11Arm64Host();

            string deployment = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(typeof(Arm64DetoursTest).Assembly));
            string executable = Path.Combine(deployment, "ARM64", "Arm64DetoursTest.exe");
            string payload = Path.Combine(deployment, ExternDll.DetoursServicesArm64V2);
            XAssert.IsTrue(File.Exists(executable), "The native ARM64 initialization fixture must be deployed.");
            XAssert.IsTrue(File.Exists(payload), "The real pinned-public ARM64 payload must be deployed.");

            string input = Path.Combine(TemporaryDirectory, "pre-main-input.txt");
            string outputFile = Path.Combine(TemporaryDirectory, "pre-main-output.txt");
            byte[] expectedOutput = Encoding.ASCII.GetBytes("ARM64 pre-main output");
            await FileUtilities.WriteAllTextAsync(input, "readable without the manifest", Encoding.UTF8);
            var environment = BuildParameters.GetFactory().PopulateFromEnvironment().ToDictionary()
                .ToDictionary(variable => variable.Key, variable => variable.Value);
            environment["BUILDXL_ARM64_PROBE_INPUT"] = input;
            environment.Remove("BUILDXL_ARM64_PROBE_OUTPUT");
            if (writeOutput)
            {
                environment["BUILDXL_ARM64_PROBE_OUTPUT"] = outputFile;
            }

            SandboxedProcessInfo createInfo(SandboxKind sandboxKind)
            {
                var info = new SandboxedProcessInfo(
                    Context.PathTable,
                    this,
                    executable,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext)
                {
                    SandboxKind = sandboxKind,
                    Arguments = allowRead ? "allow-read" : string.Empty,
                    WorkingDirectory = TemporaryDirectory,
                    PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                    PipSemiStableHash = 0x1234,
                    Timeout = TimeSpan.FromSeconds(30),
                    EnvironmentVariables = BuildParameters.GetFactory().PopulateFromDictionary(environment),
                };
                info.FileAccessManifest.FailUnexpectedFileAccesses = true;
                info.FileAccessManifest.ReportFileAccesses = true;
                info.FileAccessManifest.LogProcessData = true;
                info.FileAccessManifest.AddScope(
                    AbsolutePath.Invalid,
                    mask: FileAccessPolicy.MaskNothing,
                    values: FileAccessPolicy.AllowAll);
                info.FileAccessManifest.AddPath(
                    AbsolutePath.Create(Context.PathTable, input),
                    mask: FileAccessPolicy.MaskAll,
                    values: (allowRead ? FileAccessPolicy.AllowRead : FileAccessPolicy.Deny) | FileAccessPolicy.ReportAccess);
                if (writeOutput)
                {
                    info.FileAccessManifest.AddPath(
                        AbsolutePath.Create(Context.PathTable, outputFile),
                        mask: FileAccessPolicy.MaskAll,
                        values: FileAccessPolicy.AllowWrite | FileAccessPolicy.ReportAccess);
                }

                return info;
            }

            using (ISandboxedProcess control = await StartProcessAsync(createInfo(SandboxKind.None), forceSandboxing: false))
            {
                SandboxedProcessResult controlResult = await control.GetResultAsync();
                string controlOutput = await controlResult.StandardOutput.ReadValueAsync();
                XAssert.IsFalse(controlResult.Killed, controlOutput);
                XAssert.AreEqual(126, controlResult.ExitCode, controlOutput);
                XAssert.Contains(controlOutput, "child-machine=AA64", "payload-machine=0000", "before-main=1", "read-error=0");
                if (writeOutput)
                {
                    XAssert.IsTrue(File.Exists(outputFile), "The ARM64 initializer must create the permitted output.");
                    Assert.Equal(expectedOutput, await ReadFixtureBytesAsync(outputFile));
                    XAssert.Contains(controlOutput, "write-before-main=1", "write-error=0");
                    File.Delete(outputFile);
                    XAssert.IsFalse(File.Exists(outputFile), "The control output must not satisfy the monitored write.");
                }
            }

            SandboxedProcessResult result = await RunProcess(createInfo(SandboxKind.WinDetours2));
            string output = await result.StandardOutput.ReadValueAsync();
            string error = await result.StandardError.ReadValueAsync();
            uint expectedReadError = allowRead ? 0u : 5u;
            XAssert.IsFalse(result.Killed, output);
            XAssert.AreEqual(0, result.ExitCode, $"{output}{Environment.NewLine}{error}{Environment.NewLine}{result.DiagnosticMessage}");
            XAssert.Contains(output, "child-machine=AA64", "payload-machine=AA64", "child-chpe=0", "payload-chpe=0", "ordinal-one=1", "before-main=1", "read-error=" + expectedReadError);
            XAssert.IsTrue(output.IndexOf("payload-path=" + payload, StringComparison.OrdinalIgnoreCase) >= 0, output);

            ReportedProcess child = Assert.Single(result.Processes.Where(
                process => string.Equals(process.Path, executable, StringComparison.OrdinalIgnoreCase)));
            IEnumerable<ReportedFileAccess> accesses = allowRead
                ? result.ExplicitlyReportedFileAccesses
                : result.AllUnexpectedFileAccesses;
            ReportedFileAccess read = Assert.Single(accesses.Where(
                access => string.Equals(access.GetPath(Context.PathTable), input, StringComparison.OrdinalIgnoreCase)
                    && access.Operation == ReportedFileOperation.CreateFile
                    && access.RequestedAccess == RequestedAccess.Read));
            XAssert.AreEqual(allowRead ? FileAccessStatus.Allowed : FileAccessStatus.Denied, read.Status);
            XAssert.AreEqual(expectedReadError, read.Error);
            XAssert.AreEqual(child.ProcessId, read.Process.ProcessId);
            if (writeOutput)
            {
                XAssert.Contains(output, "write-before-main=1", "write-error=0");
                Assert.Equal(expectedOutput, await ReadFixtureBytesAsync(outputFile));
                ReportedFileAccess write = Assert.Single(result.ExplicitlyReportedFileAccesses.Where(
                    access => string.Equals(access.GetPath(Context.PathTable), outputFile, StringComparison.OrdinalIgnoreCase)
                        && access.Operation == ReportedFileOperation.CreateFile
                        && access.RequestedAccess == RequestedAccess.Write));
                XAssert.AreEqual(FileAccessStatus.Allowed, write.Status);
                XAssert.AreEqual(0u, write.Error);
                XAssert.AreEqual(child.ProcessId, write.Process.ProcessId);
            }
        }

        private static async Task<byte[]> ReadFixtureBytesAsync(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var bytes = new MemoryStream())
            {
                await stream.CopyToAsync(bytes);
                return bytes.ToArray();
            }
        }

        /// <summary>
        /// Whether the native machine is ARM64 on Windows build 22000 or later, using IsWow64Process2 independently of the test process ISA.
        /// </summary>
        /// <returns>False below build 22000 or on a non-ARM64 machine.</returns>
        /// <exception cref="Win32Exception">IsWow64Process2 fails.</exception>
        internal static bool IsPhysicalArm64Host()
        {
            if (Environment.OSVersion.Version.Build < 22000)
            {
                return false;
            }

            if (!IsWow64Process2(ProcessUtilities.GetCurrentProcess(), out _, out ushort nativeMachine))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "IsWow64Process2");
            }

            return nativeMachine == 0xAA64;
        }

        /// <summary>Skips unless the native host is ARM64 on Windows build 22000 or later; asserts that the test process itself is X64.</summary>
        internal static void RequireWindows11Arm64Host()
        {
            if (!IsPhysicalArm64Host())
            {
                Assert.Skip("Requires a physical Windows 11 ARM64 host.");
            }

            XAssert.AreEqual(Architecture.X64, RuntimeInformation.ProcessArchitecture);
        }
    }
}
#endif
