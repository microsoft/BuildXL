// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using Test.BuildXL.Engine;
using Test.BuildXL.EngineTestUtilities;
using Test.BuildXL.Processes;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;
using ProcessEventId = BuildXL.Processes.Tracing.LogEventId;
using SchedulerEventId = BuildXL.Scheduler.Tracing.LogEventId;
using EngineEventId = BuildXL.Engine.Tracing.LogEventId;
using PipEventId = BuildXL.Pips.Tracing.LogEventId;

namespace Test.BuildXL.EngineTests
{
    [TestClassIfSupported(requiresWindowsBasedOperatingSystem: true)]
    [Trait("Category", "DynamicGraphMiniBuildTester")]
    public sealed class DynamicGraphMiniBuildTester : BaseEngineTest
    {
        public DynamicGraphMiniBuildTester(ITestOutputHelper output)
            : base(output)
        {
        }

        [Fact]
        public void MayCreatePipsRequiresDynamicGraph()
        {
            string spec = CreateSpec($@"
const outputPath = p`obj/output.txt`;
{CreateProcess("creator", "outputPath", "'echo', 'output', '>', Artifact.output(outputPath)", mayCreatePips: true)}
    return [creator];
");
            AddModule("CreatorWithoutDynamicGraph", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(PipEventId.ScheduleFailAddPipMayCreatePipsRequiresDynamicGraph);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CreatorsRequiringExternalVmAreRejectedDuringGraphConstruction(bool requiresAdmin)
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            Configuration.Sandbox.AdminRequiredProcessExecutionMode = AdminRequiredProcessExecutionMode.ExternalVM;
            string spec = CreateSpec($@"
const outputPath = p`obj/creator.txt`;
{CreateProcess("creator", "outputPath", "'echo', 'output', '>', Artifact.output(outputPath)", mayCreatePips: true, requiresAdmin: requiresAdmin)}
    return [creator];
");
            AddModule("CreatorExternalVm", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: !requiresAdmin);

            AssertErrorEventLogged(PipEventId.ScheduleFailAddPipDynamicGraphUnsupportedFeature, count: requiresAdmin ? 1 : 0);
            AssertErrorEventLogged(SchedulerEventId.DynamicPipGraphConstructionFailed, count: 0);
            Assert.Equal(!requiresAdmin, File.Exists(Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "creator.txt")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OnlyCreatorsReceiveAnExecutionTimeEndpoint(bool hasChannelDeclaration)
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            string spec = CreateSpec($@"
const creatorPath = p`obj/creator.txt`;
const ordinaryPath = p`obj/ordinary.txt`;
{CreateProcess("creator", "creatorPath", "'echo', '%BUILDXL_DIRECT_GRAPH_CHANNEL%', '>', Artifact.output(creatorPath)", mayCreatePips: true, environmentVariables: hasChannelDeclaration ? "{ name: 'BUILDXL_DIRECT_GRAPH_CHANNEL', value: 'preexisting-value' }" : null)}
{CreateProcess("ordinary", "ordinaryPath", "'echo', '%BUILDXL_DIRECT_GRAPH_CHANNEL%', '>', Artifact.output(ordinaryPath)")}
    return [creator, ordinary];
");
            AddModule("CreatorEndpoint", ("spec.dsc", spec), placeInRoot: true);
            RunEngine();

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            string endpoint = File.ReadAllText(Path.Combine(objectDirectory, "creator.txt")).Trim();
            Assert.StartsWith("127.0.0.1:", endpoint);
            Assert.True(int.TryParse(endpoint.Substring("127.0.0.1:".Length), out int port) && port > 0);
            Assert.Equal("%BUILDXL_DIRECT_GRAPH_CHANNEL%", File.ReadAllText(Path.Combine(objectDirectory, "ordinary.txt")).Trim());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FrontendIsCollectedAfterGraphClosure(bool mayCreatePips)
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            CollectFrontEndMemory = true;
            string spec = CreateSpec($@"
const outputPath = p`obj/output.txt`;
{CreateProcess("process", "outputPath", "'echo', 'output', '>', Artifact.output(outputPath)", mayCreatePips: mayCreatePips)}
    return [process];
");
            AddModule("FrontendLifetime", ("spec.dsc", spec), placeInRoot: true);

            RunEngine(captureFrontEndAbstraction: true);

            // Retaining the disposed abstraction must not retain the frontend with it.
            Assert.NotNull(TestHooks.FrontEndEngineAbstraction.Value);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(FrontEndModuleRegistry.IsAlive);
            GC.KeepAlive(TestHooks.FrontEndEngineAbstraction.Value);
            Assert.Equal("output", File.ReadAllText(Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "output.txt")).Trim());
        }

        [Fact]
        public void PipCreatorsAreUncacheableWhileOrdinaryPipsRemainCacheable()
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            string spec = CreateSpec($@"
const creatorPath = p`obj/creator.txt`;
const ordinaryPath = p`obj/ordinary.txt`;
{CreateProcess("creator", "creatorPath", "'echo', 'creator', '>', Artifact.output(creatorPath)", mayCreatePips: true)}
{CreateProcess("ordinary", "ordinaryPath", "'echo', 'ordinary', '>', Artifact.output(ordinaryPath)")}
    return [creator, ordinary];
");
            AddModule("CreatorCachePolicy", ("spec.dsc", spec), placeInRoot: true);

            RunEngine();
            RunEngine();

            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 3);
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheHit, count: 1);
            AssertVerboseEventLogged(SchedulerEventId.ScheduleProcessConfiguredUncacheable, count: 2);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FailedAndSkippedCreatorsReleaseAdmission(bool stopOnFirstError)
        {
            ConfigureDynamicGraph();
            Configuration.Schedule.StopOnFirstError = stopOnFirstError;
            ConfigureInMemoryCache(new TestCache());
            string spec = CreateSpec($@"
const parentPath = p`obj/failed.txt`;
const childPath = p`obj/skipped.txt`;
{CreateProcess("parent", "parentPath", "'echo', 'failure', '>', Artifact.output(parentPath)", successExitCodes: "1", mayCreatePips: true)}
{CreateProcess("child", "childPath", "'echo', 'should-not-run', '>', Artifact.output(childPath)", dependencies: "parent", mayCreatePips: true)}
    return [parent, child];
");
            AddModule("CreatorFailure", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(ProcessEventId.PipProcessError, count: 1);
            AssertErrorEventLogged(SchedulerEventId.TerminatingDueToPipFailure, count: stopOnFirstError ? 1 : 0);
            Assert.False(File.Exists(Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "skipped.txt")));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        public void CreatorsCannotSpecifyRetryExitCodes(int processRetries)
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            Configuration.Schedule.ProcessRetries = processRetries;
            string spec = CreateSpec($@"
const outputPath = p`obj/retry.txt`;
{CreateProcess("creator", "outputPath", "'echo', 'output', '>', Artifact.output(outputPath)", mayCreatePips: true, retryExitCodes: "42")}
    return [creator];
");
            AddModule("CreatorRetryExitCodes", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: false);

            AssertErrorEventLogged(PipEventId.ScheduleFailAddPipInvalidRetryConfiguration);
            AssertErrorEventLogged(SchedulerEventId.DynamicPipGraphConstructionFailed, count: 0);
            AssertVerboseEventLogged(SchedulerEventId.PipWillBeRetriedDueToExitCode, count: 0);
            Assert.Contains("retry exit codes", EventListener.GetLog());
            Assert.False(File.Exists(Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "retry.txt")));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void ProcessesRetryForSupportedReasons(bool mayCreatePips, bool retryByReschedule)
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            Configuration.Schedule.ProcessRetries = 2;
            Configuration.Schedule.MaxRetriesDueToRetryableFailures = 2;
            if (retryByReschedule)
            {
                Context.TestHooks = new TestHooks { FailDeletingTempDirectory = true };
            }

            string spec = CreateSpec($@"
const outputPath = p`obj/retry.txt`;
{CreateProcess("process", "outputPath", "'echo', 'attempt', '>', Artifact.output(outputPath), '&', 'exit', '/b', '42'", mayCreatePips: mayCreatePips, retryExitCodes: retryByReschedule ? null : "42", tempDirectory: retryByReschedule ? "d`obj/retry-temp`" : null)}
    return [process];
");
            AddModule("CreatorRetryPolicy", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: false);

            AssertErrorEventLogged(SchedulerEventId.DynamicPipGraphConstructionFailed, count: 0);
            AssertErrorEventLogged(SchedulerEventId.PipFailedDueToRetryDisabled, count: 0);
            AssertErrorEventLogged(ProcessEventId.PipProcessError, count: !mayCreatePips && !retryByReschedule ? 1 : 0);
            AssertErrorEventLogged(SchedulerEventId.ExcessivePipRetriesDueToRetryableFailures, count: retryByReschedule ? 1 : 0);
            AssertVerboseEventLogged(SchedulerEventId.PipWillBeRetriedDueToExitCode, count: !mayCreatePips && !retryByReschedule ? 2 : 0);
            AssertVerboseEventLogged(SchedulerEventId.PipProcessRetriedByReschedule, count: retryByReschedule ? 3 : 0);
            AssertVerboseEventLogged(SchedulerEventId.PipProcessRetriedInline, count: 0);
            if (mayCreatePips)
            {
                Assert.Contains("TempDirectoryCleanupFailure", EventListener.GetLog());
            }
        }

        [Fact]
        public void CreatorsCannotRetryAfterExecution()
        {
            ConfigureDynamicGraph();
            ConfigureInMemoryCache(new TestCache());
            Context.TestHooks = new TestHooks { SimulateDetoursInjectionFailureCount = 1 };
            string spec = CreateSpec($@"
const outputPath = p`obj/retry.txt`;
{CreateProcess("creator", "outputPath", "'echo', 'attempt', '>>', Artifact.output(outputPath), '&', 'exit', '/b', '42'", mayCreatePips: true)}
    return [creator];
");
            AddModule("CreatorPostExecutionRetryPolicy", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: false);

            AssertErrorEventLogged(SchedulerEventId.DynamicPipGraphConstructionFailed, count: 0);
            AssertErrorEventLogged(SchedulerEventId.PipFailedDueToRetryDisabled, count: 1);
            AssertErrorEventLogged(ProcessEventId.PipProcessError, count: 0);
            AssertVerboseEventLogged(SchedulerEventId.PipProcessRetriedInline, count: 0);
            AssertVerboseEventLogged(SchedulerEventId.PipProcessRetriedByReschedule, count: 0);
            Assert.Contains("SandboxInternalError", EventListener.GetLog());
            Assert.Single(File.ReadAllLines(Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "retry.txt")));
        }

        [Theory]
        [InlineData(false, CacheMissMode.Disabled)]
        [InlineData(false, CacheMissMode.Local)]
        [InlineData(false, CacheMissMode.Remote)]
        [InlineData(false, CacheMissMode.CustomPath)]
        [InlineData(false, CacheMissMode.AzureDevOps)]
        [InlineData(true, CacheMissMode.Disabled)]
        [InlineData(true, CacheMissMode.Local)]
        [InlineData(true, CacheMissMode.Remote)]
        [InlineData(true, CacheMissMode.CustomPath)]
        [InlineData(true, CacheMissMode.AzureDevOps)]
        public void DynamicGraphPreservesFingerprintStorageAndCacheMissAnalysis(bool dynamicGraph, CacheMissMode cacheMissMode)
        {
            ConfigureDynamicGraph();
            Configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph;
            Configuration.Logging.StoreFingerprints = true;
            Configuration.Logging.CacheMissAnalysisOption = new CacheMissAnalysisOption { Mode = cacheMissMode };

            SetConfig();
            global::BuildXL.Engine.BuildXLEngine.PopulateLoggingAndLayoutConfiguration(
                Configuration,
                Context.PathTable,
                bxlExeLocation: null,
                inTestMode: true);

            Assert.True(global::BuildXL.Engine.BuildXLEngine.PopulateAndValidateConfiguration(
                Configuration,
                Configuration,
                Context.PathTable,
                LoggingContext));
            Assert.True(Configuration.Logging.StoreFingerprints);
            Assert.Equal(cacheMissMode, Configuration.Logging.CacheMissAnalysisOption.Mode);
            Assert.True(Configuration.FingerprintStoreEnabled());
        }

        [Theory]
        [InlineData(FileSystemMode.RealAndPipGraph)]
        [InlineData(FileSystemMode.AlwaysMinimalWithAlienFilesGraph)]
        public void UnsupportedFileSystemModesAreRejected(FileSystemMode fileSystemMode)
        {
            ConfigureDynamicGraph();
            Configuration.Sandbox.FileSystemMode = fileSystemMode;

            SetConfig();
            global::BuildXL.Engine.BuildXLEngine.PopulateLoggingAndLayoutConfiguration(
                Configuration,
                Context.PathTable,
                bxlExeLocation: null,
                inTestMode: true);

            Assert.False(global::BuildXL.Engine.BuildXLEngine.PopulateAndValidateConfiguration(
                Configuration,
                Configuration,
                Context.PathTable,
                LoggingContext));
            AssertErrorEventLogged(EngineEventId.DynamicGraphConfigurationIncompatible);
        }

        [Fact]
        public void UndeclaredSourceReadsAreRejected()
        {
            ConfigureDynamicGraph();

            string spec = CreateSpec($@"
    const outputPath = p`obj/output.txt`;
{CreateProcess("process", "outputPath", "'echo', 'output', '>', Artifact.output(outputPath)", allowUndeclaredSourceReads: true)}
    return [process];
");

            AddModule("DynamicGraphUndeclaredSourceReads", ("spec.dsc", spec), placeInRoot: true);

            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(PipEventId.ScheduleFailAddPipDynamicGraphUnsupportedFeature);
        }

        [Fact]
        public void SharedOpaqueOutputsAreRejected()
        {
            ConfigureDynamicGraph();

            string spec = $@"
import {{Artifact, Cmd, Transformer}} from 'Sdk.Transformers';

const tool = {GetOsShellCmdToolDefinition()};

{GetExecuteFunction()}

export const outputs = (() => {{
    const objectRoot = Context.getMount('ObjectRoot').path;
    const process = execute({{
        tool: tool,
        workingDirectory: d`.`,
        arguments: [
            Cmd.argument('/d'),
            Cmd.argument('/c'),
            Cmd.rawArgument('""'),
            Cmd.args(['echo', 'output', '>', p`${{objectRoot}}/shared/output.txt`]),
            Cmd.rawArgument('""'),
        ],
        outputs: [{{ kind: 'shared', directory: d`${{objectRoot}}/shared` }}],
    }});
    return [process];
}})();
";

            AddModule("DynamicGraphSharedOpaqueOutputs", ("spec.dsc", spec), placeInRoot: true);

            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(PipEventId.ScheduleFailAddPipDynamicGraphUnsupportedFeature);
        }

        [Fact]
        public void ChildExecutesBeforeGraphConstructionCompletes()
        {
            ConfigureDynamicGraph();

            string spec = CreateSpec($@"
const parentPath = p`obj/parent.txt`;
const child1Path = p`obj/child1.txt`;
const child2Path = p`obj/child2.txt`;
const child1Probe = f`obj/child1.txt`;

{CreateProcess("parent", "parentPath", "'echo', 'parent', '>', Artifact.output(parentPath)")}
{CreateProcess("child1", "child1Path", "'type', Artifact.input(parent), '>', Artifact.output(child1Path)")}

    // Graph construction cannot proceed to child 2 until child 1 has executed.
{WaitForFile("child1Probe")}

    Contract.assert(File.exists(child1Probe), 'Child 1 did not execute while graph construction was in progress.');

{CreateProcess("child2", "child2Path", "'type', Artifact.input(parent), '>', Artifact.output(child2Path)")}

    return [parent, child1, child2];
");

            AddModule("DynamicGraphMiniBuild", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine();
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 3);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.Equal("parent", File.ReadAllText(Path.Combine(objectDirectory, "parent.txt")).Trim());
            Assert.Equal("parent", File.ReadAllText(Path.Combine(objectDirectory, "child1.txt")).Trim());
            Assert.Equal("parent", File.ReadAllText(Path.Combine(objectDirectory, "child2.txt")).Trim());
        }

        [Theory]
        [InlineData("undeclared reads", false)]
        [InlineData("undeclared reads", true)]
        [InlineData("shared opaque", false)]
        [InlineData("shared opaque", true)]
        [InlineData("existence assertion", false)]
        [InlineData("existence assertion", true)]
        public void UnsupportedPipsAreRejectedOnlyWhenSelectedAsDependencies(string feature, bool selectDependency)
        {
            ConfigureDynamicGraph();
            Configuration.Filter = "tag='selected'";
            ConfigureInMemoryCache(new TestCache());

            string directoryKind = feature == "shared opaque" ? "shared" : "exclusive";
            string undeclaredReads = feature == "undeclared reads" ? "allowUndeclaredSourceReads: true," : string.Empty;
            string assertedDependency = feature == "existence assertion"
                ? "unsupportedResult.getOutputDirectory(d`obj/unsupported`).assertExistence(r`output.txt`)"
                : "unsupportedResult.getOutputDirectory(d`obj/unsupported`)";

            string spec = CreateSpec($@"
    const unsupportedResult = Transformer.execute({{
        tool: tool,
        workingDirectory: d`.`,
        arguments: [
            Cmd.argument('/d'),
            Cmd.argument('/c'),
            Cmd.rawArgument('""'),
            Cmd.args(['echo', 'unsupported', '>', Artifact.none(p`obj/unsupported/output.txt`)]),
            Cmd.rawArgument('""'),
        ],
        outputs: [{{ kind: '{directoryKind}', directory: d`obj/unsupported` }}],
        {undeclaredReads}
    }});
    const unsupported = {assertedDependency};
    const selectedPath = p`obj/selected.txt`;
{CreateProcess("selected", "selectedPath", "'echo', 'selected', '>', Artifact.output(selectedPath)", dependencies: selectDependency ? "unsupported" : null, tags: "'selected'")}
    return [unsupported, selected];
");

            AddModule("DynamicGraphFilteredUnsupportedFeatures", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: !selectDependency);

            if (selectDependency)
            {
                AssertErrorEventLogged(PipEventId.ScheduleFailAddPipDynamicGraphUnsupportedFeature);
            }
            else
            {
                AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 1);
            }

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.Equal(!selectDependency, File.Exists(Path.Combine(objectDirectory, "selected.txt")));
            Assert.False(File.Exists(Path.Combine(objectDirectory, "unsupported", "output.txt")));
        }

        [Fact]
        public void ExistenceAssertionAfterProducerSelectionIsRejected()
        {
            ConfigureDynamicGraph();
            Configuration.Filter = "tag='selected'";
            ConfigureInMemoryCache(new TestCache());

            string spec = CreateSpec($@"
    const producer = Transformer.execute({{
        tool: tool,
        workingDirectory: d`.`,
        tags: ['selected'],
        arguments: [
            Cmd.argument('/d'),
            Cmd.argument('/c'),
            Cmd.rawArgument('""'),
            Cmd.args(['echo', 'output', '>', Artifact.none(p`obj/opaque/output.txt`)]),
            Cmd.rawArgument('""'),
        ],
        outputs: [d`obj/opaque`],
    }});
    const outputProbe = f`obj/opaque/output.txt`;
{WaitForFile("outputProbe")}
    return [producer.getOutputDirectory(d`obj/opaque`).assertExistence(r`output.txt`)];
");

            AddModule("DynamicGraphLateAssertion", ("spec.dsc", spec), placeInRoot: true);
            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(PipEventId.ScheduleFailAddPipDynamicGraphUnsupportedFeature);
            AssertErrorEventLogged(global::BuildXL.FrontEnd.Script.Tracing.LogEventId.FileNotFoundInStaticDirectory);
        }

        [Fact]
        public void LateChildrenOfFailedParentAreSkippedTransitively()
        {
            ConfigureDynamicGraph();
            Configuration.Schedule.StopOnFirstError = false;

            string spec = CreateSpec($@"
const parentPath = p`obj/failed-parent.txt`;
const childPath = p`obj/skipped-child.txt`;
const grandchildPath = p`obj/skipped-grandchild.txt`;
const parentProbe = f`obj/failed-parent.txt`;

{CreateProcess(
    "parent",
    "parentPath",
    "'echo', 'failed-parent', '>', Artifact.output(parentPath)",
    successExitCodes: "1")}

    // Admit the children only after the parent has run and produced its output.
{WaitForFile("parentProbe")}

    // The direct child must be skipped because its parent failed; the grandchild must then be skipped transitively.
{CreateProcess("child", "childPath", "'echo', 'child-ran', '>', Artifact.output(childPath)", dependencies: "parent")}
{CreateProcess(
    "grandchild",
    "grandchildPath",
    "'echo', 'grandchild-ran', '>', Artifact.output(grandchildPath)",
    dependencies: "child")}

    return [parent, child, grandchild];
");

            AddModule("DynamicGraphFailedParent", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(ProcessEventId.PipProcessError, count: 1);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.True(File.Exists(Path.Combine(objectDirectory, "failed-parent.txt")));
            Assert.False(File.Exists(Path.Combine(objectDirectory, "skipped-child.txt")));
            Assert.False(File.Exists(Path.Combine(objectDirectory, "skipped-grandchild.txt")));
        }

        [Fact]
        public void LateChildOfCompletedWriteFilePipExecutes()
        {
            ConfigureDynamicGraph();

            string spec = CreateSpec($@"
const parentPath = p`obj/write-file-parent.txt`;
const childPath = p`obj/write-file-child.txt`;
const parentProbe = f`obj/write-file-parent.txt`;

    const parent = Transformer.writeFile(parentPath, 'non-process-parent');

    // Ensure the non-process parent completes before its child is admitted.
{WaitForFile("parentProbe")}

{CreateProcess("child", "childPath", "'echo', 'child', '>', Artifact.output(childPath)", dependencies: "parent")}

    return [parent, child];
");

            AddModule("DynamicGraphWriteFileParent", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine();
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 1);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.Equal("non-process-parent", File.ReadAllText(Path.Combine(objectDirectory, "write-file-parent.txt")).Trim());
            Assert.Equal("child", File.ReadAllText(Path.Combine(objectDirectory, "write-file-child.txt")).Trim());
        }

        [Fact]
        public void HighFanInLateChildExecutesExactlyOnce()
        {
            const int ParentCount = 32;

            ConfigureDynamicGraph();

            string parentDeclarations = string.Join(
                Environment.NewLine,
                Enumerable.Range(0, ParentCount).Select(
                    i => $@"
const parent{i}Path = p`obj/fan-in-parent-{i}.txt`;
{CreateProcess($"parent{i}", $"parent{i}Path", $"'echo', 'parent-{i}', '>', Artifact.output(parent{i}Path)")}
"));
            string parentDependencies = string.Join(", ", Enumerable.Range(0, ParentCount).Select(i => $"parent{i}"));

            string spec = CreateSpec($@"
{parentDeclarations}

    const firstParentProbe = f`obj/fan-in-parent-0.txt`;
{WaitForFile("firstParentProbe")}

    const childPath = p`obj/fan-in-child.txt`;
{CreateProcess(
    "child",
    "childPath",
    "'echo', 'child', '>', Artifact.output(childPath)",
    dependencies: parentDependencies)}

    return [child];
");

            AddModule("DynamicGraphHighFanIn", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine();
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: ParentCount + 1);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.Equal("child", File.ReadAllText(Path.Combine(objectDirectory, "fan-in-child.txt")).Trim());
        }

        [Fact]
        public void FilterSchedulesMatchingPipAndItsDependencies()
        {
            ConfigureDynamicGraph();
            Configuration.Filter = "tag='selected'";

            string spec = CreateSpec($@"
const parentPath = p`obj/filter-parent.txt`;
const childPath = p`obj/filter-child.txt`;
const excludedPath = p`obj/filter-excluded.txt`;

{CreateProcess("parent", "parentPath", "'echo', 'parent', '>', Artifact.output(parentPath)")}
{CreateProcess("child", "childPath", "'type', Artifact.input(parent), '>', Artifact.output(childPath)", tags: "'selected'")}
{CreateProcess("excluded", "excludedPath", "'echo', 'excluded', '>', Artifact.output(excludedPath)", tags: "'excluded'")}

    return [parent, child, excluded];
");

            AddModule("DynamicGraphFilteredBuild", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine();
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 2);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.Equal("parent", File.ReadAllText(Path.Combine(objectDirectory, "filter-parent.txt")).Trim());
            Assert.Equal("parent", File.ReadAllText(Path.Combine(objectDirectory, "filter-child.txt")).Trim());
            Assert.False(File.Exists(Path.Combine(objectDirectory, "filter-excluded.txt")));
        }

        [Fact]
        public void FilterWithOrSchedulesEveryMatch()
        {
            ConfigureDynamicGraph();
            Configuration.Filter = "tag='first' or tag='second'";

            string spec = CreateSpec($@"
const firstPath = p`obj/or-first.txt`;
const secondPath = p`obj/or-second.txt`;
const otherPath = p`obj/or-other.txt`;

{CreateProcess("first", "firstPath", "'echo', 'first', '>', Artifact.output(firstPath)", tags: "'first'")}
{CreateProcess("second", "secondPath", "'echo', 'second', '>', Artifact.output(secondPath)", tags: "'second'")}
{CreateProcess("other", "otherPath", "'echo', 'other', '>', Artifact.output(otherPath)")}

    return [first, second, other];
");

            AddModule("DynamicGraphOrFilter", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine();
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 2);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.True(File.Exists(Path.Combine(objectDirectory, "or-first.txt")));
            Assert.True(File.Exists(Path.Combine(objectDirectory, "or-second.txt")));
            Assert.False(File.Exists(Path.Combine(objectDirectory, "or-other.txt")));
        }

        [Fact]
        public void FilterWithAndSchedulesOnlyPipsMatchingBothSides()
        {
            ConfigureDynamicGraph();
            Configuration.Filter = "tag='shared' and tag='narrow'";

            string spec = CreateSpec($@"
const bothPath = p`obj/and-both.txt`;
const sharedOnlyPath = p`obj/and-shared-only.txt`;

{CreateProcess("both", "bothPath", "'echo', 'both', '>', Artifact.output(bothPath)", tags: "'shared', 'narrow'")}
{CreateProcess("sharedOnly", "sharedOnlyPath", "'echo', 'shared', '>', Artifact.output(sharedOnlyPath)", tags: "'shared'")}

    return [both, sharedOnly];
");

            AddModule("DynamicGraphAndFilter", ("spec.dsc", spec), placeInRoot: true);
            ConfigureInMemoryCache(new TestCache());

            RunEngine();
            AssertInformationalEventLogged(SchedulerEventId.ProcessPipCacheMiss, count: 1);

            string objectDirectory = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);
            Assert.True(File.Exists(Path.Combine(objectDirectory, "and-both.txt")));
            Assert.False(File.Exists(Path.Combine(objectDirectory, "and-shared-only.txt")));
        }

        [Theory]
        [InlineData("~(tag='selected')")]
        [InlineData("dpc(tag='selected')")]
        [InlineData("requiredfor(tag='selected')")]
        public void UnsupportedFilterFailsBeforeDynamicExecutionStarts(string filter)
        {
            ConfigureDynamicGraph();
            Configuration.Filter = filter;

            string spec = CreateSpec($@"
const outputPath = p`obj/unsupported-filter.txt`;
{CreateProcess("process", "outputPath", "'echo', 'output', '>', Artifact.output(outputPath)", tags: "'selected'")}
    return [process];
");

            AddModule("DynamicGraphUnsupportedFilter", ("spec.dsc", spec), placeInRoot: true);

            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(EngineEventId.DynamicGraphConfigurationIncompatible);
        }

        private string CreateSpec(string body)
        {
            return $@"
import {{Artifact, Cmd, Transformer}} from 'Sdk.Transformers';

const tool = {GetOsShellCmdToolDefinition()};

export const outputs = (() => {{
{body}
}})();
";
        }

        private static string CreateProcess(
            string pipName,
            string outputPath,
            string commandArguments,
            string dependencies = null,
            string successExitCodes = null,
            bool allowUndeclaredSourceReads = false,
            string tags = null,
            bool mayCreatePips = false,
            string environmentVariables = null,
            string retryExitCodes = null,
            string tempDirectory = null,
            bool requiresAdmin = false)
        {
            string dependenciesProperty = dependencies == null
                ? string.Empty
                : $"        dependencies: [{dependencies}],{Environment.NewLine}";
            string successExitCodesProperty = successExitCodes == null
                ? string.Empty
                : $"        successExitCodes: [{successExitCodes}],{Environment.NewLine}";
            string allowUndeclaredSourceReadsProperty = allowUndeclaredSourceReads
                ? $"        allowUndeclaredSourceReads: true,{Environment.NewLine}"
                : string.Empty;
            string tagsProperty = tags == null
                ? string.Empty
                : $"        tags: [{tags}],{Environment.NewLine}";
            string environmentVariablesProperty = environmentVariables == null
                ? string.Empty
                : $"        environmentVariables: [{environmentVariables}],{Environment.NewLine}";
            string retryExitCodesProperty = retryExitCodes == null
                ? string.Empty
                : $"        retryExitCodes: [{retryExitCodes}],{Environment.NewLine}";
            string tempDirectoryProperty = tempDirectory == null
                ? string.Empty
                : $"        tempDirectory: {tempDirectory},{Environment.NewLine}";
            string privilegeLevelProperty = requiresAdmin
                ? $"        privilegeLevel: 'admin',{Environment.NewLine}"
                : string.Empty;

            return $@"    const {pipName} = Transformer.execute({{
        tool: tool,
        mayCreatePips: {(mayCreatePips ? "true" : "false")},
        workingDirectory: d`.`,
        arguments: [
            Cmd.argument('/d'),
            Cmd.argument('/c'),
            Cmd.rawArgument('""'),
            Cmd.args([{commandArguments}]),
            Cmd.rawArgument('""'),
        ],
{dependenciesProperty}{successExitCodesProperty}{allowUndeclaredSourceReadsProperty}{tagsProperty}{environmentVariablesProperty}{retryExitCodesProperty}{tempDirectoryProperty}{privilegeLevelProperty}    }}).getOutputFile({outputPath});
";
        }

        private static string WaitForFile(string path)
        {
            return $@"    while (!File.exists({path})) {{
        Debug.sleep(100);
    }}";
        }

        private void ConfigureDynamicGraph()
        {
            IgnoreWarnings();

            Configuration.Engine.UnsafeEnableDynamicGraph = true;
            Configuration.Schedule.IncrementalScheduling = false;
            Configuration.Cache.CacheGraph = false;
            EnableTestSleepAmbient();
        }

        /// <summary>
        /// The 'sleep' ambient function is implemented but it is intentionally not public. This method enables the ambient for testing purposes.
        /// </summary>
        private void EnableTestSleepAmbient()
        {
            string sourcePrelude = Path.Combine(GetTestExecutionLocation(), "Sdk", "Prelude");
            string testPrelude = Path.Combine(TestRoot, "TestPrelude");
            Directory.CreateDirectory(testPrelude);

            foreach (string sourceFile in Directory.GetFiles(sourcePrelude, "*.dsc"))
            {
                File.Copy(sourceFile, Path.Combine(testPrelude, Path.GetFileName(sourceFile)));
            }

            File.AppendAllText(
                Path.Combine(testPrelude, "Prelude.Debug.dsc"),
                Environment.NewLine + "namespace Debug { export declare function sleep(milliseconds: number): void; }");

            var sdkResolver = (SourceResolverSettings)Configuration.Resolvers[1];
            var sdkModules = new List<DiscriminatingUnion<AbsolutePath, IInlineModuleDefinition>>(sdkResolver.Modules)
            {
                [0] = new DiscriminatingUnion<AbsolutePath, IInlineModuleDefinition>(
                    AbsolutePath.Create(Context.PathTable, Path.Combine(testPrelude, "package.config.dsc"))),
            };

            sdkResolver.Modules = sdkModules;
        }
    }
}
