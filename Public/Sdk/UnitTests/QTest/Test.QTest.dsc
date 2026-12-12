// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Assert, Testing} from "Sdk.Testing";
import {Transformer} from "Sdk.Transformers";
import * as Graph from "Sdk.Graph";
import * as QTest from "BuildXL.Tools.QTest";

namespace Sdk.Tests {
    function setup() {
        for (const name of [a`SourceRoot`, a`BuildEnginePath`, a`ProgramData`, a`ProgramFilesX86`, a`ProgramFiles`, a`AppData`, a`LocalAppData`]) {
            Testing.setMountPoint({
                name: name,
                path: p`mounts/${name}`,
                isReadable: true,
                isWritable: true,
                isScrubbable: true,
                trackSourceFileChanges: true,
            });
        }
    }

    function testArguments(): QTest.QTestArguments {
        return testArgumentsForProject(p`project`);
    }

    function testArgumentsForProject(projectPath: Path): QTest.QTestArguments {
        return {
            testAssembly: p`test.cmd`,
            qTestType: QTest.QTestType.Console,
            qTestTool: {exe: f`qtest.exe`},
            qTestDisableCodeCoverage: true,
            tools: {exec: {outputs: [p`${projectPath}/exec-output.txt`]}},
            javaScriptProject: {
                name: "test",
                scriptCommandName: "test",
                scriptCommand: "test",
                projectFolder: d`${projectPath}`,
                inputs: [f`${projectPath}/input.js`],
                outputs: [p`${projectPath}/original-output.txt`],
                environmentVariables: [],
                passThroughEnvironmentVariables: [],
            },
        };
    }

    function shardOptions(index: number, count: number, outputRoot: Directory): QTest.QTestShardOptions {
        return {outputs: [{directory: d`${outputRoot}/coverage`, kind: "shared"}]};
    }

    function coverageDirectory(shard: QTest.QTestShardResult): StaticDirectory {
        return shard.result.executeResult.getOutputDirectory(d`${shard.outputRoot}/coverage`);
    }

    function defaultSharding(): QTest.QTestShardingArguments {
        return {count: 2, configureShard: shardOptions};
    }

    function managedTestArguments(): QTest.QTestArguments {
        return testArguments().override<QTest.QTestArguments>({
            javaScriptProject: undefined,
            testAssembly: p`test.dll`,
            qTestType: QTest.QTestType.msTest_latest,
            qTestInputs: [f`test.dll`],
        });
    }

    function setupAzureDevOps() {
        Testing.setBuildParameter("BUILD_BUILDID", "123");
        Testing.setBuildParameter("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI", "https://example.test/");
        Testing.setBuildParameter("SYSTEM_TEAMPROJECT", "project");
    }

    @@Testing.unitTest()
    export function azureDevOpsDoesNotGenerateContextDependencies() {
        setup();
        setupAzureDevOps();
        Testing.dontValidatePips();
        const scheduled = QTest.runShardedQTest(testArguments(), defaultSharding());
        for (const result of [scheduled.shards[0].result, scheduled.shards[1].result, scheduled.result]) {
            const dependencies = Graph.getDirectDependencies(result.executeResult);
            Assert.isFalse(dependencies.some(input => typeof input === "File" && (<File>input).name === a`QTestContextInfo.json`));
        }
    }

    @@Testing.unitTest()
    export function explicitReportingContextRemainsUntracked() {
        setup();
        setupAzureDevOps();
        Testing.dontValidatePips();
        Testing.setBuildParameter("QTEST_CONTEXT_INFO_JSON_PATH", f`external-context.json`.toDiagnosticString());
        const scheduled = QTest.runShardedQTest(testArguments(), defaultSharding());
        for (const result of [scheduled.shards[0].result, scheduled.shards[1].result, scheduled.result]) {
            const dependencies = Graph.getDirectDependencies(result.executeResult);
            Assert.isFalse(dependencies.some(input => typeof input === "File" && (<File>input).path === p`external-context.json`));
            Assert.isFalse(dependencies.some(input => typeof input === "File" && (<File>input).name === a`QTestContextInfo.json`));
        }
    }

