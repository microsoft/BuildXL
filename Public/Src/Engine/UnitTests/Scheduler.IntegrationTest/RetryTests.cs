// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO;
using BuildXL.Scheduler.Tracing;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.ProcessPipExecutor;
using BuildXL.Processes;
using BuildXL.Scheduler;
using Test.BuildXL.Executables.TestProcess;
using Test.BuildXL.Scheduler;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;


using ProcessesLogEventId = BuildXL.Processes.Tracing.LogEventId;
using Process = BuildXL.Pips.Operations.Process;
using PipLogEventId = BuildXL.Pips.Tracing.LogEventId;

namespace IntegrationTest.BuildXL.Scheduler
{
    /// <summary>
    /// Tests that pip retry features
    /// </summary>
    public class RetryTests : SchedulerIntegrationTestBase
    {
        public RetryTests(ITestOutputHelper output) : base(output)
        {
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DisabledRetriesRejectRetryExitCodes(bool disableRetries)
        {
            using var builder = CreatePipBuilder(new[] { Operation.WriteFile(CreateOutputFileArtifact()) });
            builder.RetryExitCodes = ReadOnlyArray<int>.FromWithoutCopy(42);
            if (disableRetries)
            {
                builder.Options |= Process.Options.DisableRetries;
            }

            Assert.True(builder.TryFinish(PipConstructionHelper, out var process, out _));
            Assert.Equal(disableRetries, process.ProcessOptions.HasFlag(Process.Options.Uncancellable));
            Assert.Equal(!disableRetries, PipGraphBuilder.AddProcess(process));
            AssertErrorEventLogged(PipLogEventId.ScheduleFailAddPipInvalidRetryConfiguration, count: disableRetries ? 1 : 0);
        }

        /// <summary>
        /// Ensure that logging matches up and no crashes happen when a pip is retried due to temp directory cleanup errors
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Feature(Features.PipRetry)]
        public void TempDirectoryRetry(bool disableRetries)
        {
            // Set the test hook and reset the graph bulider so it uses the context with the newly set test hook
            Context.TestHooks = new TestHooks() { FailDeletingTempDirectory = true };
            ResetPipGraphBuilder();

            // Add a file to the temp directory
            string tempDir = Path.Combine(TestOutputDirectory, "tmp");
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "test.txt"), "hello");

            // Set up a pip that uses that temp directory to trigger the file to be deleted
            var outFile = CreateOutputFileArtifact();
            var builder = CreatePipBuilder(new Operation[]
            {
                Operation.WriteFile(outFile)
            });
            builder.TempDirectory = AbsolutePath.Create(Context.PathTable, tempDir);
            if (disableRetries)
            {
                builder.Options |= Process.Options.DisableRetries;
            }
            SchedulePipBuilder(builder);

            // The build is expected to fail, but all of the error logging consistency checks should pass meaning no crash
            RunScheduler().AssertFailure();

