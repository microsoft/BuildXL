// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using Xunit;
using LogEventId = global::BuildXL.FrontEnd.MsBuild.Tracing.LogEventId;

namespace Test.BuildXL.FrontEnd.MsBuild
{
    /// <summary>
    /// The MSBuild resolver exposes the outputs of the scheduled project instances as values that other resolvers can consume
    /// </summary>
    [Trait("Category", "MsBuildExportsTests")]
    public sealed class MsBuildExportsTests : MsBuildPipExecutionTestBase
    {
        private static readonly string s_productProject = R("src", "product", "Foo.proj");
        private static readonly string s_testsProject = R("src", "tests", "FooTests.proj");
        private static readonly string s_legacyProject = R("src", "legacy", "Foo.proj");

        public MsBuildExportsTests(ITestOutputHelper output)
            : base(output)
        {
        }

        /// <summary>
        /// We just need the engine to schedule pips
        /// </summary>
        protected override EnginePhases Phase => EnginePhases.Schedule;

        [Theory]
        [InlineData("[{symbolName: undefined, content: []}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{symbolName: 'dup', content: []}, {symbolName: 'dup', content: []}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{symbolName: 'some.namespace', content: ['A']}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{symbolName: 'test', content: ['']}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{symbolName: 'test', content: [{targetRegex: 'Build'}]}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{symbolName: 'test', content: [{projectNameRegex: '(unbalanced'}]}]", LogEventId.InvalidRegexInProjectSelector)]
        [InlineData("[{symbolName: 'all', content: ['A']}]", LogEventId.SpecifiedExportIsAReservedName)]
        [InlineData("[{symbolName: 'qualifier', content: ['A']}]", LogEventId.SpecifiedExportIsAReservedName)]
        public void InvalidExportsSettingsAreFlagged(string exports, LogEventId expectedError)
        {
            var config = Build(exports: exports)
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfig(config);

            Assert.False(result.IsSuccess);
            AssertErrorEventLogged(expectedError);
        }

        [Theory]
        [InlineData("'non-existent'", false)]
        [InlineData("{projectName: 'A', targets: ['non-existent']}", false)]
        [InlineData("{projectNameRegex: 'non-existent'}", false)]
        [InlineData("{projectPathRegex: '^non-existent/'}", false)]
        [InlineData("{projectNameRegex: 'A', targetRegex: '^non-existent$'}", false)]
        [InlineData("'non-existent'", true)]
        [InlineData("{projectNameRegex: 'A', targetRegex: '^non-existent$'}", true)]
        public void SelectorsThatMatchNothingAreFlaggedUnlessAllowed(string selector, bool allowEmpty)
        {
            var config = Build(exports: $"[{{symbolName: 'test', content: [{selector}], allowEmpty: {(allowEmpty ? "true" : "false")}}}]")
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfig(config);

            Assert.Equal(allowEmpty, result.IsSuccess);
            if (!allowEmpty)
            {
                AssertErrorEventLogged(LogEventId.SpecifiedProjectForExportDoesNotExist);
                AssertErrorEventLogged(global::BuildXL.FrontEnd.Core.Tracing.LogEventId.CannotBuildWorkspace);
            }
        }

