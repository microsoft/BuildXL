// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Collections.Generic;
using BuildXL.Processes;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;
using BuildXL.Processes.Tracing;
using BuildXL.Utilities;
using BuildXL.Utilities.Core.Tasks;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BuildXL.Native.IO;
using Test.BuildXL.Executables.TestProcess;

#nullable enable

namespace Test.BuildXL.Processes
{
    [TestClassIfSupported(requiresEBPFEnabled: true)]
    public class EBPFSandboxProcessTest : SandboxedProcessTestBase
    {
        public EBPFSandboxProcessTest(ITestOutputHelper output) : base(output)
        {
            RegisterEventSource(global::BuildXL.Processes.ETWLogger.Log);
        }

        [Theory]
        [InlineData("ExecveWithArgumentsRequiringPageFaults")]
        [InlineData("ExecveatWithArgumentsRequiringPageFaults")]
        [InlineData("ExecveWithTerminatorAtPageEnd")]
        [InlineData("ExecveatWithTerminatorAtPageEnd")]
        public Task ExecCapturesArgumentsRequiringPageFaults(string nativeTest)
            => VerifyExecArgumentCapture(nativeTest);

        [Theory]
        [InlineData(null)]
        [InlineData("not-echo")]
        public Task ExecSkipsUnneededArgumentCapture(string? breakawayTool)
            => VerifyExecArgumentCapture("ExecveWithUnreadableArguments", reportProcessArgs: false, breakawayTool: breakawayTool);

        [Theory]
        [InlineData(null)]
        [InlineData("not-echo")]
        public Task ExecReportsArgumentsWithoutMatchingBreakawayRule(string? breakawayTool)
            => VerifyExecArgumentCapture("ExecveWithArgumentsRequiringPageFaults", breakawayTool: breakawayTool);

        private async Task VerifyExecArgumentCapture(
            string nativeTest,
            bool reportProcessArgs = true,
            string? breakawayTool = "echo")
        {
            string executable = Path.Combine(TestBinRoot, "LinuxTestProcesses", "LinuxTestProcess");
            XAssert.IsTrue(FileUtilities.SetExecutePermissionIfNeeded(executable).Succeeded);
            var manifest = new FileAccessManifest(
                Context.PathTable,
                childProcessesToBreakawayFromSandbox: breakawayTool is null ? null : new[] { new FileAccessManifest.BreakawayChildProcess(breakawayTool, "hello world") })
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                ReportProcessArgs = reportProcessArgs,
                MonitorChildProcesses = true,
                PipId = 1,
            };
            using var storage = new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory);
            var info = new SandboxedProcessInfo(
                Context.PathTable, storage, executable, manifest, disableConHostSharing: false,
                loggingContext: LoggingContext, useGentleKill: true)
            {
                Arguments = "-t " + nativeTest,
                WorkingDirectory = TemporaryDirectory,
                PipSemiStableHash = manifest.PipId,
                PipDescription = nativeTest,
                SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
            };

