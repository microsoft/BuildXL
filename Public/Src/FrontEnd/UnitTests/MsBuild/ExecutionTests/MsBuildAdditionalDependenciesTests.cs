// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using BuildXL.Pips.Graph;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using Test.BuildXL.EngineTestUtilities;
using Xunit;
using CoreLogEventId = global::BuildXL.FrontEnd.Core.Tracing.LogEventId;
using EvaluationScheduler = global::BuildXL.FrontEnd.Core.EvaluationScheduler;
using LogEventId = global::BuildXL.FrontEnd.MsBuild.Tracing.LogEventId;
using ScriptLogEventId = global::BuildXL.FrontEnd.Script.Tracing.LogEventId;

namespace Test.BuildXL.FrontEnd.MsBuild
{
    /// <summary>
    /// MSBuild projects can declare files and directories that other resolvers produce as inputs
    /// </summary>
    [Trait("Category", "MsBuildAdditionalDependenciesTests")]
    public sealed class MsBuildAdditionalDependenciesTests : MsBuildPipExecutionTestBase
    {
        // A sibling resolver that produces a file and a directory for the MSBuild projects to consume
        private const string GeneratorResolver = @"
{
    kind: ""DScript"",
    modules: [
        {moduleName: ""Generator"", projects: [f`generator.dsc`]}
    ]
}";

        private const string GeneratorSpecName = "generator.dsc";
        private const string DirectFileName = "direct.txt";

        public MsBuildAdditionalDependenciesTests(ITestOutputHelper output)
            : base(output)
        {
        }

        private static string GeneratorSpec(string content) => $@"
@@public export const generatedFile = Transformer.writeAllText(p`gen/file.txt`, '{content}');

const fileInDirectory = Transformer.writeAllText(p`gen/dir/file.txt`, '{content}');
@@public export const generatedDirectory = Transformer.sealPartialDirectory(d`gen/dir`, [fileInDirectory]);

@@public export const generatedAll = [generatedFile, generatedDirectory];";

        /// <summary>
        /// Sets the content of everything the generator produces, and of the source file that is not produced by any resolver
        /// </summary>
        private void SetContent(string content)
        {
            File.WriteAllText(Path.Combine(SourceRoot, GeneratorSpecName), GeneratorSpec(content));
            File.WriteAllText(Path.Combine(SourceRoot, DirectFileName), content);
        }

        [Theory]
        [InlineData("[{dependencies: undefined, dependents: ['A']}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{dependencies: [], dependents: undefined}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{dependencies: [], dependents: ['']}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{dependencies: [], dependents: [{projectNameRegex: '(unbalanced'}]}]", LogEventId.InvalidRegexInProjectSelector)]
        // Each expression has to be a single expression, since it becomes a declaration of a generated spec
        [InlineData("[{dependencies: [{expression: \"f`direct.txt`;\"}, {expression: \"f`direct.txt`\"}], dependents: ['A']}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{dependencies: [{expression: \"f`direct.txt`); const other = (f`direct.txt`\"}], dependents: ['A']}]", LogEventId.InvalidResolverSettings)]
        [InlineData("[{dependencies: [{expression: \"f`direct.txt`), other: File = (f`direct.txt`\"}], dependents: ['A']}]", LogEventId.InvalidResolverSettings)]
        public void InvalidAdditionalDependenciesAreFlagged(string additionalDependencies, LogEventId expectedError)
        {
            var config = Build(additionalDependencies: additionalDependencies)
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfig(config);

            Assert.False(result.IsSuccess);
            AssertErrorEventLogged(expectedError);
        }

        [Fact]
        public void LazyExpressionsAreTypeChecked()
        {
            // The expression has to evaluate to a file, a static directory or an array of them
            var config = Build(additionalDependencies: "[{dependencies: [{expression: 'true'}], dependents: ['A']}]")
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfig(config);

            Assert.False(result.IsSuccess);
            AllowErrorEventLoggedAtLeastOnce(CoreLogEventId.CheckerError);
            AllowErrorEventLoggedAtLeastOnce(CoreLogEventId.CannotBuildWorkspace);
        }

        [Fact]
        public void ExpressionsThatEvaluateToUndefinedAreIgnoredWithAWarning()
        {
            var config = Build(additionalDependencies: "[{dependencies: [{expression: 'undefined'}], dependents: ['A']}]")
                .AddSpec(R("A.proj"), CreateWriteFileTestProject("a.txt"))
                .PersistSpecsAndGetConfiguration();

            var result = RunEngineWithConfig(config);

            Assert.True(result.IsSuccess);
            AssertWarningEventLogged(LogEventId.AdditionalDependencyEvaluatedToUndefined);
        }

