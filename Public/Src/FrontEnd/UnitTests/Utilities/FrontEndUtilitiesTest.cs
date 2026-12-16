// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BuildXL.FrontEnd.Sdk;
using BuildXL.FrontEnd.Utilities;
using BuildXL.Processes;
using BuildXL.ProcessPipExecutor;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using Test.BuildXL.Processes;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.FrontEnd.Utilities
{
    public class FrontEndUtilitiesTest : TemporaryStorageTestBase
    {
        protected BuildXLContext Context { get; } 
        protected FrontEndContext FrontEndContext { get; }
        protected IConfiguration Configuration { get; }
        protected PipEnvironment PipEnvironment { get; }

        public FrontEndUtilitiesTest(ITestOutputHelper output) : base(output)
        {
            Configuration = new ConfigurationImpl();
            Context = BuildXLContext.CreateInstanceForTesting();
            FrontEndContext = FrontEndContext.CreateInstanceForTesting(
                pathTable: Context.PathTable, symbolTable: Context.SymbolTable, qualifierTable: Context.QualifierTable, frontEndConfig: Configuration.FrontEnd, loggingContext: LoggingContext);
            PipEnvironment = new PipEnvironment(LoggingContext);
        }

        [FactIfSupported(requiresWindowsOrLinuxOperatingSystem: true)]
        public void RunSandboxedToolHasAllExpectedAccesses()
        {
            var input = GetFullPath("input");
            var inputPath = AbsolutePath.Create(Context.PathTable, input);
            File.WriteAllText(input, "some input");

            var output = GetFullPath("output");
            var outputPath = AbsolutePath.Create(Context.PathTable, output);

            var temporaryDirectoryPath = AbsolutePath.Create(Context.PathTable, TemporaryDirectory);
            var nonExistentPath = AbsolutePath.Create(Context.PathTable, GetFullPath("non-existent"));

            string toolArguments;

            // Let's test a read, an enumeration, a write and an absent probe
            if (OperatingSystemHelper.IsWindowsOS)
            {
                toolArguments = "/C \"type input & dir & copy input output & if exist non-existent echo hi\"";
            }
            else
            {
                toolArguments = "-c \"cat input; ls; cp input output; if [ -e non-existent ]; then echo hi; fi\"";
            }

            var toolDirectory = AbsolutePath.Create(Context.PathTable, CmdHelper.OsShellExe).GetParent(Context.PathTable);

            // Make sure we honor EBPF sandboxing settings from the main config.
            ((SandboxConfiguration)Configuration.Sandbox).EnableEBPFLinuxSandbox = UsingEBPFSandbox;
            if (Configuration.Sandbox.EnableEBPFLinuxSandbox)
            {
                EBPFDaemon.AssumeEBPFDaemonTaskRunningForTesting();
            }

            var result = FrontEndUtilities.RunSandboxedToolAsync(
               FrontEndContext,
               CmdHelper.OsShellExe,
               buildStorageDirectory: TemporaryDirectory,
               fileAccessManifest: FrontEndUtilities.GenerateToolFileAccessManifest(FrontEndContext, toolDirectory),
               arguments: toolArguments,
               workingDirectory: TemporaryDirectory,
               description: $"Test sandboxed tool",
               PipEnvironment.GetBaseEnvironmentVariables(),
               sandboxKind: SandboxKind.None,
               useEBPFLinuxSandbox: Configuration.Sandbox.EnableEBPFLinuxSandbox,
               ebpfRingBufferSizeMultiplier: Configuration.Sandbox.EBPFRingBufferSizeMultiplier).GetAwaiter().GetResult();

            XAssert.AreEqual(0, result.ExitCode);
            var allAccesses = result.AllUnexpectedFileAccesses.Union(result.ExplicitlyReportedFileAccesses);

            // type input
            XAssert.IsTrue(allAccesses.Any(a => a.RequestedAccess == RequestedAccess.Read && GetAbsolutePath(a) == inputPath));
            // dir
            XAssert.IsTrue(allAccesses.Any(a => a.RequestedAccess == RequestedAccess.Enumerate && GetAbsolutePath(a) == temporaryDirectoryPath));
            // copy input output
            XAssert.IsTrue(allAccesses.Any(a => a.RequestedAccess == RequestedAccess.Write && GetAbsolutePath(a) == outputPath));
            // if exist non-existent echo hi
            XAssert.IsTrue(allAccesses.Any(a => a.RequestedAccess == RequestedAccess.Probe && GetAbsolutePath(a) == nonExistentPath));
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task RunSandboxedToolUsesSelectedDetours()
        {
            string deploymentDirectory = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(typeof(FrontEndUtilitiesTest).Assembly));
            string toolDirectory = Path.Combine(deploymentDirectory, "x64");
            string executable = Path.Combine(toolDirectory, "DetoursTests.exe");
            XAssert.IsTrue(File.Exists(executable));

            foreach (SandboxKind sandboxKind in new[] { SandboxKind.None, SandboxKind.Default, SandboxKind.WinDetours2 })
            {
                string workingDirectory = GetFullPath(sandboxKind.ToString());
                Directory.CreateDirectory(workingDirectory);
                string output = Path.Combine(workingDirectory, "CreateFile");
                var outputPath = AbsolutePath.Create(Context.PathTable, output);
                XAssert.IsFalse(File.Exists(output));

                var manifest = FrontEndUtilities.GenerateToolFileAccessManifest(
                    FrontEndContext,
                    AbsolutePath.Create(Context.PathTable, toolDirectory));
                manifest.AddPath(outputPath, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowWrite | FileAccessPolicy.ReportAccess);

                var result = await FrontEndUtilities.RunSandboxedToolAsync(
                    FrontEndContext,
                    executable,
                    buildStorageDirectory: workingDirectory,
                    fileAccessManifest: manifest,
                    arguments: "CallCreateSelfForWrite",
                    workingDirectory: workingDirectory,
                    description: "Test selected Detours tool",
                    PipEnvironment.GetBaseEnvironmentVariables(),
                    sandboxKind: sandboxKind);

                XAssert.AreEqual(0, result.ExitCode);
                string payloadName = sandboxKind == SandboxKind.WinDetours2 ? "DetoursServices2.dll" : "DetoursServices.dll";
                string expectedPayloadPath = Path.Combine(toolDirectory, payloadName);
                string standardOutput = await result.StandardOutput.ReadValueAsync();
                XAssert.IsTrue(
                    standardOutput.IndexOf($"Detours payload: {expectedPayloadPath}{Environment.NewLine}", StringComparison.OrdinalIgnoreCase) >= 0,
                    $"Expected loaded payload '{expectedPayloadPath}'. Actual stdout: {standardOutput}");
                XAssert.IsTrue(result.Processes.Any(p => string.Equals(p.Path, executable, StringComparison.OrdinalIgnoreCase)));
                XAssert.IsTrue(File.Exists(output));
                var allAccesses = result.AllUnexpectedFileAccesses.Union(result.ExplicitlyReportedFileAccesses);
                XAssert.IsTrue(allAccesses.Any(a =>
                    a.RequestedAccess == RequestedAccess.Write
                    && a.Status == FileAccessStatus.Allowed
                    && GetAbsolutePath(a) == outputPath));
            }
        }

        private AbsolutePath GetAbsolutePath(ReportedFileAccess access) => AbsolutePath.Create(Context.PathTable, access.GetPath(Context.PathTable));
    }
}
