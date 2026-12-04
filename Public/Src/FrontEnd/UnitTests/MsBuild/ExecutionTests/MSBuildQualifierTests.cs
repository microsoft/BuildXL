// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BuildXL.Pips.Graph;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Configuration;
using TypeScript.Net.Extensions;
using Xunit;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Engine;

namespace Test.BuildXL.FrontEnd.MsBuild
{
    public sealed class MsBuildQualifierTests : MsBuildPipExecutionTestBase
    {
        public MsBuildQualifierTests(ITestOutputHelper output)
            : base(output)
        {
        }

        /// <summary>
        /// We just need the engine to schedule pips
        /// </summary>
        protected override EnginePhases Phase => EnginePhases.Schedule;

        [Fact]
        public void EachRequestedQualifierIsHonored()
        {
            var config = Build()
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfigAndRequestedQualifiers(config, new List<string> { "configuration=debug", "configuration=release" });

            // We should find two scheduled processes, one for debug the other one for release
            var processes = result.EngineState.PipGraph.RetrievePipsOfType(PipType.Process);
            Assert.Equal(2, processes.Count());

            Assert.Equal(1, processes.Where(process => ProcessContainsArguments((Process)process, "/p:configuration=\"debug\"")).Count());
            Assert.Equal(1, processes.Where(process => ProcessContainsArguments((Process)process, "/p:configuration=\"release\"")).Count());
        }

        [Fact]
        public void DependenciesHonorRequestedQualifiers()
        {
            var config = Build("fileNameEntryPoints: [r`B.proj`]")
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .AddSpec(R("B.proj"), CreateWriteFileTestProject("out.txt", "A.proj"))
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfigAndRequestedQualifiers(config, new List<string> { "configuration=debug", "configuration=release" });

            // We should find four scheduled processes: A and B with debug and release versions
            var processes = result.EngineState.PipGraph.RetrievePipsOfType(PipType.Process);
            Assert.Equal(4, processes.Count());

            var pathToProjA = config.Layout.SourceDirectory.Combine(PathTable, "A.proj").ToString(PathTable);
            var pathToProjB = config.Layout.SourceDirectory.Combine(PathTable, "B.proj").ToString(PathTable);

            var projADebug = processes.Single(process => ProcessContainsArguments((Process)process, "/p:configuration=\"debug\"", pathToProjA));
            var projARelease = processes.Single(process => ProcessContainsArguments((Process)process, "/p:configuration=\"release\"", pathToProjA));
            var projBDebug = processes.Single(process => ProcessContainsArguments((Process)process, "/p:configuration=\"debug\"", pathToProjB));
            var projBRelease = processes.Single(process => ProcessContainsArguments((Process)process, "/p:configuration=\"release\"", pathToProjB));

            // The B -> A relationship should be reflected on each version of the qualifier, such that BDebug -> ADebug and BRelease -> ARelease
            Assert.True(result.EngineState.PipGraph.IsReachableFrom(projADebug.PipId.ToNodeId(), projBDebug.PipId.ToNodeId()));
            Assert.True(result.EngineState.PipGraph.IsReachableFrom(projARelease.PipId.ToNodeId(), projBRelease.PipId.ToNodeId()));
        }

        [Fact]
        public void ExportedValuesAreLabeledWithTheirQualifier()
        {
            // The same project is scheduled once per requested qualifier. A sibling DScript resolver that doesn't declare any qualifier consumes the exported value
            // and has to be able to tell the project instances apart
            var config = Build(exports: "[{symbolName: 'projects', content: ['A']}]", siblingResolver: DScriptConsumerResolver)
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .AddSpec(R(DScriptConsumerSpec), @"
import * as test from ""Test"";

const instances = test.projects.get(p`A.proj`);
const assertion1 = Contract.assert(instances.length === 2);

const debug = instances.filter(instance => instance.requestedQualifier.get(""configuration"") === ""debug"");
const release = instances.filter(instance => instance.requestedQualifier.get(""configuration"") === ""release"");
const assertion2 = Contract.assert(debug.length === 1 && release.length === 1);

// The global properties of an instance include the ones of its qualifier
const assertion3 = Contract.assert(debug[0].globalProperties.get(""configuration"") === ""debug"");
const assertion4 = Contract.assert(release[0].globalProperties.get(""configuration"") === ""release"");

// Each instance exposes the outputs of its own pip
const assertion5 = Contract.assert(debug[0].outputs.getOutputDirectories().length > 0);
const assertion6 = Contract.assert(release[0].outputs.getOutputDirectories().length > 0);

// The built-in 'all' value contains the same instances
const assertion7 = Contract.assert(test.all.get(p`A.proj`).length === 2);
")
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfigAndRequestedQualifiers(config, new List<string> { "configuration=debug", "configuration=release" });
            Assert.True(result.IsSuccess);

            // Consuming the exports does not schedule anything: there is exactly one process per requested qualifier
            Assert.Equal(2, result.EngineState.PipGraph.RetrievePipsOfType(PipType.Process).Count());
        }

        #region Helper

        private BuildXLEngineResult RunEngineWithConfigAndRequestedQualifiers(ICommandLineConfiguration config, List<string> requestedQualifiers)
        {
            ((StartupConfiguration)config.Startup).QualifierIdentifiers = requestedQualifiers;
            return RunEngineWithConfig(config);
        }

        private bool ProcessContainsArguments(Process process, params string[] arguments)
        {
            var processArguments = RetrieveProcessArguments(process);
            return arguments.All(contained => processArguments.Contains(contained));
        }

        #endregion

    }
}