            using var process = await SandboxedProcessFactory.StartAsync(info, forceSandboxing: true);
            var result = await process.GetResultAsync();
            AssertExitCode(result, 0);
            XAssert.IsNotNull(result.StandardOutput);
            XAssert.AreEqual(nativeTest == "ExecveWithUnreadableArguments" ? string.Empty : "hello world", (await result.StandardOutput!.ReadValueAsync()).Trim());
            AssertVerboseEventLogged(LogEventId.ProcessBreakaway, count: breakawayTool == "echo" ? 1 : 0);
            AssertVerboseEventLogged(LogEventId.FullSandboxInternalErrorMessage, count: 0);
            if (reportProcessArgs && breakawayTool != "echo")
            {
                var echo = Assert.Single(result.Processes!.Where(p => Path.GetFileName(p.Path) == "echo"));
                Assert.Contains("hello world", echo.ProcessArgs);
            }
        }

        /// <summary>
        /// Verifies that sampling performance counters counts inherited descriptors without accessing their targets.
        /// </summary>
        /// <remarks>
        /// A shell opens a sentinel file and passes its descriptor to a child that only collects counters.
        /// The shell's open must be reported, proving the setup is observed, but no child access to that file
        /// is allowed. Enumerating /proc/self/fd previously probed the target while filtering symlink entries;
        /// /proc/self/fdinfo must count the descriptor without introducing that undeclared dependency.
        /// </remarks>
        [Fact]
        public async Task PerformanceCountersDoNotProbeInheritedFileDescriptors()
        {
            string inheritedFile = Path.Combine(TemporaryDirectory, "inherited.pfx");
            // StreamWriter.WriteAsync rather than File.WriteAllText(Async): the former is blocking (AsyncFixer02)
            // and the latter does not exist on net472, which this test assembly is also compiled for.
            using (var writer = new StreamWriter(inheritedFile))
            {
                await writer.WriteAsync("This is not a certificate; only its open descriptor matters.");
            }

            var operation = Operation.CollectPerformanceCounters();
            var testProcess = ToProcess(operation);
            string executable = testProcess.Executable.Path.ToString(Context.PathTable);
            XAssert.IsTrue(FileUtilities.SetExecutePermissionIfNeeded(executable).Succeeded);
            string scriptPath = Path.Combine(TemporaryDirectory, "collect-counters.sh");
            File.WriteAllLines(scriptPath,
            [
                "#!/bin/bash",
                "set -e",
                $"exec 9< {Quote(inheritedFile)}",
                // Keep bash as the parent so its intentional open is distinguishable from the child's accesses.
                $"{Quote(executable)} {Quote(operation.ToCommandLine(Context.PathTable))}",
                "exec 9<&-",
            ]);

            var manifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
            };
            var info = new SandboxedProcessInfo(
                Context.PathTable,
                new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                "/bin/bash",
                manifest,
                disableConHostSharing: false,
                loggingContext: LoggingContext,
                useGentleKill: true)
            {
                Arguments = CommandLineEscaping.EscapeAsCommandLineWord(scriptPath),
                WorkingDirectory = TemporaryDirectory,
                PipSemiStableHash = manifest.PipId,
                PipDescription = "EBPF performance counter descriptor probe test",
                SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
            };

            using var process = await SandboxedProcessFactory.StartAsync(info, forceSandboxing: true);
            var result = await process.GetResultAsync();
            AssertExitCode(result, 0);

            Assert.NotNull(result.Processes);
            Assert.NotNull(result.FileAccesses);
            // Match on the file name: the reported exec path is canonicalized by the sandbox and may not be
            // character-identical to the deployed path. Collect every pid rather than requiring exactly one exec.
            string testProcessName = Path.GetFileName(executable);
            var childPids = result.Processes
                .Where(p => p.Path is not null && Path.GetFileName(p.Path) == testProcessName)
                .Select(p => p.ProcessId)
                .ToHashSet();
            XAssert.IsTrue(childPids.Count > 0,
                $"No reported exec of '{testProcessName}'. Reported processes: {string.Join(", ", result.Processes.Select(p => p.Path))}");
            XAssert.IsTrue(result.FileAccesses.Any(a => a.GetPath(Context.PathTable) == inheritedFile),
                "The shell must open the descriptor inherited by the child.");
            XAssert.IsFalse(result.FileAccesses.Any(a => childPids.Contains(a.Process.ProcessId) && a.GetPath(Context.PathTable) == inheritedFile),
                "Counting descriptors must not access their targets.");

            static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
        }

        [Fact]
        public async Task CancellationWithActiveChildrenCompletes()
        {
            string scriptPath = Path.Combine(TemporaryDirectory, "spawn-children.sh");
            string childStartedPath = Path.Combine(TemporaryDirectory, "child-started");
            File.WriteAllLines(
                scriptPath,
                [
                    "#!/bin/bash",
                    "sleep 30 &",
                    "touch child-started",
                    "while true; do",
                    "  sleep 30 &",
                    "  sleep 0.01",
                    "done",
                ]);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/bin/bash",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = scriptPath,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF cancellation with active children test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                    NestedProcessTerminationTimeout = TimeSpan.FromSeconds(2),
                };

            using var process = await SandboxedProcessFactory.StartAsync(info, forceSandboxing: true);
            await WaitForChildStartAsync().WithTimeoutAsync(TimeSpan.FromSeconds(10));

            await process.KillAsync().WithTimeoutAsync(TimeSpan.FromSeconds(10));
            var result = await process.GetResultAsync().WithTimeoutAsync(TimeSpan.FromSeconds(10));

            XAssert.IsTrue(result.Killed);

            async Task WaitForChildStartAsync()
            {
                while (!File.Exists(childStartedPath))
                {
                    await Task.Delay(10);
                }
            }
        }

        /// <summary>
        /// When enabled, the runner raises the pip's OOM score adjustment before the pip runs, so the whole pip process tree is
        /// preferred by the kernel OOM killer over the engine. When disabled, an offset inherited from the pip's environment is ignored.
        /// Either way, the variable carrying the offset does not reach the pip.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PipOomScoreIsRaisedOnlyWhenEnabled(bool raisePipOomScore)
        {
            int engineScore = ReadOwnOomScoreAdj();
            int expectedPipScore = raisePipOomScore ? Math.Min(engineScore + SandboxConnectionLinuxEBPF.PipOomScoreAdjOffset, 1000) : engineScore;

            var manifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                PipId = 1,
            };
            var info = new SandboxedProcessInfo(
                Context.PathTable,
                new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                "/bin/bash",
                manifest,
                disableConHostSharing: false,
                loggingContext: LoggingContext)
            {
                // The nested bash shows that descendants inherit the raised score.
                Arguments = $"-c \"bash -c 'cat /proc/self/oom_score_adj'; echo ${{{SandboxConnectionLinuxEBPF.BuildXLPipOomScoreAdjOffsetEnvVarName}-unset}}\"",
                WorkingDirectory = TemporaryDirectory,
                PipSemiStableHash = manifest.PipId,
                PipDescription = "EBPF OOM score adjustment test",
                // A stale offset in the pip's environment must not enable the raise.
                EnvironmentVariables = BuildParameters.GetFactory().PopulateFromDictionary(new Dictionary<string, string>
                {
                    ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin",
                    [SandboxConnectionLinuxEBPF.BuildXLPipOomScoreAdjOffsetEnvVarName] = "500",
                }),
                SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true, raisePipOomScore: raisePipOomScore),
            };

            using var process = await SandboxedProcessFactory.StartAsync(info, forceSandboxing: true);
            var result = await process.GetResultAsync();
            AssertExitCode(result, 0);

            string? stdout = await result.StandardOutput!.ReadValueAsync();
            XAssert.AreEqual($"{expectedPipScore}\nunset", stdout?.Trim());
            XAssert.AreEqual(engineScore, ReadOwnOomScoreAdj());
        }

        // Synchronous because File.ReadAllTextAsync is unavailable on net472, which this project also targets.
        private static int ReadOwnOomScoreAdj() => int.Parse(File.ReadAllText("/proc/self/oom_score_adj").Trim());

        [Fact]
        public void ValidateRingBufferExceedCapacity()
        {
            // For now this test only runs in ADO builds, where we can set the required capabilities without an interactive prompt.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_BUILD")))
            {
                return;
            }

            // CODESYNC: Public/Src/Engine/UnitTests/Processes/Test.BuildXL.Processes.dsc
            string ringBufferTest = SandboxedProcessUnix.EnsureDeploymentFile("RingBufferTest/ringbuffer_test");

            // The test needs the ability to retrieve a pinned EBPF map
            var setCapResult = UnixGetCapUtils.TrySetEBPFCapabilitiesIfNeeded(ringBufferTest, interactive: false, out _);
            // This test only runs on ADO, and therefore we should be able to set the capabilities without an interactive prompt.
            XAssert.IsTrue(setCapResult);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    ringBufferTest,
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = "",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF capacity test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();

            // The test triggers the capacity exceeded callback by writing more than the ring buffer can hold.
            // The test should succeed, which means the capacity exceeded callback was called and all the expected events were written to the queue.
            AssertExitCode(result, 0);
        }

        [Theory]
        [InlineData("/test/this/path", "/test/this/other/path")]
        [InlineData("/test/this/path", "/unrelated/path")]
        public void ValidateIncrementalPaths(string path1, string path2)
        {
            // For now this test only runs in ADO builds, where we can set the required capabilities without an interactive prompt.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_BUILD")))
            {
                return;
            }

            // CODESYNC: Public/Src/Engine/UnitTests/Processes/Test.BuildXL.Processes.dsc
            string syntheticEventTest = SandboxedProcessUnix.EnsureDeploymentFile("RingBufferTest/synthetic_event_test");

            // The test needs the ability to retrieve a pinned EBPF map
            var setCapResult = UnixGetCapUtils.TrySetEBPFCapabilitiesIfNeeded(syntheticEventTest, interactive: false, out _);
            // This test only runs on ADO, and therefore we should be able to set the capabilities without an interactive prompt.
            XAssert.IsTrue(setCapResult);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    syntheticEventTest,
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = $"incremental {CommandLineEscaping.EscapeAsCommandLineWord(path1)} {CommandLineEscaping.EscapeAsCommandLineWord(path2)}",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF incremental test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);

            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage);

            // On managed side, paths should roundtrip as is, in the same order.
            var managedSide = messages.Where(s => s.Contains("(( test_synthetic:10 ))")).ToList();
            XAssert.AreEqual(2, managedSide.Count);
            XAssert.Contains(managedSide[0], path1);
            XAssert.Contains(managedSide[1], path2);

            // On the native side, first path should be sent as is. Second path should be incrementally encoded.
            var nativeSide = messages.Where(s => s.Contains("kernel function: test_synthetic")).ToList();
            var commonPrefixLength = CommonPrefixLength(path1, path2);
            XAssert.AreEqual(2, nativeSide.Count);
            XAssert.Contains(nativeSide[0], $"path: '{path1}'");
            XAssert.Contains(nativeSide[1], $"common prefix length: {commonPrefixLength}, incremental length: {path2.Length - commonPrefixLength}, path: '{path2}'");
        }

        private static void AssertExitCode(SandboxedProcessResult result, int expected)
        {
            XAssert.AreEqual(expected, result.ExitCode, $"Exit code was {result.ExitCode}.{Environment.NewLine}Standard out:{Environment.NewLine}{result.StandardOutput?.ReadValueAsync().Result}{Environment.NewLine}Standard error:{Environment.NewLine}{result.StandardError?.ReadValueAsync().Result}");
        }

        private static int CommonPrefixLength(string s1, string s2)
        {
            int minLength = Math.Min(s1.Length, s2.Length);
            int i = 0;
            for (; i < minLength; i++)
            {
                if (s1[i] != s2[i])
                {
                    break;
                }
            }

            return i;
        }

        [Fact]
        public void ValidateRingBufferMultiplier()
        {
            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            // Pass an explicit multiplier
            int multiplier = 2;
            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/usr/bin/echo",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true,
                    ringBufferSizeMultiplier: multiplier)
                {
                    Arguments = "hi",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF ring buffer multiplier test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            XAssert.AreEqual(0, result.ExitCode);

            // Verify the ringbuffer size honored the multiplier
            string sandboxMessages = string.Join(Environment.NewLine, m_eventListener.GetLog());
            // CODESYNC: Public/Src/Sandbox/Linux/ebpf/ebpfcommon.h
            XAssert.Contains(sandboxMessages, "Total available space: 4096.00 KB");
        }

        [Theory]
        [InlineData("/untracked/path", true)]
        [InlineData("/untracked/nested/path", true)]
        // The underlying EBPF trie is capped by 256 (so untracked scopes larger than this are not included). This shouldn't affect accesses longer than 256, so just make sure we handle this well.
        [InlineData("/untracked/nested/path/longer/than/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/256/", true)]
        [InlineData("/untrackedpath", false)]
        [InlineData("/another/untracked/path", false)]
        public void AccessesUnderUntrackedScopesAreNotSent(string access, bool expectUntracked)
        {
            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            // Add a scope that represents an untracked one
            fileAccessManifest.AddScope(AbsolutePath.Create(Context.PathTable, "/untracked"), mask: ~FileAccessPolicy.ReportAccess, values: FileAccessPolicy.AllowAll);

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/usr/bin/stat",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = access,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF ring buffer untracked test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            // None of the stated paths exist, so stat returns error code 1
            XAssert.AreEqual(1, result.ExitCode);

            string sandboxMessages = string.Join(Environment.NewLine, m_eventListener.GetLog());
            XAssert.Contains(sandboxMessages, $"Avoided sending to user side {(expectUntracked ? "1" : "0")} untracked");
        }

        [Theory]
        [InlineData(2, false, false)]
        [InlineData(10, false, false)]
        [InlineData(2, true, false)]
        [InlineData(10, true, false)]
        [InlineData(2, true, true)]
        [InlineData(10, true, true)]
        public void RepeatedAbsentProbeDoesNotSuppressFollowingDistinctProbe(int repetitions, bool lookupParent, bool relativePath)
        {
            var firstAbsentPath = Path.Combine(TemporaryDirectory, "repeated_absent_probe");
            var secondAbsentPath = Path.Combine(TemporaryDirectory, "following_absent_probe");
            if (lookupParent)
            {
                firstAbsentPath = Path.Combine(firstAbsentPath, "child");
                secondAbsentPath = Path.Combine(secondAbsentPath, "child");
            }

            var kernelFunction = lookupParent ? "path_parentat" : "path_lookupat";
            var firstArgument = relativePath ? FileUtilities.GetRelativePath(TemporaryDirectory, firstAbsentPath) : firstAbsentPath;
            var secondArgument = relativePath ? FileUtilities.GetRelativePath(TemporaryDirectory, secondAbsentPath) : secondAbsentPath;

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    lookupParent ? "/usr/bin/rmdir" : "/usr/bin/stat",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = $"{string.Join(" ", Enumerable.Repeat(firstArgument, repetitions))} {secondArgument}",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF repeated absent probe deduplication test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();

            // All requested paths are absent, so stat or rmdir returns an error.
            AssertExitCode(result, 1);

            var probePaths = result.FileAccesses?
                .Where(access => access.Operation == ReportedFileOperation.Probe)
                .Select(access => access.GetPath(Context.PathTable))
                .ToList() ?? new List<string>();

            XAssert.AreEqual(
                1,
                probePaths.Count(path => path == firstAbsentPath),
                $"Expected the repeated absent path to be reported exactly once.{Environment.NewLine}" +
                $"All reported accesses:{Environment.NewLine}{string.Join(Environment.NewLine, result.FileAccesses?.Select(a => a.Describe()) ?? Array.Empty<string>())}");

            XAssert.AreEqual(
                1,
                probePaths.Count(path => path == secondAbsentPath),
                $"Expected the distinct absent path following a deduplicated probe to be reported.{Environment.NewLine}" +
                $"All reported accesses:{Environment.NewLine}{string.Join(Environment.NewLine, result.FileAccesses?.Select(a => a.Describe()) ?? Array.Empty<string>())}");

            // Count native reports so managed deduplication cannot hide repeated sandbox events.
            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage);
            var firstProbeMessages = messages
                .Where(message => message.Contains($"kernel function: {kernelFunction}") && message.Contains($"path: '{firstAbsentPath}'"))
                .ToList();
            XAssert.AreEqual(
                1,
                firstProbeMessages.Count,
                $"Expected {repetitions} absent probes to produce exactly one native report.{Environment.NewLine}" +
                $"Matching messages:{Environment.NewLine}{string.Join(Environment.NewLine, firstProbeMessages)}");

            XAssert.AreEqual(
                1,
                messages.Count(message => message.Contains($"kernel function: {kernelFunction}") && message.Contains($"path: '{secondAbsentPath}'")),
                "Expected the following distinct probe to retain its own candidate and report.");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void NonDirectoryLookupWithoutCandidateIsReported(bool lookupParent)
        {
            var filePath = Path.Combine(TemporaryDirectory, "not_a_directory");
            var failedPath = Path.Combine(filePath, "child");
            File.WriteAllText(filePath, "content");

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    lookupParent ? "/usr/bin/rmdir" : "/usr/bin/stat",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = failedPath,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF ENOTDIR probe without a negative-dentry candidate test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 1);

            XAssert.IsTrue(
                result.FileAccesses?.Any(access => access.Operation == ReportedFileOperation.Probe &&
                    access.GetPath(Context.PathTable) == failedPath && access.Error != 0) == true,
                "Expected the ENOTDIR access report to retain its error.");

            // The existing regular file stops traversal with ENOTDIR before a negative dentry is observed.
            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage).ToList();
            XAssert.IsTrue(
                messages.Any(message => message.Contains($"kernel function: {(lookupParent ? "path_parentat" : "path_lookupat")}") && message.Contains($"path: '{failedPath}'")),
                $"Expected the failed lookup to be reported through the no-candidate fallback.{Environment.NewLine}" +
                $"Sandbox messages:{Environment.NewLine}{string.Join(Environment.NewLine, messages)}");
        }

        [Fact]
        public void EmptyParentPathDoesNotReportAnAccess()
        {
            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/usr/bin/rmdir",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = "\"\"",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF empty parent path test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            using var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 1);

            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage);
            XAssert.IsFalse(
                messages.Any(message => message.Contains("kernel function: path_parentat")),
                "An empty filename fails before the parent walk and must not generate a parent access report.");
        }

        [Fact]
        public void DeletedDirectoryLookupWithoutCandidateIsReported()
        {
            var deletedDirectory = Path.Combine(TemporaryDirectory, "deleted_lookup_directory");
            var missingPath = Path.Combine(deletedDirectory, "missing_child");
            var scriptPath = Path.Combine(TemporaryDirectory, "deleted-directory-lookup.sh");
            FileUtilities.CreateDirectory(deletedDirectory);
            File.WriteAllLines(
                scriptPath,
                [
                    "#!/bin/bash",
                    $"/usr/bin/rmdir \"{deletedDirectory}\" || exit 2",
                    "if /usr/bin/stat missing_child; then",
                    "  exit 3",
                    "fi",
                ]);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/bin/bash",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = scriptPath,
                    WorkingDirectory = deletedDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF ENOENT lookup in a deleted directory test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            using var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);
            XAssert.IsFalse(Directory.Exists(deletedDirectory));
            XAssert.IsTrue(
                result.FileAccesses?.Any(access => access.Operation == ReportedFileOperation.Probe &&
                    access.GetPath(Context.PathTable) == missingPath && access.Error != 0) == true,
                "Expected ENOENT from the deleted working directory to retain its probe report.");

            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage).ToList();
            XAssert.AreEqual(
                1,
                messages.Count(message => message.Contains("kernel function: path_lookupat") &&
                    message.Contains($"path: '{missingPath}'")),
                $"Expected the no-candidate ENOENT lookup to use the string-path fallback.{Environment.NewLine}" +
                $"Sandbox messages:{Environment.NewLine}{string.Join(Environment.NewLine, messages)}");
            XAssert.IsFalse(
                m_eventListener.GetLogMessagesForEventId((int)LogEventId.FullSandboxInternalErrorMessage)
                    .Any(message => message.Contains("Could not update should_send_absent_probe map")),
                "The deleted-directory case must not depend on a candidate-map insertion failure.");
        }

        [Fact]
        public void PermissionDeniedLookupWithoutCandidateIsReported()
        {
            var deniedDirectory = Path.Combine(TemporaryDirectory, "denied_lookup_directory");
            var targetPath = Path.Combine(deniedDirectory, "existing_file");
            var scriptPath = Path.Combine(TemporaryDirectory, "denied-lookup.sh");
            FileUtilities.CreateDirectory(deniedDirectory);
            File.WriteAllText(targetPath, "content");
            File.WriteAllLines(
                scriptPath,
                [
                    "#!/bin/bash",
                    $"directory=\"{deniedDirectory}\"",
                    $"target=\"{targetPath}\"",
                    "/usr/bin/chmod 0600 \"$directory\"",
                    "trap '/usr/bin/chmod 0755 \"$directory\"' EXIT",
                    "if /usr/bin/stat \"$target\"; then",
                    "  exit 2",
                    "fi",
                ]);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/bin/bash",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = scriptPath,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF EACCES probe without a negative-dentry candidate test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);
            XAssert.IsTrue(File.Exists(targetPath));
            XAssert.IsTrue(
                result.FileAccesses?.Any(access => access.Operation == ReportedFileOperation.Probe &&
                    access.GetPath(Context.PathTable) == targetPath && access.Error != 0) == true,
                "Expected the permission-denied access report to retain its error.");

            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage);
            XAssert.IsTrue(
                messages.Any(message => message.Contains("kernel function: path_lookupat") && message.Contains($"path: '{targetPath}'")),
                "Expected the permission-denied lookup to use the no-candidate fallback.");
        }

        [Fact]
        public void FailedCreateDoesNotSuppressFollowingAbsentProbe()
        {
            var deniedDirectory = Path.Combine(TemporaryDirectory, "denied_create_directory");
            var absentPath = Path.Combine(deniedDirectory, "failed_create_then_probe");
            var scriptPath = Path.Combine(TemporaryDirectory, "failed-create-then-probe.sh");

            FileUtilities.CreateDirectory(deniedDirectory);
            // Populate the kernel dcache before the sandbox starts so the O_CREAT lookup reaches
            // lookup_fast with a negative dentry, reproducing the lookup_fast_for_open scenario.
            XAssert.IsFalse(File.Exists(absentPath));
            File.WriteAllLines(
                scriptPath,
                [
                    "#!/bin/bash",
                    $"directory=\"{deniedDirectory}\"",
                    $"target=\"{absentPath}\"",
                    "/usr/bin/chmod 0555 \"$directory\"",
                    "trap '/usr/bin/chmod 0755 \"$directory\"' EXIT",
                    "if : > \"$target\"; then",
                    "  exit 2",
                    "fi",
                    "if /usr/bin/stat \"$target\"; then",
                    "  exit 3",
                    "fi",
                ]);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/bin/bash",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = scriptPath,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF failed create followed by absent probe test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);
            XAssert.IsFalse(File.Exists(absentPath));

            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage);
            var targetMessages = messages.Where(message => message.Contains($"path: '{absentPath}'")).ToList();

            XAssert.IsTrue(
                targetMessages.Any(message => message.Contains("kernel function: path_openat")),
                $"Expected the denied create to be reported by path_openat.{Environment.NewLine}" +
                $"Matching messages:{Environment.NewLine}{string.Join(Environment.NewLine, targetMessages)}");

            XAssert.IsTrue(
                targetMessages.Any(message => message.Contains("kernel function: path_lookupat")),
                $"Expected the stat following the denied create to report a genuine absent probe through path_lookupat.{Environment.NewLine}" +
                $"Matching messages:{Environment.NewLine}{string.Join(Environment.NewLine, targetMessages)}");
        }

        [Fact]
        public void UntrackedScopesExceedingTheLimitAreNotAdded()
        {
            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            // Add a scope that represents an untracked one, but with a path that exceeds the 256 size limit. The path should not be considered on kernel side.
            // This test just checks that things still work correctly even with the oversized path.
            string oversizedScope = string.Concat(Enumerable.Repeat("/untracked", 256));
            fileAccessManifest.AddScope(AbsolutePath.Create(Context.PathTable, oversizedScope), mask: ~FileAccessPolicy.ReportAccess, values: FileAccessPolicy.AllowAll);

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/usr/bin/stat",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    // stat under the untracked scope
                    Arguments = $"{oversizedScope}/foo",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF ring buffer untracked test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            // None of the stated paths exist, so stat returns error code 1
            XAssert.AreEqual(1, result.ExitCode);

            string sandboxMessages = string.Join(Environment.NewLine, m_eventListener.GetLog());
            // The scope was not added for the kernel to see
            XAssert.Contains(sandboxMessages, $"Untracked scope path '{oversizedScope}/' is too long");
            // The access was not avoided
            XAssert.Contains(sandboxMessages, $"Avoided sending to user side 0 untracked");
        }

        [Theory]
        [InlineData(true, RequestedAccess.Probe, ReportedFileOperation.Probe)]
        [InlineData(false, RequestedAccess.Read, ReportedFileOperation.ReadFile)]
        public void StatAccessCanBeTreatedAsProbe(bool treatStatAsProbe, RequestedAccess expectedRequestedAccess, ReportedFileOperation expectedOperation)
        {
            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true,
                SecurityInodeGetattrIsProbe = treatStatAsProbe,
            };

            var statTarget = Path.Combine(TemporaryDirectory, "stat_target");
            File.WriteAllText(statTarget, "content");

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    "/usr/bin/stat",
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = statTarget,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = $"EBPF stat access mode test (treat as probe: {treatStatAsProbe})",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);

            var expectedPath = AbsolutePath.Create(Context.PathTable, statTarget);
            var matchingAccesses = result.FileAccesses?
                .Where(access => access.ManifestPath == expectedPath)
                .ToList() ?? new List<ReportedFileAccess>();

            var matchingAccess = matchingAccesses.SingleOrDefault(access => access.RequestedAccess == expectedRequestedAccess && access.Operation == expectedOperation);

            XAssert.IsNotNull(
                matchingAccess,
                $"Expected stat access to be '{expectedRequestedAccess}' / '{expectedOperation}' for '{statTarget}' when SecurityInodeGetattrIsProbe={treatStatAsProbe}.{Environment.NewLine}" +
                $"Matching accesses for path:{Environment.NewLine}{string.Join(Environment.NewLine, matchingAccesses.Select(a => a.Describe()))}{Environment.NewLine}" +
                $"All reported accesses:{Environment.NewLine}{string.Join(Environment.NewLine, result.FileAccesses?.Select(a => a.Describe()) ?? Array.Empty<string>())}");
        }

        [Theory]
        [InlineData("/test/this//path", "/test/this/path")]
        [InlineData("/test/this/./path", "/test/this/path")]
        [InlineData("/test/this/path/", "/test/this/path")]
        [InlineData("/test/this/../path", "/test/path")]
        [InlineData("/../test/this/path", "/test/this/path")]
        [InlineData("/go/over/../root/../../../../../test/this/path", "/test/this/path")]
        [InlineData("/./test/this//////a/../slightly/more/../../complicated/.//../path", "/test/this/path")]
        [InlineData("/test/end/path//", "/test/end/path")]
        [InlineData("/test/end/path/.", "/test/end/path")]
        [InlineData("/test/end/path/..", "/test/end")]
        [InlineData("/test/end/path/../", "/test/end")]
        // Some corner cases
        [InlineData("/../test/../this/path/../../..", "/")]
        [InlineData("/../test/../this/path/../../../.", "/")]
        [InlineData("/..", "/")]
        [InlineData("/.", "/")]
        [InlineData("//", "/")]
        public void ValidatePathCanonicalization(string path, string canonicalizedPath)
        {
            // For now this test only runs in ADO builds, where we can set the required capabilities without an interactive prompt.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_BUILD")))
            {
                return;
            }

            // CODESYNC: Public/Src/Engine/UnitTests/Processes/Test.BuildXL.Processes.dsc
            string syntheticEventTest = SandboxedProcessUnix.EnsureDeploymentFile("RingBufferTest/synthetic_event_test");

            // The test needs the ability to find an EBPF program by name
            var setCapResult = UnixGetCapUtils.TrySetEBPFCapabilitiesIfNeeded(syntheticEventTest, interactive: false, out _);
            // This test only runs on ADO, and therefore we should be able to set the capabilities without an interactive prompt.
            XAssert.IsTrue(setCapResult);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    syntheticEventTest,
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = $"canonicalize {CommandLineEscaping.EscapeAsCommandLineWord(path)}",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF path canonicalization test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);

            var messages = m_eventListener.GetLogMessagesForEventId((int)LogEventId.LogDetoursDebugMessage);

            // Retrieve the single synthetic probe we sent and check that the path has been canonicalized correctly
            var probe = messages.Where(s => s.Contains("kernel function: test_synthetic")).Single();
            XAssert.Contains(probe, $"path: '{canonicalizedPath}'");
        }

        [Theory]
        [InlineData("/usr/bin/readlink", "dir-link/file-link", "dir/file-link")]
        [InlineData("/usr/bin/mkdir", "dir-link/new-dir", "dir/new-dir")]
        [InlineData("/usr/bin/rmdir", "dir-link/nested", "dir/nested")]
        public void RawStringOperationsResolveSymlinks(string command, string arguments, string expected)
        {
            // Creates the following layout:
            //   dir/
            //      nested/
            //      file.txt
            //      file-link -> file.txt
            //   dir-link/ -> dir

            var dir = Path.Combine(TemporaryDirectory, "dir");
            var file = Path.Combine(dir, "file.txt");
            var dirLink = Path.Combine(TemporaryDirectory, "dir-link");
            var fileLinkViaDirLink = Path.Combine(dirLink, "file-link");

            FileUtilities.CreateDirectory(dir);
            FileUtilities.CreateDirectory(Path.Combine(dir, "nested"));
            File.WriteAllText(file, "hi");

            // Create dirLink -> dir
            var res = FileUtilities.TryCreateSymbolicLink(dirLink, dir, isTargetFile: false);
            XAssert.IsTrue(res.Succeeded);
            // Create dir-link/file-link -> dir/file
            res = FileUtilities.TryCreateSymbolicLink(fileLinkViaDirLink, file, isTargetFile: true);
            XAssert.IsTrue(res.Succeeded);

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    command,
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    // stat under the untracked scope
                    Arguments = arguments,
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = $"EBPF symlink resolution test for {command}",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            XAssert.AreEqual(0, result.ExitCode);

            var expectedPath = AbsolutePath.Create(Context.PathTable, Path.Combine(TemporaryDirectory, expected));

            var expectedAccess = result.FileAccesses?.Single(access => access.ManifestPath == expectedPath);
            XAssert.IsNotNull(expectedAccess, $"Expected to find an access to {expectedPath} in the unexpected accesses: {string.Join(Environment.NewLine, result.FileAccesses?.Select(a => a.Path) ?? Array.Empty<string>())}");
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        public void ProcessesInChildPidNamespaceAreTracked(int numThreads)
        {
            // For now this test only runs in ADO builds, where we can set the required capabilities without an interactive prompt.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_BUILD")))
            {
                return;
            }

            // CODESYNC: Public/Src/Engine/UnitTests/Processes/Test.BuildXL.Processes.dsc
            string pidNamespaceTest = SandboxedProcessUnix.EnsureDeploymentFile("RingBufferTest/pid_namespace_test");

            // The test needs the ability to create a PID namespace (CAP_SYS_ADMIN)
            var setCapResult = UnixGetCapUtils.TrySetEBPFCapabilitiesIfNeeded(pidNamespaceTest, interactive: false, out _);
            // This test only runs on ADO, and therefore we should be able to set the capabilities without an interactive prompt.
            XAssert.IsTrue(setCapResult);

            // Use a base path for absent files. Each thread will stat <basePath>_thread_<N>
            // and the main thread will stat <basePath>_main. None of these files exist,
            // so each stat produces a unique absent probe
            var basePath = Path.Combine(TemporaryDirectory, "ns_test_file");

            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorChildProcesses = true,
                PipId = 1,
                EnableLinuxSandboxLogging = true
            };

            var info =
                new SandboxedProcessInfo(
                    Context.PathTable,
                    new TempFileStorage(canGetFileNames: true, rootPath: TemporaryDirectory),
                    pidNamespaceTest,
                    fileAccessManifest,
                    disableConHostSharing: false,
                    loggingContext: LoggingContext,
                    useGentleKill: true)
                {
                    Arguments = $"{basePath} {numThreads}",
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = fileAccessManifest.PipId,
                    PipDescription = "EBPF PID namespace test",
                    SandboxConnection = new SandboxConnectionLinuxEBPF(isInTestMode: true),
                };

            var process = SandboxedProcessFactory.StartAsync(info, forceSandboxing: true).GetAwaiter().GetResult();
            var result = process.GetResultAsync().GetAwaiter().GetResult();
            AssertExitCode(result, 0);

            // Build the set of expected absent file paths: one per thread + one for the main thread
            var expectedPaths = Enumerable.Range(0, numThreads).Select(i => $"{basePath}_thread_{i}").ToList();
            expectedPaths.Add($"{basePath}_main");

            // The child process (and its threads) each stat a unique absent file. Even though they run in a
            // different PID namespace, the sandbox must translate PIDs correctly and track all these accesses.
            var allAccessPaths = result.FileAccesses?.Select(a => a.GetPath(Context.PathTable)).ToHashSet();
            var matchedPaths = expectedPaths.Where(p => allAccessPaths!.Contains(p)).ToList();

            // We expect numThreads + 1 distinct accesses (one per thread + one for the main thread)
            int expectedCount = numThreads + 1;
            XAssert.AreEqual(expectedCount, matchedPaths.Count,
                $"Expected {expectedCount} distinct file accesses from {numThreads} threads + main thread in the new PID namespace, but found {matchedPaths.Count}.{Environment.NewLine}" +
                $"Expected paths: {string.Join(", ", expectedPaths)}{Environment.NewLine}" +
                $"Matched paths: {string.Join(", ", matchedPaths)}{Environment.NewLine}" +
                $"All reported accesses:{Environment.NewLine}{string.Join(Environment.NewLine, result.FileAccesses?.Select(a => a.Describe()) ?? Array.Empty<string>())}");
        
            // Verify the child actually ran in a new PID namespace (PID 1 inside it)
            var stdout = result.StandardOutput!.ReadValueAsync().GetAwaiter().GetResult();
            XAssert.Contains(stdout, "Child process started with PID 1");
        }
    }
}
