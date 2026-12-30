// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Threading.Tasks;
using BuildXL.Engine;
using BuildXL.Engine.Cache;
using BuildXL.Engine.Cache.Artifacts;
using BuildXL.Engine.Cache.Fingerprints.TwoPhase;
using BuildXL.FrontEnd.Core;
using BuildXL.FrontEnd.Script;
using BuildXL.FrontEnd.Script.Evaluator;
using BuildXL.FrontEnd.Sdk;
using BuildXL.PipGraphFragmentGenerator;
using BuildXL.Pips.Builders;
using BuildXL.Pips.Filter;
using BuildXL.Pips.Operations;
using BuildXL.Scheduler.Graph;
using BuildXL.Storage;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Core;
using Xunit;
using LogEventId = BuildXL.Engine.Tracing.LogEventId;
using FrontEndCoreLogEventId = BuildXL.FrontEnd.Core.Tracing.LogEventId;
using FrontEndCoreLogger = BuildXL.FrontEnd.Core.Tracing.Logger;
using ScriptLogger = BuildXL.FrontEnd.Script.Tracing.Logger;

namespace Test.BuildXL.Engine
{
    public class CredentialScanLifecycleTests : BaseEngineTest
    {
        public CredentialScanLifecycleTests(ITestOutputHelper output) : base(output)
        {
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task CallerFinishesTrackingOrDisposesScanner(bool dynamicGraph, bool finishTracking)
        {
            SetConfig();
            Configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph;
            Configuration.FrontEnd.EnableCredScan = true;
            Configuration.Startup.Properties["LifecycleParameter"] = "tracked-value";
            AddModule("Test", ("spec.dsc", @"export const value = Environment.getStringValue(""LifecycleParameter"");"));
            BuildXLEngine.PopulateLoggingAndLayoutConfiguration(Configuration, Context.PathTable, bxlExeLocation: null, inTestMode: true);

            var frontEndContext = new FrontEndContext(Context, LoggingContext, FileSystem, Configuration.FrontEnd);
            var statistics = new FrontEndStatistics();
            var factory = FrontEndFactory.CreateInstanceForTesting(
                () => new ConfigurationProcessor(statistics, ScriptLogger.CreateLoggerWithTracking()),
                new DScriptFrontEnd(statistics));
            using IFrontEndController controller = new FrontEndHostController(
                factory,
                new EvaluationScheduler(degreeOfParallelism: 1),
                new ModuleRegistry(Context.SymbolTable),
                statistics,
                FrontEndCoreLogger.CreateLogger(),
                collector: null,
                collectMemoryAsSoonAsPossible: false);
            controller.InitializeHost(frontEndContext, Configuration);
            var configurationEngine = new BasicFrontEndEngineAbstraction(Context.PathTable, FileSystem, Configuration);
            Assert.True(configurationEngine.TryPopulateWithDefaultMountsTable(LoggingContext, Context, Configuration, Configuration.Startup.Properties));
            var config = controller.ParseConfig(configurationEngine, Configuration);
            Assert.NotNull(config);
            var mounts = MountsTable.CreateAndRegister(LoggingContext, Context, config, Configuration.Startup.Properties);
            using var engine = new FrontEndEngineImplementation(
                LoggingContext, Context.PathTable, config, Configuration.Startup, mounts,
                InputTracker.CreateDisabledTracker(LoggingContext), null,
                () => FileContentTable.CreateStub(LoggingContext), 5000, false, controller);
            var graph = new PipGraphFragmentBuilder(Context, config, mounts.MountPathExpander);
            using var cache = new EngineCache(new InMemoryArtifactContentCache(), new EmptyTwoPhaseFingerprintStore());

            Assert.True(controller.PopulateGraph(
                Task.FromResult<Possible<EngineCache>>(cache), graph, engine,
                EvaluationFilter.Empty, config, Configuration.Startup));
            AssertVerboseEventLogged(LogEventId.EnvironmentVariablesImpactingBuild, count: 0);
            AssertVerboseEventLogged(LogEventId.MountsImpactingBuild, count: 0);

            var variables = ReadOnlyArray<EnvironmentVariable>.FromWithoutCopy(new EnvironmentVariable(
                StringId.Create(Context.StringTable, "CreatorParameter"),
                PipDataBuilder.CreatePipData(Context.StringTable, " ", PipDataFragmentEscaping.CRuntimeArgumentRules, "creator-value")));
            if (!(frontEndContext.CredentialScanner is NoOpCredentialScanner))
            {
                Assert.Equal(CredentialScanOutcome.Succeeded,
                    await frontEndContext.CredentialScanner.PostEnvVarsForProcessingAsync(null, variables));
            }

            if (finishTracking)
            {
                engine.FinishTrackingBuildParameters();
            }

            var completedResult = finishTracking ? controller.CredentialScanResult : null;
            engine.Dispose();
            Assert.False(controller.CredentialScanResult.CredentialDetected);
            if (finishTracking)
            {
                Assert.Same(completedResult, controller.CredentialScanResult);
            }

            if (!(frontEndContext.CredentialScanner is NoOpCredentialScanner))
            {
                Assert.Equal(CredentialScanOutcome.Failed,
                    await frontEndContext.CredentialScanner.PostEnvVarsForProcessingAsync(null, variables));
            }

            AssertVerboseEventLogged(LogEventId.EnvironmentVariablesImpactingBuild, count: finishTracking ? 1 : 0);
            AssertVerboseEventLogged(LogEventId.MountsImpactingBuild, count: finishTracking ? 1 : 0);
            if (finishTracking)
            {
                Assert.Equal("tracked-value", engine.ComputeEnvironmentVariablesImpactingBuild()["LifecycleParameter"].Value);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FragmentGeneratorCompletesScanAndLogsParameters(bool evaluationSucceeds)
        {
            SetConfig();
            Configuration.FrontEnd.EnableCredScan = false;
            Configuration.Startup.Properties["LifecycleParameter"] = "tracked-value";
            AddModule("Test", ("spec.dsc", evaluationSucceeds
                ? @"export const value = Environment.getStringValue(""LifecycleParameter"");"
                : @"export const value: number = ""wrong type"";"));

            Assert.Equal(evaluationSucceeds, PipGraphFragmentGenerator.TryGeneratePipGraphFragment(
                LoggingContext, Context.PathTable, Configuration, new PipGraphFragmentGeneratorConfiguration()));
            if (!evaluationSucceeds)
            {
                AssertErrorEventLogged(FrontEndCoreLogEventId.CheckerError);
                AssertErrorEventLogged(FrontEndCoreLogEventId.CannotBuildWorkspace);
            }

            AssertVerboseEventLogged(LogEventId.EnvironmentVariablesImpactingBuild, count: evaluationSucceeds ? 1 : 0);
            AssertVerboseEventLogged(LogEventId.MountsImpactingBuild, count: evaluationSucceeds ? 1 : 0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EngineOwnsCompletionAndLogsParameters(bool dynamicGraph)
        {
            Configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph;
            Configuration.Schedule.IncrementalScheduling = false;
            Configuration.Cache.CacheGraph = false;
            AddModule("Test", ("spec.dsc", @"export const value = ""evaluated"";"));

            RunEngine();
            AssertVerboseEventLogged(LogEventId.EnvironmentVariablesImpactingBuild, count: 1);
            AssertVerboseEventLogged(LogEventId.MountsImpactingBuild, count: 1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EngineCompletesOnAnalysisFailureWithoutLoggingPartialParameters(bool dynamicGraph)
        {
            Configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph;
            Configuration.Schedule.IncrementalScheduling = false;
            Configuration.Cache.CacheGraph = false;
            Configuration.FrontEnd.EnableCredScan = true;
            AddModule("Test", ("spec.dsc", @"export const value: number = ""wrong type"";"));

            RunEngine(expectSuccess: false);
            AssertErrorEventLogged(FrontEndCoreLogEventId.CheckerError);
            AssertErrorEventLogged(FrontEndCoreLogEventId.CannotBuildWorkspace);
            AssertVerboseEventLogged(LogEventId.EnvironmentVariablesImpactingBuild, count: 0);
            AssertVerboseEventLogged(LogEventId.MountsImpactingBuild, count: 0);
        }
    }
}