        [Fact]
        public void UnusedAdditionalDependenciesAreNotEvaluated()
        {
            // Dependencies whose dependents selector matches no schedulable project (either no match or a project with no targets to execute)
            // must not be evaluated or log warnings, while matched dependencies in the same resolver are still evaluated normally.
            var mainProject = @"<Project>
    <ItemGroup>
        <ProjectReferenceTargets Include=""Build"" Targets=""""/>
        <ProjectReference Include=""Skipped.proj""/>
    </ItemGroup>
    <Target Name=""Build""/>
</Project>";

            var skippedProject = @"<Project>
    <ItemGroup>
        <ProjectReferenceTargets Include=""Build"" Targets=""""/>
    </ItemGroup>
    <Target Name=""Build""/>
</Project>";

            var config = Build(
                    filenameEntryPoint: "A.proj",
                    additionalDependencies: "[" +
                        "{dependencies: [{expression: \"Contract.fail('unmatched')\"}, {expression: 'undefined'}], dependents: ['NonExistent']}," +
                        "{dependencies: [{expression: \"Contract.fail('empty targets')\"}], dependents: ['Skipped']}," +
                        "{dependencies: [{expression: \"f`direct.txt`\"}], dependents: ['A']}" +
                    "]")
                .AddSpec(R("A.proj"), mainProject)
                .AddSpec(R("Skipped.proj"), skippedProject)
                .PersistSpecsAndGetConfiguration();

            File.WriteAllText(Path.Combine(SourceRoot, DirectFileName), "content");

            var result = RunEngineWithConfig(config);

            Assert.True(result.IsSuccess);
            AssertWarningEventLogged(LogEventId.AdditionalDependencyEvaluatedToUndefined, count: 0);
            AssertVerboseEventLogged(LogEventId.ProjectWithEmptyTargetsIsNotScheduled);
            Assert.True(HasInput(RetrieveProcess(result.EngineState.PipGraph, "A.proj"), Path.Combine(SourceRoot, DirectFileName)));
        }

        [Fact]
        public void LazyExpressionsAreEvaluatedWithTheBuildScheduler()
        {
            // A failing expression cancels the scheduler it runs on if the build is configured to stop at the first failure. That has to be the scheduler of the build,
            // which is the one that build cancellation reaches, and never the process-wide default one.
            var config = Build(additionalDependencies: "[{dependencies: [{expression: \"Contract.fail('boom')\"}], dependents: ['A']}]")
                .AddSpec(R("A.proj"), CreateHelloWorldProject())
                .PersistSpecsAndGetConfiguration();

            ((CommandLineConfiguration)config).FrontEnd.CancelEvaluationOnFirstFailure = true;

            var result = RunEngineWithConfig(config);

            Assert.False(result.IsSuccess);
            AssertErrorEventLogged(ScriptLogEventId.ContractFail);
            // The cancellation is observed by whatever else the build is still evaluating, so this is not always logged
            AllowErrorEventMaybeLogged(ScriptLogEventId.EvaluationCanceled);
            Assert.False(EvaluationScheduler.Default.CancellationToken.IsCancellationRequested);
        }

        [Theory]
        [InlineData("{expression: \"importFrom('Generator').generatedFile\"}", "gen/file.txt", "gen/file.txt")]
        [InlineData("{expression: \"importFrom('Generator').generatedDirectory\"}", "gen/dir/file.txt", "gen/dir")]
        // An array, like the exports of other resolvers, adds all of its elements
        [InlineData("{expression: \"importFrom('Generator').generatedAll\"}", "gen/file.txt", "gen/file.txt;gen/dir")]
        // A file that the configuration already knows, directly or through a lazy expression. Relative paths in lazy expressions are relative to the root of the resolver.
        [InlineData("f`direct.txt`", "direct.txt", "direct.txt")]
        [InlineData("{expression: \"f`direct.txt`\"}", "direct.txt", "direct.txt")]
        // A trailing line comment does not swallow the rest of the generated declaration
        [InlineData("{expression: \"f`direct.txt` // the input\"}", "direct.txt", "direct.txt")]
        public void AdditionalDependenciesAreInputsOfTheSelectedProjects(string dependency, string fileToRead, string expectedInputs)
        {
            // The consumer reads, when it executes, what the dependency provides. The other project has nothing to do with it.
            var config = Build(
                    filenameEntryPoint: "dirs.proj",
                    siblingResolver: GeneratorResolver,
                    additionalDependencies: $"[{{dependencies: [{dependency}], dependents: ['Consumer']}}]")
                .AddSpec("dirs.proj", CreateDirsProject("Consumer.proj", "Other.proj"))
                .AddSpec("Consumer.proj", CreateReadAndWriteFileTestProject(Path.Combine(SourceRoot, fileToRead), "consumed.txt"))
                .AddSpec("Other.proj", CreateWriteFileTestProject("other.txt"))
                .PersistSpecsAndGetConfiguration();

            var testCache = new TestCache();

            // The generator runs before the consumer, which can then read what it produced
            SetContent("first");
            var result = RunEngineWithConfig(config, testCache);
            Assert.True(result.IsSuccess);
            Assert.Equal("first", ReadConsumedFile());

            var consumer = RetrieveProcess(result.EngineState.PipGraph, "Consumer.proj");
            var other = RetrieveProcess(result.EngineState.PipGraph, "Other.proj");
            foreach (var expectedInput in expectedInputs.Split(';'))
            {
                Assert.True(HasInput(consumer, Path.Combine(SourceRoot, expectedInput)));
                Assert.False(HasInput(other, Path.Combine(SourceRoot, expectedInput)));
            }

            // Changing the input makes the consumer run again
            SetContent("second");
            result = RunEngineWithConfig(config, testCache);
            Assert.True(result.IsSuccess);
            Assert.Equal("second", ReadConsumedFile());
        }

        private string ReadConsumedFile() => File.ReadAllText(Path.Combine(SourceRoot, OutDir, "consumed.txt")).Trim();

        private Process RetrieveProcess(PipGraph pipGraph, string projectName)
        {
            var projectPath = Path.Combine(SourceRoot, projectName);

            return pipGraph
                .RetrievePipsOfType(PipType.Process)
                .Cast<Process>()
                .Single(process => RetrieveProcessArguments(process).Contains(projectPath, StringComparison.OrdinalIgnoreCase));
        }

        private bool HasInput(Process process, string path)
        {
            var inputPath = AbsolutePath.Create(PathTable, path);
            return process.Dependencies.Any(file => file.Path == inputPath) || process.DirectoryDependencies.Any(directory => directory.Path == inputPath);
        }
    }
}
