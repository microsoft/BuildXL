// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using BuildXL.Native.IO;
using BuildXL.Native.IO.Unix;
using BuildXL.Pips;
using BuildXL.Pips.Operations;
using BuildXL.Processes;
using BuildXL.Utilities;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;
using BuildXL.Interop.Linux;
using BuildXL.Interop.Unix;

namespace Test.BuildXL.Processes
{
    /// <summary>
    /// Runs native tests for the Linux Sandbox
    /// </summary>
    [TestClassIfSupported(requiresLinuxBasedOperatingSystem: true)]
    public sealed class LinuxSandboxProcessTests : LinuxSandboxProcessTestsBase
    {
        public LinuxSandboxProcessTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CallTestAnonymousFile(bool failUnexpectedFileAccesses)
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                var process = CreateTestProcess(
                    Context.PathTable,
                    tempFiles,
                    GetNativeTestName(MethodBase.GetCurrentMethod().Name),
                    inputFiles: ReadOnlyArray<FileArtifact>.Empty,
                    inputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                    outputFiles: ReadOnlyArray<FileArtifactWithAttributes>.Empty,
                    outputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                    untrackedScopes: ReadOnlyArray<AbsolutePath>.Empty);

                var processInfo = ToProcessInfo(process);
                processInfo.FileAccessManifest.ReportFileAccesses = true;
                processInfo.FileAccessManifest.MonitorChildProcesses = true;
                processInfo.FileAccessManifest.FailUnexpectedFileAccesses = failUnexpectedFileAccesses;

                var result = RunProcess(processInfo).Result;

                XAssert.AreEqual(result.ExitCode, 0, $"{Environment.NewLine}Standard Output: '{result.StandardOutput.ReadValueAsync().Result}'{Environment.NewLine}Standard Error: '{result.StandardError.ReadValueAsync().Result}'");