            // Expect a warning for each retry and an error for the final failure
            IgnoreWarnings();
            AssertErrorEventLogged(LogEventId.ExcessivePipRetriesDueToRetryableFailures, count: 1);
            AssertErrorEventLogged(LogEventId.PipFailedDueToRetryDisabled, count: 0);
            if (disableRetries)
            {
                Assert.False(File.Exists(outFile.Path.ToString(Context.PathTable)));
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public void DisabledRetriesPreserveCapturedStandardStreams()
        {
            ShouldCreateLogDir = true;

            var unobservedOutput = CreateOutputFileArtifact();
            const string stdout = "captured stdout";
            const string stderr = "captured stderr";
            using var builder = CreatePipBuilder(new[]
            {
                Operation.Echo(stdout),
                Operation.Echo(stderr, useStdErr: true),
                // Only the breakaway child writes the declared output, so the sandbox does not observe it.
                Operation.Spawn(Context.PathTable, waitToFinish: true, Operation.WriteFile(unobservedOutput, doNotInfer: true)),
            });
            builder.Options |= Process.Options.DisableRetries;
            builder.ChildProcessesToBreakawayFromSandbox = ReadOnlyArray<IBreakawayChildProcess>.FromWithoutCopy(
                new[] { new BreakawayChildProcess { ProcessName = PathAtom.Create(Context.StringTable, TestProcessToolName) } });
            builder.AddOutputFile(unobservedOutput.Path, FileExistence.Required);
            builder.SetStandardOutputFile(CreateOutputFileArtifact().Path);
            builder.SetStandardErrorFile(CreateOutputFileArtifact().Path);
            var pip = SchedulePipBuilder(builder).Process;

            var run = RunScheduler().AssertFailure();

            AssertVerboseEventLogged(ProcessesLogEventId.PipOutputNotAccessed, count: 1);
            AssertErrorEventLogged(LogEventId.PipFailedDueToRetryDisabled, count: 1);

            var logDirectory = Path.Combine(run.Config.Logging.LogsDirectory.ToString(Context.PathTable),
                SandboxedProcessPipExecutor.StdOutputsDirNameInLog, pip.FormattedSemiStableHash);
            Assert.Equal(stdout, File.ReadAllText(Path.Combine(logDirectory, SandboxedProcessFile.StandardOutput.DefaultFileName())).Trim());
            Assert.Equal(stderr, File.ReadAllText(Path.Combine(logDirectory, SandboxedProcessFile.StandardError.DefaultFileName())).Trim());
        }

        /// <summary>
        /// Verifies that detours injection failures are retried successfully and the build succeeds, without logging errors for the failed attempts.
        /// </summary>
        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [InlineData(2)]
        [InlineData(3)]
        [Feature(Features.PipRetry)]
        public void DetoursInjectionFailureRetriedSuccessfullyNotError(int numOfRetriesBeforeSucceed)
        {
            Context.TestHooks = new TestHooks() { SimulateDetoursInjectionFailureCount = numOfRetriesBeforeSucceed };
            ResetPipGraphBuilder();

            FileArtifact stateFile = FileArtifact.CreateOutputFile(ObjectRootPath.Combine(Context.PathTable, "stateFile.txt"));

            var builder = CreatePipBuilder(new Operation[]
            {
                Operation.WriteFile(CreateOutputFileArtifact()),
                Operation.SucceedOnRetry(stateFile, failExitCode: -1, numberOfRetriesToSucceed: numOfRetriesBeforeSucceed)
            });
            builder.AddUntrackedFile(stateFile.Path);
            SchedulePipBuilder(builder);

            var result = RunScheduler();
            result.AssertSuccess();

            AssertErrorEventLogged(ProcessesLogEventId.PipProcessError, count: 0);
            AssertErrorEventLogged(LogEventId.PipFailedDueToSandboxInternalError, count: 0);      

            AssertVerboseEventLogged(LogEventId.PipProcessRetriedInline, count: numOfRetriesBeforeSucceed);       
        }

        /// <summary>
        /// Verifies that when all retries are exhausted, the final attempt logs PipFailedDueToSandboxInternalError. 
        /// </summary>
        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [InlineData(false)]
        [InlineData(true)]
        [Feature(Features.PipRetry)]
        public void DetoursInjectionFailureExhaustsRetriesLogsError(bool disableRetries)
        {
            int retriesExceedingMax = PipExecutor.InternalSandboxedProcessExecutionFailureRetryCountMax + 1;
            Context.TestHooks = new TestHooks() { SimulateDetoursInjectionFailureCount = retriesExceedingMax };
            ResetPipGraphBuilder();
            FileArtifact stateFile = FileArtifact.CreateOutputFile(ObjectRootPath.Combine(Context.PathTable, "stateFile.txt"));

            var builder = CreatePipBuilder(new Operation[]
            {
                Operation.WriteFile(CreateOutputFileArtifact()),
                Operation.SucceedOnRetry(stateFile, failExitCode: -1, numberOfRetriesToSucceed: retriesExceedingMax)
            });
            builder.AddUntrackedFile(stateFile.Path);
            if (disableRetries)
            {
                builder.Options |= Process.Options.DisableRetries;
            }
            SchedulePipBuilder(builder);

            var result = RunScheduler();
            result.AssertFailure();
            AssertErrorEventLogged(ProcessesLogEventId.PipProcessError, count: 0);  // never logged
            AssertErrorEventLogged(LogEventId.PipFailedDueToSandboxInternalError, count: disableRetries ? 0 : 1);
            AssertErrorEventLogged(LogEventId.PipFailedDueToRetryDisabled, count: disableRetries ? 1 : 0);
            if (disableRetries)
            {
                AssertVerboseEventLogged(LogEventId.PipProcessRetriedInline, count: 0);
                AssertVerboseEventLogged(LogEventId.PipProcessRetriedByReschedule, count: 0);
            }
        }
    }
}