        [Theory]
        // Names are matched case insensitively. Two projects with the same name are both selected, each one under the path of its project file
        [InlineData("'Foo'", "src/legacy/Foo.proj,src/product/Foo.proj", 2)]
        [InlineData("'fOO'", "src/legacy/Foo.proj,src/product/Foo.proj", 2)]
        [InlineData("{projectName: 'FooTests', targets: ['Build']}", "src/tests/FooTests.proj", 1)]
        // Paths can be used to disambiguate projects with the same name
        [InlineData("{projectPathRegex: '^src/product/'}", "src/product/Foo.proj", 1)]
        // Regular expressions are matched case insensitively, like names
        [InlineData("{projectNameRegex: '^foo$'}", "src/legacy/Foo.proj,src/product/Foo.proj", 2)]
        [InlineData("{projectPathRegex: '^SRC/PRODUCT/', targetRegex: '^build$'}", "src/product/Foo.proj", 1)]
        [InlineData("{projectNameRegex: '^Foo'}", "src/legacy/Foo.proj,src/product/Foo.proj,src/tests/FooTests.proj", 3)]
        [InlineData("{projectNameRegex: '.*', targetRegex: '^Build$'}", "dirs.proj,src/legacy/Foo.proj,src/product/Foo.proj,src/tests/FooTests.proj", 4)]
        // A project instance selected multiple times is exposed once
        [InlineData("'Foo', {projectNameRegex: '^Foo'}", "src/legacy/Foo.proj,src/product/Foo.proj,src/tests/FooTests.proj", 3)]
        public void SelectedProjectsAreExposed(string selectors, string expectedPaths, int expectedInstances)
        {
            // The keys are sorted so the exposed value is stable
            var paths = expectedPaths.Split(',');
            var keyAssertions = string.Join(Environment.NewLine, paths.Select((path, i) => $"const key{i} = Contract.assert(keys[{i}] === p`{path}`, \"Unexpected key {i}\");"));

            var config = Build(exports: $"[{{symbolName: 'selected', content: [{selectors}]}}]", siblingResolver: DScriptConsumerResolver)
                .AddSpec("dirs.proj", CreateDirsProject(s_productProject, s_testsProject, s_legacyProject))
                .AddSpec(s_productProject, CreateWriteFileTestProject("Foo.txt"))
                .AddSpec(s_testsProject, CreateWriteFileTestProject("FooTests.txt", projectReference: s_productProject))
                .AddSpec(s_legacyProject, CreateWriteFileTestProject("LegacyFoo.txt"))
                .AddSpec(R(DScriptConsumerSpec), $@"
import * as test from ""Test"";

const keys = test.selected.keys();
const assertion1 = Contract.assert(keys.length === {paths.Length}, ""Unexpected number of keys: "" + keys.length);
{keyAssertions}

const instances = test.selected.values().mapMany(instancesOfProject => instancesOfProject);
const assertion2 = Contract.assert(instances.length === {expectedInstances}, ""Unexpected number of instances: "" + instances.length);
")
                .PersistSpecsAndGetConfiguration();

            Assert.True(RunEngineWithConfig(config).IsSuccess);
        }

        [Fact]
        public void ExportsSpecDoesNotConflictWithSpecsOfOtherResolvers()
        {
            // Other resolvers can own a spec called 'exports.dsc' under the same root (e.g. JavaScript resolvers add one), and a spec can only belong to a single module
            var config = Build(siblingResolver: @"
{
    name: ""SiblingDScript"",
    kind: ""DScript"",
    modules: [
        {moduleName: ""other"", projects: [f`exports.dsc`]}
    ]
}")
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .AddSpec(R("exports.dsc"), "const x = 1;")
                .PersistSpecsAndGetConfiguration();

            Assert.True(RunEngineWithConfig(config).IsSuccess);
        }

        [Fact]
        public void ExportsAreDistinctForResolversSharingARoot()
        {
            var useDotNetCore = !OperatingSystemHelper.IsWindowsOS;
            var msBuildPath = useDotNetCore ? RelativePathToDotnetCoreMSBuild : RelativePathToFullframeworkMSBuild;
            var dotNetSettings = useDotNetCore
                ? $"msBuildRuntime: 'DotNetCore', dotNetSearchLocations: [d`{TestDeploymentDir}/{RelativePathToDotnetExe}`],"
                : string.Empty;

            // The two module names used to map to the same spec path on Windows, and the consumer owns the first module's old path.
            var config = Build(
                    filenameEntryPoint: "A.proj",
                    exports: "[{symbolName: 'selected', content: ['A']}]",
                    siblingResolver: $@"
{{
    kind: 'MsBuild',
    moduleName: 'TEST',
    root: d`.`,
    fileNameEntryPoints: [r`B.proj`],
    msBuildSearchLocations: [d`{TestDeploymentDir}/{msBuildPath}`],
    {dotNetSettings}
    environment: Map.empty<string, string>(),
    allowProjectsToNotSpecifyTargetProtocol: true,
    useManagedSharedCompilation: false,
    exports: [{{symbolName: 'selected', content: ['B']}}],
}},
{{kind: 'DScript', modules: [{{moduleName: 'consumer', projects: [f`Test.exports.dsc`]}}]}}")
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .AddSpec(R("B.proj"), CreateHelloWorldProject())
                .AddSpec(R("Test.exports.dsc"), @"
import * as first from ""Test"";
import * as second from ""TEST"";

const firstExport = Contract.assert(first.selected.count() === 1 && first.selected.keys()[0] === p`A.proj`);
const secondExport = Contract.assert(second.selected.count() === 1 && second.selected.keys()[0] === p`B.proj`);
")
                .PersistSpecsAndGetConfiguration();

            Assert.True(RunEngineWithConfig(config).IsSuccess);
        }

        [Fact]
        public void WholeBuildAndSelectedProjectsCanBeConsumed()
        {
            // A release build of a product project and the test project that references it. Building the test project does not execute any tests.
            // The built-in 'all' value exposes both projects, while a selected value can expose just the product
            var testsProject = $@"<?xml version='1.0' encoding='utf-8'?>
<Project xmlns='http://schemas.microsoft.com/developer/msbuild/2003'>
    <ItemGroup>
        <ProjectReference Include='{Path.Combine(SourceRoot, s_productProject)}'/>
    </ItemGroup>
    <Target Name='Build'/>
    <Target Name='Test'/>
</Project>";

            var config = Build(
                    filenameEntryPoint: "src/tests/FooTests.proj",
                    exports: "[{symbolName: 'product', content: ['Foo']}]",
                    siblingResolver: DScriptConsumerResolver)
                .AddSpec(s_productProject, CreateWriteFileTestProject("Foo.txt"))
                .AddSpec(s_testsProject, testsProject)
                // The explicit type annotations validate that the type checker accepts the declared type of the exported values
                .AddSpec(R(DScriptConsumerSpec), @"
import * as test from ""Test"";

const all : Map<Path, MsBuildProjectInstance[]> = test.all;
const assertion1 = Contract.assert(all.count() === 2);
const assertion2 = Contract.assert(test.product.count() === 1 && test.product.keys()[0] === p`src/product/Foo.proj`);

const foo : MsBuildProjectInstance = all.get(p`src/product/Foo.proj`)[0];
const fooTests : MsBuildProjectInstance = all.get(p`src/tests/FooTests.proj`)[0];

// Instances are labeled with the qualifier they were scheduled for and their global properties
const assertion3 = Contract.assert(foo.requestedQualifier.get(""configuration"") === ""release"");
const assertion4 = Contract.assert(fooTests.globalProperties.get(""Configuration"") === ""release"");

// The test project builds, but its tests are not executed
const assertion5 = Contract.assert(fooTests.targets.indexOf(""Build"") >= 0 && fooTests.targets.indexOf(""Test"") < 0);

const outputs : OpaqueDirectory[] = foo.outputs.getOutputDirectories();
const assertion6 = Contract.assert(outputs.length > 0 && typeof(outputs[0]) === 'SharedOpaqueDirectory');
")
                .PersistSpecsAndGetConfiguration();

            ((StartupConfiguration)config.Startup).QualifierIdentifiers = new List<string> { "configuration=release" };

            Assert.True(RunEngineWithConfig(config).IsSuccess);
        }
    }
}
