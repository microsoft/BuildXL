// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BuildXL.Native.Processes;
using BuildXL.Processes;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Processes.Detours
{
    /// <summary>
    /// Applying a root mapping permanently replaces the test host's device map, so this class runs in its own parallel group, apart from <see cref="RootMapDeviceMapTest"/>.
    /// </summary>
    [Trait("Category", "RootMapSeedingTest")]
    [TestClassIfSupported(requiresWindowsBasedOperatingSystem: true)]
    public sealed class RootMapSeedingTest : SandboxedProcessTestBase
    {
        /// <inheritdoc />
        public RootMapSeedingTest(ITestOutputHelper output)
            : base(output)
        {
        }

        /// <summary>Checks both bridges seed chained mapping targets from the original rather than the intermediate device map.</summary>
        [Fact]
        public async Task BothBridgesResolveTargetsThroughOriginalDeviceMap()
        {
#if !TEST_PLATFORM_X64
            Assert.Skip("The x64 test assembly covers the engine mapping.");
#endif
#if !MICROSOFT_INTERNAL
            Assert.Skip("Device mapping is available only in internal builds.");
#endif
            string deployment = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(typeof(RootMapSeedingTest).Assembly));
            string target = Path.Combine(TemporaryDirectory, "seeded");
            Directory.CreateDirectory(Path.Combine(target, "chained"));
            char targetDrive = RootMapDeviceMapTest.FindFreeDriveLetter();
            char chainedDrive = RootMapDeviceMapTest.FindFreeDriveLetter(targetDrive);
            string chainedTarget = targetDrive + @":\chained";
            string chainedRoot = chainedDrive + @":\";

            // The chained target is on a drive that only this call maps, so only an intermediate map resolves it.
            var mappings = new List<PathMapping>
            {
                new PathMapping(chainedDrive, chainedTarget),
                new PathMapping(targetDrive, target),
            };
            mappings.AddRange(RootMapDeviceMapTest.PreserveHostRoots(deployment, TemporaryDirectory));

            ProcessUtilities.ApplyDriveMappings(mappings.ToArray(), SandboxKind.WinDetours2);

            // The fork map replaces the engine's map and seeds Default descendants; WinDetours2 descendants receive the pinned-public map.
            XAssert.IsTrue(Directory.Exists(chainedTarget), "The engine map must contain the directly mapped drive.");
            XAssert.IsFalse(Directory.Exists(chainedRoot), "The engine must resolve the chained target through the original device map, where its drive is unmapped.");
            foreach (SandboxKind sandboxKind in new[] { SandboxKind.WinDetours2, SandboxKind.Default })
            {
                XAssert.AreEqual(
                    0,
                    await ProbeMappedDrivesAsync(sandboxKind, chainedTarget, chainedRoot),
                    $"A {sandboxKind} descendant must resolve like the engine: 1 means it sees the chained drive, and 2 means it lacks the directly mapped drive.");
            }
        }

        private async Task<int> ProbeMappedDrivesAsync(SandboxKind sandboxKind, string mappedDirectory, string chainedRoot)
        {
            var info = new SandboxedProcessInfo(
                Context.PathTable,
                this,
                CmdHelper.CmdX64,
                disableConHostSharing: false,
                loggingContext: LoggingContext)
            {
                SandboxKind = sandboxKind,
                Arguments = $@"/d /c if not exist {mappedDirectory}\ (exit 2) else if exist {chainedRoot} (exit 1) else (exit 0)",
                WorkingDirectory = TemporaryDirectory,
                PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                PipSemiStableHash = 0x1234,
                Timeout = TimeSpan.FromMinutes(1),
                EnvironmentVariables = BuildParameters.GetFactory().PopulateFromEnvironment(),
            };
            info.FileAccessManifest.AddScope(
                AbsolutePath.Invalid,
                mask: FileAccessPolicy.MaskNothing,
                values: FileAccessPolicy.AllowAll);

            SandboxedProcessResult result = await RunProcess(info);
            XAssert.IsFalse(result.Killed, $"{sandboxKind}: {result.DiagnosticMessage}");
            return result.ExitCode;
        }
    }
}