    @@Testing.unitTest()
    export function shardsFeedTheLogicalJoin() {
        setup();
        Testing.dontValidatePips();
        const scheduled = QTest.runShardedQTest(testArguments(), defaultSharding());
        Assert.areEqual(2, scheduled.shards.length);
        const dependencies = Graph.getDirectDependencies(scheduled.result.executeResult);
        Assert.isFalse(scheduled.result.executeResult.getRequiredOutputFiles().some(output => output.path === p`project/exec-output.txt`));
        Assert.isTrue(scheduled.result.executeResult.getOutputFiles().some(output => output.path === scheduled.result.console.path));
        Assert.isTrue(scheduled.result.qTestLogs !== undefined);
        for (const shard of scheduled.shards) {
            Assert.areEqual(3, shard.resultFiles.length);
            Assert.isTrue(shard.resultFiles.some(file => file.name === a`QTestShardCompletion.json`));
            Assert.areEqual(p`${shard.outputRoot}/coverage`, coverageDirectory(shard).root.path);
            for (const file of shard.resultFiles) {
                Assert.isTrue(dependencies.some(input => typeof input === "File" && (<File>input).path === file.path));
                Assert.isTrue(shard.result.executeResult.getRequiredOutputFiles().some(output => output.path === file.path));
                if (file.name === a`QTestShardCompletion.json`) {
                    const lockPath = p`${file.parent}/QTestShardCompletion.json.lock`;
                    Assert.isTrue(shard.result.executeResult.getOutputFiles().some(output => output.path === lockPath));
                    Assert.isFalse(shard.result.executeResult.getRequiredOutputFiles().some(output => output.path === lockPath));
                    Assert.isFalse(dependencies.some(input => typeof input === "File" && (<File>input).path === lockPath));
                }
            }
            Assert.isFalse(shard.result.executeResult.getOutputFiles().some(output => output.path === p`project/original-output.txt`));
            Assert.isFalse(shard.result.executeResult.getOutputFiles().some(output => output.path === p`project/exec-output.txt`));
        }
        Assert.notEqual(scheduled.shards[0].outputRoot, scheduled.shards[1].outputRoot);

        const coveragePath = p`coverage/result.txt`;
        const coverage = Transformer.execute({
            tool: {exe: f`coverage.exe`},
            arguments: [],
            workingDirectory: d`project`,
            dependencies: scheduled.shards.map(coverageDirectory),
            outputs: [coveragePath],
        }).getOutputFile(coveragePath);
        const barrier = Transformer.execute({
            tool: {exe: f`barrier.exe`},
            arguments: [],
            workingDirectory: d`project`,
            dependencies: [scheduled.result.console, coverage],
            outputs: [p`completion/result.txt`],
        });
        const barrierInputs = Graph.getDirectDependencies(barrier);
        Assert.isTrue(barrierInputs.some(input => typeof input === "File" && (<File>input).path === scheduled.result.console.path));
        Assert.isTrue(barrierInputs.some(input => typeof input === "File" && (<File>input).path === coverage.path));
        Assert.isFalse(dependencies.some(input => typeof input === "File" && (<File>input).path === coverage.path));
    }