                XAssert.IsFalse(
                    result.FileAccesses.Select(f => f.ManifestPath.ToString(Context.PathTable)).Contains("/memfd:testFile (deleted)"),
                    $"Anonymous file reported by sandbox, file accesses:{Environment.NewLine}{string.Join(Environment.NewLine, result.FileAccesses.Select(f => f.ManifestPath.ToString(Context.PathTable)).ToArray())}");
            }
        }

        [FactIfSupported(requiresSymlinkPermission: true)]
        public void FullPathResolutionOnReports()
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var link = tempFiles.GetDirectory("symlinkDir", skipCreate: true);
            var real = tempFiles.GetDirectory("realDir");
            var createSymlink = FileUtilities.TryCreateSymbolicLink(link, real, isTargetFile: false);
            if (!createSymlink.Succeeded)
            {
                XAssert.IsTrue(false, createSymlink.Failure.Describe());
            }

            // The test calls readlink(symlinkDir/nonExistingFile.txt): we should get a report on the path
            // with the resolved intermediate symlink, and no reports on the symlink'd path.
            RunNativeTest("FullPathResolutionOnReports", workingDirectory: tempFiles);
            if (!UsingEBPFSandbox)
            {
                AssertLogContains(GetRegex("readlink", "realDir/nonExistingFile.txt"));
                AssertLogNotContains(GetRegex("readlink", "symlinkDir/nonExistingFile.txt"));
            }
            else
            {
                // With EBPF we get a read on the intermediate symlink
                AssertLogContains(GetAccessReportRegex(ReportedFileOperation.ReadFile, "symlinkDir"));
                // And a non-existent probe on the symlinked path
                AssertLogContains(GetAccessReportRegex(ReportedFileOperation.Probe, "symlinkDir/nonExistingFile.txt"));
            }
        }

        [TheoryIfSupported(requiresSymlinkPermission: true)]
        [InlineData(false)]
        [InlineData(true)]
        public void ReadlinkReportDoesNotResolveFinalComponent(bool useDirectoryFd)
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var dir = tempFiles.GetDirectory("realDir");
            var file = tempFiles.GetFileName(dir, "file.txt");
            var link = tempFiles.GetFileName(dir, "symlink.txt");

            File.WriteAllText(file, "chelivery");
            XAssert.IsTrue(File.Exists(file));

            var createSymlink = FileUtilities.TryCreateSymbolicLink(link, file, isTargetFile: true);
            if (!createSymlink.Succeeded)
            {
                XAssert.IsTrue(false, createSymlink.Failure.Describe());
            }

            // Both syscall variants should report the link itself, not its target.
            var testName = useDirectoryFd ? "ReadlinkAtReportDoesNotResolveFinalComponent" : "ReadlinkReportDoesNotResolveFinalComponent";
            RunNativeTest(testName, workingDirectory: tempFiles);
            if (UsingEBPFSandbox)
            {
                AssertLogContains(GetAccessReportRegex(ReportedFileOperation.Readlink, link));
                AssertLogNotContains(GetAccessReportRegex(ReportedFileOperation.Readlink, file));
                AssertLogNotContains(GetAccessReportRegex(ReportedFileOperation.Probe, file));
            }
            else
            {
                var syscall = useDirectoryFd ? "readlinkat" : "readlink";
                AssertLogContains(GetRegex(syscall, link));
                AssertLogNotContains(GetRegex(syscall, file));
            }
        }

        [FactIfSupported(requiresSymlinkPermission: true)]
        public void FileDescriptorAccessesFullyResolvesPath()
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var link = tempFiles.GetDirectory("symlinkDir", skipCreate: true);
            var real = tempFiles.GetDirectory("realDir");
            var realFile = tempFiles.GetFileName(real, "file.txt");

            File.WriteAllText(realFile, "chelivery");
            XAssert.IsTrue(File.Exists(realFile));

            var createSymlink = FileUtilities.TryCreateSymbolicLink(link, real, isTargetFile: false);
            if (!createSymlink.Succeeded)
            {
                XAssert.IsTrue(false, createSymlink.Failure.Describe());
            }

            var fileLink = tempFiles.GetFileName(real, "symlink.txt");
            createSymlink = FileUtilities.TryCreateSymbolicLink(fileLink, realFile, isTargetFile: true);
            if (!createSymlink.Succeeded)
            {
                XAssert.IsTrue(false, createSymlink.Failure.Describe());
            }

            RunNativeTest("FileDescriptorAccessesFullyResolvesPath", workingDirectory: tempFiles);

            // The native side does:
            // fd = open(symlinkDir/symlink.txt);
            // __fxstat(fd)
            // For the __fxstat report, we should associate the file descriptor to the real path, with the symlinks resolved
            AssertLogContains(GetAccessReportRegex(ReportedFileOperation.Probe, realFile));

            // At some point (namely, on open) we also should get reports for the intermediate symlinks that got us to the file
            if (UsingEBPFSandbox)
            {
                AssertLogContains(GetAccessReportRegex(ReportedFileOperation.ReadFile, link));
                AssertLogContains(GetAccessReportRegex(ReportedFileOperation.ReadFile, fileLink));
            }
            else
            {
                if (Ipc.IsGLibC234OrGreater)
                {
                    AssertLogContains(GetRegex("fstat", realFile));
                }
                else
                {
                    AssertLogContains(GetRegex("__fxstat", realFile));
                }
                AssertLogContains(GetRegex("_readlink", link));
                AssertLogContains(GetRegex("_readlink", fileLink));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ExecReportsCorrectExecutableAndArguments(bool succeeds)
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var testName = "ExecReportsCorrectExecutableAndArguments" + (succeeds ? "Success" : "Failed");

            var result = RunNativeTest(testName, workingDirectory: tempFiles, reportProcessArgs: true);
            var accesses = string.Join("\n", result.result.Processes.Select(p => $"{p.ProcessId}, {p.Path}, {string.Join(" ", p.ProcessArgs)}"));

            var expectedExe = TestProcessExe;
            if (succeeds)
            {
                // Process reports use the resolved executable path. Ubuntu 26's /bin/echo targets
                // Rust coreutils rather than /usr/bin/echo, so derive the expectation from the host.
                XAssert.IsTrue(
                    FileUtilities.TryGetFinalPathNameByPath("/bin/echo", out expectedExe, out var nativeErrorCode),
                    $"Failed to resolve /bin/echo: native error {nativeErrorCode}");
            }

            var exepectedArgs = succeeds ? "/bin/echo hello world" : $"{TestProcessExe} -t ExecReportsCorrectExecutableAndArgumentsFailed";

            var process = result.result.Processes.FirstOrDefault(p => p.Path == expectedExe);

            if (process == null)
            {
                XAssert.IsTrue(false, $"Expected {expectedExe}, got {result.result.Processes[0].Path} with accesses: \n{accesses}");
            }

            // TODO: [pgunasekara] args are not checked in the ReportedProcess object for now. We do report args properly, however our logic to update the ReportedProcess object is not correct.
            // XAssert.IsTrue(result.result.Processes[0].ProcessArgs ==  exepectedArgs, $"Expected \"{exepectedArgs}\", got {string.Join(" ", result.result.Processes[0].ProcessArgs)}");
        }

        [Fact]
        public void OpenAtHandlesInvalidFd()
        {
            // This is ptrace specific
            if (!UsingEBPFSandbox)
            {
                RunNativeTest("OpenAtHandlesInvalidFd", unconditionallyEnableLinuxPTraceSandbox: true);
                AssertLogContains(caseSensitive: false, "failed to read or read invalid dirfd ('-1') for syscall 'openat' with path ''");
            }
        }

        [Fact]
        public void LongPathsEmitWarning()
        {
            // We don't support indicating truncated paths on EBPF yet
            if (!UsingEBPFSandbox)
            {
                RunNativeTest("AccessLongPath");
                AssertWarningEventLogged(global::BuildXL.Processes.Tracing.LogEventId.PathTooLongIsIgnored);
            }
        }

        /// <summary>
        /// This test is expected to fail with EINVAL because readlink does not support reading links on directories.
        /// This is validating a bug we have in the sandbox where a readlink on a directory is treated as an enumeration of the directory.
        /// TODO: work item 2300351
        /// </summary>
        [Fact]
        public void ReadLinkOnDirectoryIsRead()
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var directoryToRead = tempFiles.GetDirectory("readlinkDirectory");
            var fileUnderReadlinkDirectory = tempFiles.GetFileName(directoryToRead, "file.txt");

            File.WriteAllText(fileUnderReadlinkDirectory, "file under readlink directory.");

            var process = CreateTestProcess(
                Context.PathTable,
                tempFiles,
                "ReadLinkOnDirectoryIsRead",
                inputFiles: ReadOnlyArray<FileArtifact>.Empty,
                inputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                outputFiles: ReadOnlyArray<FileArtifactWithAttributes>.Empty,
                outputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                untrackedScopes: ReadOnlyArray<AbsolutePath>.Empty,
                wrapInBash: false);

            var processInfo = ToProcessInfo(process, workingDirectory: tempFiles.RootDirectory);
            processInfo.FileAccessManifest.ReportFileAccesses = true;
            processInfo.FileAccessManifest.MonitorChildProcesses = true;
            processInfo.FileAccessManifest.FailUnexpectedFileAccesses = false;
            processInfo.FileAccessManifest.EnableLinuxSandboxLogging = true;
            processInfo.FileAccessManifest.ReportProcessArgs = true;
            processInfo.FileAccessManifest.AddScope(AbsolutePath.Create(Context.PathTable, tempFiles.RootDirectory), FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);

            var result = RunProcess(processInfo).Result;

        string message = $"Test terminated with exit code {result.ExitCode} when it was expected to terminate with EINVAL ({(int)IO.Errno.EINVAL}).{Environment.NewLine}stdout: {result.StandardOutput.ReadValueAsync().Result}{Environment.NewLine}stderr: {result.StandardError.ReadValueAsync().Result}";
            XAssert.IsTrue(result.ExitCode == (int)IO.Errno.EINVAL, message);

            Assert.True(result.FileAccesses.Where(access => access.RequestedAccess == RequestedAccess.Read && access.ManifestPath.ToString(Context.PathTable) == directoryToRead).Any(),
                @$"Expected to find a Read access on the root directory {directoryToRead} but did not.{Environment.NewLine}
File accesses:{Environment.NewLine}
{string.Join(Environment.NewLine, result.FileAccesses.Select(f => $"Path: {f.ManifestPath.ToString(Context.PathTable)}, Requested Access: {f.RequestedAccess}"))}"
            );
        }

        /// <summary>
        /// mkdir on an existing directory where directory creation is not allowed must be reported as a probe rather than a write,
        /// even when unexpected file accesses are not being blocked. Otherwise it surfaces as a false DX0500 write violation.
        /// </summary>
        [Fact]
        public void MkdirOnExistingDirectoryIsReportedAsProbe()
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var existingDirectory = tempFiles.GetDirectory("existingDirectory");

            var process = CreateTestProcess(
                Context.PathTable,
                tempFiles,
                "MkdirOnExistingDirectory",
                inputFiles: ReadOnlyArray<FileArtifact>.Empty,
                inputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                outputFiles: ReadOnlyArray<FileArtifactWithAttributes>.Empty,
                outputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                untrackedScopes: ReadOnlyArray<AbsolutePath>.Empty);

            var processInfo = ToProcessInfo(process, workingDirectory: tempFiles.RootDirectory);
            processInfo.FileAccessManifest.ReportFileAccesses = true;
            processInfo.FileAccessManifest.MonitorChildProcesses = true;
            processInfo.FileAccessManifest.FailUnexpectedFileAccesses = false;
            processInfo.FileAccessManifest.EnforceAccessPoliciesOnDirectoryCreation = false;
            // Reads are allowed under the temp root, but directory creation is not.
            processInfo.FileAccessManifest.AddScope(
                AbsolutePath.Create(Context.PathTable, tempFiles.RootDirectory),
                FileAccessPolicy.MaskAll,
                FileAccessPolicy.AllowRead | FileAccessPolicy.AllowReadIfNonexistent | FileAccessPolicy.ReportAccess);

            var result = RunProcess(processInfo).Result;

            XAssert.AreEqual(0, result.ExitCode, $"stdout: {result.StandardOutput.ReadValueAsync().Result}{Environment.NewLine}stderr: {result.StandardError.ReadValueAsync().Result}");

            var accessesOnDirectory = result.FileAccesses
                .Where(access => access.ManifestPath.ToString(Context.PathTable) == existingDirectory)
                .ToList();
            var renderedAccesses = string.Join(Environment.NewLine, accessesOnDirectory.Select(f => $"Operation: {f.Operation}, Requested Access: {f.RequestedAccess}, Status: {f.Status}"));

            // EBPF does not report failed mkdir calls, so the probe is only expected from the interpose/ptrace sandboxes.
            if (!UsingEBPFSandbox)
            {
                XAssert.IsTrue(accessesOnDirectory.Any(access => access.RequestedAccess == RequestedAccess.Probe), $"Expected a probe on {existingDirectory}. Accesses:{Environment.NewLine}{renderedAccesses}");
            }

            XAssert.IsFalse(accessesOnDirectory.Any(access => access.RequestedAccess.HasFlag(RequestedAccess.Write)), $"Unexpected write on {existingDirectory}. Accesses:{Environment.NewLine}{renderedAccesses}");
            XAssert.IsFalse(accessesOnDirectory.Any(access => access.Status == FileAccessStatus.Denied), $"Unexpected denied access on {existingDirectory}. Accesses:{Environment.NewLine}{renderedAccesses}");
        }

        /// <summary>
        /// Complements <see cref="MkdirOnExistingDirectoryIsReportedAsProbe"/>: a successful mkdir of a new directory where directory
        /// creation is not allowed (and not enforced) is also reported as a probe rather than an unexpected write, even when unexpected
        /// file accesses are not being blocked. This matches the behavior when blocking is on.
        /// </summary>
        [Fact]
        public void MkdirOnNewDirectoryIsReportedAsProbe()
        {
            var tempFiles = new TempFileStorage(canGetFileNames: true);
            var newDirectory = Path.Combine(tempFiles.RootDirectory, "newDirectory");

            var process = CreateTestProcess(
                Context.PathTable,
                tempFiles,
                "MkdirOnNewDirectory",
                inputFiles: ReadOnlyArray<FileArtifact>.Empty,
                inputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                outputFiles: ReadOnlyArray<FileArtifactWithAttributes>.Empty,
                outputDirectories: ReadOnlyArray<DirectoryArtifact>.Empty,
                untrackedScopes: ReadOnlyArray<AbsolutePath>.Empty);

            var processInfo = ToProcessInfo(process, workingDirectory: tempFiles.RootDirectory);
            processInfo.FileAccessManifest.ReportFileAccesses = true;
            processInfo.FileAccessManifest.MonitorChildProcesses = true;
            processInfo.FileAccessManifest.FailUnexpectedFileAccesses = false;
            processInfo.FileAccessManifest.EnforceAccessPoliciesOnDirectoryCreation = false;
            // Reads are allowed under the temp root, but directory creation is not.
            processInfo.FileAccessManifest.AddScope(
                AbsolutePath.Create(Context.PathTable, tempFiles.RootDirectory),
                FileAccessPolicy.MaskAll,
                FileAccessPolicy.AllowRead | FileAccessPolicy.AllowReadIfNonexistent | FileAccessPolicy.ReportAccess);

            var result = RunProcess(processInfo).Result;

            XAssert.AreEqual(0, result.ExitCode, $"stdout: {result.StandardOutput.ReadValueAsync().Result}{Environment.NewLine}stderr: {result.StandardError.ReadValueAsync().Result}");

            var accessesOnDirectory = result.FileAccesses
                .Where(access => access.ManifestPath.ToString(Context.PathTable) == newDirectory)
                .ToList();
            var renderedAccesses = string.Join(Environment.NewLine, accessesOnDirectory.Select(f => $"Operation: {f.Operation}, Requested Access: {f.RequestedAccess}, Status: {f.Status}"));

            XAssert.IsTrue(
                accessesOnDirectory.Any(access => access.Operation == ReportedFileOperation.CreateDirectory && access.RequestedAccess == RequestedAccess.Probe),
                $"Expected the directory creation on {newDirectory} to be reported as a probe. Accesses:{Environment.NewLine}{renderedAccesses}");
            XAssert.IsFalse(
                result.AllUnexpectedFileAccesses.Any(access => access.ManifestPath.ToString(Context.PathTable) == newDirectory && access.RequestedAccess.HasFlag(RequestedAccess.Write)),
                $"Unexpected write on {newDirectory}. Accesses:{Environment.NewLine}{renderedAccesses}");
        }
    }
}
