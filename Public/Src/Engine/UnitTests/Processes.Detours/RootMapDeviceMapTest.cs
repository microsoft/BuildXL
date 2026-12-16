// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BuildXL.Native.IO;
using BuildXL.Native.IO.Windows;
using BuildXL.Native.Processes;
using BuildXL.Processes;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Processes.Detours
{
    /// <summary>
    /// Applying a root mapping permanently changes the test host's device map, so these tests run in their own parallel group.
    /// </summary>
    [Trait("Category", "RootMapDeviceMapTest")]
    [TestClassIfSupported(requiresWindowsBasedOperatingSystem: true)]
    public sealed class RootMapDeviceMapTest : SandboxedProcessTestBase
    {
        private const string ChildCommand = "CallDetouredCreateFileWWrite";
        private const string ChildOutput = "CreateFile";

        /// <inheritdoc />
        public RootMapDeviceMapTest(ITestOutputHelper output)
            : base(output)
        {
        }

        /// <summary>Checks mapped x86 descendants delegate injection to the server, with unmapped-directory controls.</summary>
        [Fact]
        public async Task WowCreatorRoutesMappedChildThroughInjectionServer()
        {
#if !TEST_PLATFORM_X64
            Assert.Skip("The x64 test assembly covers the x86 fixture.");
#endif
#if !MICROSOFT_INTERNAL
            Assert.Skip("Device mapping is available only in internal builds.");
#endif
            string deployment = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(typeof(RootMapDeviceMapTest).Assembly));
            string executable = Path.Combine(deployment, "x86", "DetoursTests.exe");
            XAssert.IsTrue(File.Exists(executable), "The x86 Detours test fixture must be deployed.");

            string target = Path.Combine(TemporaryDirectory, "mapped");
            Directory.CreateDirectory(target);
            char drive = FindFreeDriveLetter();
            string mappedRoot = drive + @":\";

            XAssert.IsFalse(await NeedsRemoteInjectionAsync(SandboxKind.Default, executable, target, target));
            XAssert.IsFalse(await NeedsRemoteInjectionAsync(SandboxKind.WinDetours2, executable, target, target));

            // The replacement device map drops logon-session drives such as the RunInSubst root.
            var mappings = new List<PathMapping> { new PathMapping(drive, target) };
            mappings.AddRange(PreserveHostRoots(deployment, TemporaryDirectory));

            // The managed result is not an oracle; the fork row below is the positive control.
            ProcessUtilities.ApplyDriveMappings(mappings.ToArray(), SandboxKind.WinDetours2);

            XAssert.IsTrue(await NeedsRemoteInjectionAsync(SandboxKind.Default, executable, mappedRoot, target));
            XAssert.IsTrue(await NeedsRemoteInjectionAsync(SandboxKind.WinDetours2, executable, mappedRoot, target));
        }

        private async Task<bool> NeedsRemoteInjectionAsync(SandboxKind sandboxKind, string executable, string workingDirectory, string target)
        {
            string output = Path.Combine(target, ChildOutput);
            XAssert.IsFalse(File.Exists(output), "A previous row must not satisfy this row's write.");

            var info = new SandboxedProcessInfo(
                Context.PathTable,
                this,
                executable,
                disableConHostSharing: false,
                loggingContext: LoggingContext)
            {
                SandboxKind = sandboxKind,
                Arguments = "CallCreateSelfForWrite",
                WorkingDirectory = workingDirectory,
                PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                PipSemiStableHash = 0x1234,
                Timeout = TimeSpan.FromMinutes(1),
                EnvironmentVariables = BuildParameters.GetFactory().PopulateFromEnvironment(),
            };
            info.FileAccessManifest.ReportFileAccesses = true;
            info.FileAccessManifest.LogProcessDetouringStatus = true;
            info.FileAccessManifest.AddScope(
                AbsolutePath.Invalid,
                mask: FileAccessPolicy.MaskNothing,
                values: FileAccessPolicy.AllowAll);

            SandboxedProcessResult result = await RunProcess(info);
            string message = $"{sandboxKind} in '{workingDirectory}': {result.DiagnosticMessage}";
            XAssert.IsFalse(result.Killed, message);
            XAssert.AreEqual(0, result.ExitCode, message);
            XAssert.IsTrue(File.Exists(output), $"The x86 child must write through '{workingDirectory}'. {message}");
            File.Delete(output);

            ProcessDetouringStatusData child = Assert.Single(result.DetouringStatuses.Where(
                status => status.ReportStatus == (uint)ProcessDetouringStatus.Done
                    && status.NeedsInjection
                    && status.IsCurrentWow64Process
                    && status.StartCommandLine.Contains(ChildCommand)));
            return child.NeedsRemoteInjection;
        }

        /// <summary>
        /// Maps each logon-session root among <paramref name="hostPaths"/> to its physical path, because an applied device map drops those drives.
        /// </summary>
        internal static IEnumerable<PathMapping> PreserveHostRoots(params string[] hostPaths)
        {
            foreach (string root in hostPaths.Select(Path.GetPathRoot).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string physicalRoot = GetPhysicalPath(root);
                if (!string.Equals(physicalRoot, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    yield return new PathMapping(root[0], physicalRoot);
                }
            }
        }

        private static string GetPhysicalPath(string path)
        {
            XAssert.IsTrue(
                FileUtilities.TryGetFinalPathNameByPath(path, out string finalPath, out int nativeErrorCode),
                $"Cannot resolve '{path}': {nativeErrorCode}");
            return (finalPath.StartsWith(FileSystemWin.LongPathPrefix, StringComparison.Ordinal) ? finalPath.Substring(FileSystemWin.LongPathPrefix.Length) : finalPath).TrimEnd('\\');
        }

        internal static char FindFreeDriveLetter(params char[] reserved)
        {
            var usedDrives = new HashSet<char>(Environment.GetLogicalDrives().Select(root => char.ToUpperInvariant(root[0])).Concat(reserved));
            for (char drive = 'Z'; drive >= 'D'; drive--)
            {
                if (!usedDrives.Contains(drive))
                {
                    return drive;
                }
            }

            throw new InvalidOperationException("No free drive letter is available for the root mapping.");
        }
    }
}
