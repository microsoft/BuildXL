// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Pips.Builders;
using BuildXL.Pips.Graph;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.FrontEnd.DirectGraph
{
    public sealed class DynamicPipAdmissionTests : XunitBuildXLTest
    {
        public DynamicPipAdmissionTests(ITestOutputHelper output)
            : base(output)
        {
            RegisterEventSource(global::BuildXL.Pips.ETWLogger.Log);
        }

        private static TestEnv CreateEnvironment(Action<CommandLineConfiguration> customizeConfig = null) => TestEnv.CreateTestEnvWithPausedScheduler(
            customizeConfig: configuration =>
            {
                configuration.Engine.UnsafeEnableDynamicGraph = true;
                configuration.Engine.Phase = EnginePhases.Execute;
                configuration.Schedule.IncrementalScheduling = false;
                configuration.Cache.CacheGraph = false;
                configuration.Sandbox.FileSystemMode = FileSystemMode.RealAndMinimalPipGraph;
                customizeConfig?.Invoke(configuration);
            });

        [Theory]
        [InlineData(false, true, null, false, Process.Options.None, AdminRequiredProcessExecutionMode.Internal, false)]
        [InlineData(true, false, null, false, Process.Options.None, AdminRequiredProcessExecutionMode.Internal, false)]
        [InlineData(true, true, null, false, Process.Options.None, AdminRequiredProcessExecutionMode.Internal, true)]
        [InlineData(true, true, "other", false, Process.Options.None, AdminRequiredProcessExecutionMode.Internal, false)]
        [InlineData(true, true, "process", false, Process.Options.None, AdminRequiredProcessExecutionMode.Internal, true)]
        [InlineData(true, true, "process", true, Process.Options.None, AdminRequiredProcessExecutionMode.Internal, false)]
        [InlineData(true, true, null, false, Process.Options.IsLight, AdminRequiredProcessExecutionMode.Internal, false)]
        [InlineData(true, true, null, false, Process.Options.RequiresAdmin, AdminRequiredProcessExecutionMode.ExternalTool, false)]
        [InlineData(true, true, null, false, Process.Options.RequiresAdmin, AdminRequiredProcessExecutionMode.Internal, true)]
        public void CreatorsAreRejectedOnlyWhenEligibleForProcessRemoting(
            bool enableRemoting,
            bool mayCreatePips,
            string canRunRemoteTag,
            bool mustRunLocal,
            Process.Options options,
            AdminRequiredProcessExecutionMode adminMode,
            bool rejected)
        {
            using var env = CreateEnvironment(configuration =>
            {
                configuration.Schedule.EnableProcessRemoting = enableRemoting;
                if (canRunRemoteTag != null)
                {
                    configuration.Schedule.ProcessCanRunRemoteTags.Add(canRunRemoteTag);
                }

                if (mustRunLocal)
                {
                    configuration.Schedule.ProcessMustRunLocalTags.Add("process");
                }

                configuration.Sandbox.AdminRequiredProcessExecutionMode = adminMode;
            });
            using var builder = ProcessBuilder.CreateForTesting(env.PathTable, new NoOpCredentialScanner(), env.LoggingContext);
            var executable = FileArtifact.CreateSourceFile(env.SourceRoot.Combine(env.PathTable, "tool.exe"));
            builder.Executable = executable;
            builder.AddInputFile(executable);
            builder.AddOutputFile(env.ObjectRoot.Combine(env.PathTable, "output.txt"), FileExistence.Required);
            builder.AddTags(env.Context.StringTable, "process");
            builder.Options = options | (mayCreatePips ? Process.Options.MayCreatePips : Process.Options.None);

            Assert.True(builder.TryFinish(env.PipConstructionHelper, out var process, out _));
            Assert.Equal(!rejected, env.PipGraph.AddProcess(process, default));
            AssertErrorEventLogged(
                global::BuildXL.Pips.Tracing.LogEventId.ScheduleFailAddPipDynamicGraphUnsupportedFeature,
                count: rejected ? 1 : 0);
            if (rejected)
            {
                Assert.Contains("process remoting eligibility", EventListener.GetLog());
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EvaluationAndParentCompletionWaitForPendingChildAdmission(bool childMayCreatePips)
        {
            using var env = CreateEnvironment();
            var graph = (PipGraph.Builder)env.PipGraph;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var admissions = graph.ReadPipAdmissionsAsync(timeout.Token).GetAsyncEnumerator();

            graph.NotifyPipCreatorScheduled();
            var completion = graph.CompleteEvaluationAsync();
            Assert.False(completion.IsCompleted);

            Assert.True(env.PipConstructionHelper.TryWriteFile(
                env.ObjectRoot.Combine(env.PathTable, "child.txt"),
                PipDataBuilder.CreatePipData(env.Context.StringTable, string.Empty, PipDataFragmentEscaping.NoEscaping, "child"),
                WriteFileEncoding.Utf8,
                tags: null,
                description: null,
                out _));
            graph.NotifyPipCreatorCompleted();
            Assert.False(completion.IsCompleted);

            Assert.True(await admissions.MoveNextAsync());
            if (childMayCreatePips)
            {
                graph.NotifyPipCreatorScheduled();
            }

            graph.NotifyPipAdmissionProcessed();
            Assert.Equal(!childMayCreatePips, completion.IsCompleted);
            if (childMayCreatePips)
            {
                graph.NotifyPipCreatorCompleted();
            }

            Assert.True(await completion.WaitAsync(timeout.Token));
            Assert.False(await admissions.MoveNextAsync());
            Assert.NotNull(graph.Build());
        }

        [Fact]
        public async Task CancelledAdmissionReleasesEvaluationFinalization()
        {
            using var env = CreateEnvironment();
            var graph = (PipGraph.Builder)env.PipGraph;
            using var cancellation = new CancellationTokenSource();
            await using var admissions = graph.ReadPipAdmissionsAsync(cancellation.Token).GetAsyncEnumerator();
            graph.NotifyPipCreatorScheduled();
            var completion = graph.CompleteEvaluationAsync();
            var pendingAdmission = admissions.MoveNextAsync().AsTask();

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingAdmission);
            Assert.False(await completion);
            Assert.Null(graph.Build());
        }

        [Fact]
        public async Task AbandonedAdmissionReleasesEvaluationFinalization()
        {
            using var env = CreateEnvironment();
            var graph = (PipGraph.Builder)env.PipGraph;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var admissions = graph.ReadPipAdmissionsAsync(timeout.Token).GetAsyncEnumerator();
            Assert.True(env.PipConstructionHelper.TryWriteFile(
                env.ObjectRoot.Combine(env.PathTable, "unacknowledged.txt"),
                PipDataBuilder.CreatePipData(env.Context.StringTable, string.Empty, PipDataFragmentEscaping.NoEscaping, "child"),
                WriteFileEncoding.Utf8,
                tags: null,
                description: null,
                out _));
            Assert.True(await admissions.MoveNextAsync());
            var completion = graph.CompleteEvaluationAsync();
            Assert.False(completion.IsCompleted);
            await admissions.DisposeAsync();
            Assert.False(await completion);
            Assert.Null(graph.Build());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CompleteAdmissionsWithoutSchedulerForTestDrainsAdmissions(bool dynamicGraph)
        {
            using var env = CreateEnvironment(configuration => configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph);
            var graph = (PipGraph.Builder)env.PipGraph;
            Assert.True(env.PipConstructionHelper.TryWriteFile(
                env.ObjectRoot.Combine(env.PathTable, "snapshot.txt"),
                PipDataBuilder.CreatePipData(env.Context.StringTable, string.Empty, PipDataFragmentEscaping.NoEscaping, "content"),
                WriteFileEncoding.Utf8,
                tags: null,
                description: null,
                out _));

            await Task.Run(graph.CompletePipAdmissionsWithoutSchedulerForTests).WaitAsync(TimeSpan.FromMinutes(1));
            Assert.False(graph.IsImmutable);
            Assert.NotNull(graph.Build());
            graph.CompletePipAdmissionsWithoutSchedulerForTests();
            Assert.NotNull(graph.Build());
        }

        [Fact]
        public void CompleteAdmissionsWithoutSchedulerForTestRejectsExecutionTimeCreators()
        {
            using var env = CreateEnvironment();
            var graph = (PipGraph.Builder)env.PipGraph;
            using var builder = ProcessBuilder.CreateForTesting(env.PathTable, new NoOpCredentialScanner(), env.LoggingContext);
            var executable = FileArtifact.CreateSourceFile(env.SourceRoot.Combine(env.PathTable, "tool.exe"));
            builder.Executable = executable;
            builder.AddInputFile(executable);
            builder.AddOutputFile(env.ObjectRoot.Combine(env.PathTable, "output.txt"), FileExistence.Required);
            builder.Options = Process.Options.MayCreatePips;
            Assert.True(builder.TryFinish(env.PipConstructionHelper, out var process, out _));
            Assert.True(env.PipGraph.AddProcess(process, default));

            var error = Assert.Throws<InvalidOperationException>(graph.CompletePipAdmissionsWithoutSchedulerForTests);
            Assert.Contains("execution-time pip creators", error.Message);
            Assert.False(graph.IsImmutable);
        }

        [Fact]
        public async Task EvaluationWithoutExecutionDoesNotWaitForAdmissionAcknowledgements()
        {
            using var env = CreateEnvironment(configuration => configuration.Engine.Phase = EnginePhases.Schedule);
            var graph = (PipGraph.Builder)env.PipGraph;
            Assert.True(env.PipConstructionHelper.TryWriteFile(
                env.ObjectRoot.Combine(env.PathTable, "withoutExecution.txt"),
                PipDataBuilder.CreatePipData(env.Context.StringTable, string.Empty, PipDataFragmentEscaping.NoEscaping, "content"),
                WriteFileEncoding.Utf8,
                tags: null,
                description: null,
                out _));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var admissions = graph.ReadPipAdmissionsAsync(timeout.Token).GetAsyncEnumerator();

            Assert.True(await graph.CompleteEvaluationAsync().WaitAsync(timeout.Token));
            Assert.False(await admissions.MoveNextAsync());
            Assert.NotNull(graph.Build());
        }
    }
}