    @@Testing.unitTest()
    export function managedShardsFeedTheLogicalJoin() {
        setup();
        Testing.dontValidatePips();
        const scheduled = QTest.runShardedQTest(managedTestArguments(), defaultSharding());
        const joinInputs = Graph.getDirectDependencies(scheduled.result.executeResult);
        Assert.areEqual(2, scheduled.shards.length);
        Assert.isFalse(scheduled.result.executeResult.getRequiredOutputFiles().some(output => output.path === p`project/exec-output.txt`));
        Assert.isTrue(scheduled.result.executeResult.getOutputFiles().some(output => output.path === scheduled.result.console.path));
        for (const shard of scheduled.shards) {
            const shardInputs = Graph.getDirectDependencies(shard.result.executeResult);
            Assert.isTrue(shardInputs.some(input => typeof input === "File" && (<File>input).path === p`test.dll`));
            Assert.areEqual(3, shard.resultFiles.length);
            Assert.areEqual(p`${shard.outputRoot}/coverage`, coverageDirectory(shard).root.path);
            for (const file of shard.resultFiles) {
                Assert.isTrue(joinInputs.some(input => typeof input === "File" && (<File>input).path === file.path));
                Assert.isTrue(shard.result.executeResult.getRequiredOutputFiles().some(output => output.path === file.path));
            }
            Assert.isFalse(shard.result.executeResult.getOutputFiles().some(output => output.path === p`project/exec-output.txt`));
        }
        Assert.notEqual(scheduled.shards[0].outputRoot, scheduled.shards[1].outputRoot);
        Assert.notEqual(scheduled.shards[0].result.qTestLogs.root, scheduled.shards[1].result.qTestLogs.root);
    }

    @@Testing.unitTest()
    export function oneShardUsesTheUnshardedPath() {
        setup();
        Testing.dontValidatePips();
        const scheduled = QTest.runShardedQTest(testArguments(), defaultSharding().override<QTest.QTestShardingArguments>({count: 1}));
        Assert.areEqual(0, scheduled.shards.length);
        Assert.isTrue(scheduled.result.console !== undefined);
        Assert.isTrue(scheduled.result.executeResult.getRequiredOutputFiles().some(output => output.path === p`project/exec-output.txt`));
    }

    function outsidePathOutput(index: number, count: number, outputRoot: Directory): QTest.QTestShardOptions {
        return {outputs: [p`outside/result.txt`]};
    }

    function outsideOptionalOutput(index: number, count: number, outputRoot: Directory): QTest.QTestShardOptions {
        return {outputs: [{artifact: p`outside/optional.txt`, existence: "optional"}]};
    }

    function outsideDirectoryOutput(index: number, count: number, outputRoot: Directory): QTest.QTestShardOptions {
        return {outputs: [{directory: d`outside/coverage`, kind: "shared"}]};
    }

    @@Testing.unitTest()
    export function unsupportedShardingOptionsFail() {
        setup();
        Testing.dontValidatePips();
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments(), defaultSharding().override<QTest.QTestShardingArguments>({count: 0})); }, "Shard count must be positive.");
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments(), {count: 2, configureShard: outsidePathOutput}); }, "inside the provided output root");
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments(), {count: 2, configureShard: outsideOptionalOutput}); }, "inside the provided output root");
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments(), {count: 2, configureShard: outsideDirectoryOutput}); }, "inside the provided output root");
        const fullRetry = QTest.runShardedQTest(testArgumentsForProject(p`fullRetry`).override<QTest.QTestArguments>({qTestRetryOnFailureMode: "Full"}), defaultSharding());
        Assert.areEqual(2, fullRetry.shards.length);
        const failedOnlyRetry = QTest.runShardedQTest(testArgumentsForProject(p`failedOnlyRetry`).override<QTest.QTestArguments>({qTestRetryOnFailureMode: "Failed"}), defaultSharding());
        Assert.areEqual(2, failedOnlyRetry.shards.length);
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments().override<QTest.QTestArguments>({qTestAttemptCount: 2}), defaultSharding()); }, "repeated runs");
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments().override<QTest.QTestArguments>({additionalQTestArgumentsFile: f`args.txt`}), defaultSharding()); }, "additional QTest arguments file");
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments().override<QTest.QTestArguments>({qTestTool: undefined}), defaultSharding()); }, "explicitly supplied QTest tool");
        Testing.setBuildParameter("[Sdk.BuildXL]qCodeCoverageEnumType", "DynamicCodeCov");
        Testing.expectFailure(() => { QTest.runShardedQTest(testArguments(), defaultSharding()); }, "global QTest coverage override");
        Testing.removeBuildParameter("[Sdk.BuildXL]qCodeCoverageEnumType");
    }
}
