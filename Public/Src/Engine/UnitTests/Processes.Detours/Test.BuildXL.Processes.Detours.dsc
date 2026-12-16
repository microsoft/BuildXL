// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as DetoursTest from "BuildXL.Sandbox.Windows.DetoursTests";
import * as Managed from "Sdk.Managed";
import * as XUnitV3 from "Sdk.Managed.Testing.XUnitV3";

const DetoursTest64 = DetoursTest.withQualifier({platform: "x64"});
const DetoursTest86 = DetoursTest.withQualifier({platform: "x86"});
const SubstitutePlugin64 = Processes.TestPrograms.SubstituteProcessExecutionPlugin.withQualifier({platform: "x64"});
const SubstitutePlugin86 = Processes.TestPrograms.SubstituteProcessExecutionPlugin.withQualifier({platform: "x86"});

namespace Processes.Detours {
    function test(platform: string) : BuildXLSdk.TestResult {
        const assemblyName = "Test.BuildXL.Processes.Detours";

        return BuildXLSdk.test({
            skipTestRun: BuildXLSdk.isTargetRuntimeOsx,
            runTestArgs: {
                // These tests require Detours to run itself, so we won't detour the test runner process itself
                unsafeTestRunArguments: {
                    runWithUntrackedDependencies: !BuildXLSdk.Flags.IsEBPFSandboxForTestsEnabled,
                },
                // Applying a root mapping permanently changes the test host's device map.
                parallelGroups: ["RootMapDeviceMapTest", "RootMapSeedingTest"],
            },
            // Use XUnit because the unit tests create junction and directory symlinks. 
            // QTest runs Robocopy on the temporary directory where the tests create those junctions and directory symlinks.
            // Unfortunately, Robocopy does not know how to copy directory symlinks or junctions.
            testFramework: XUnitV3.framework,
            assemblyName: assemblyName,
            sources: globR(d`.`, "*.cs"),
            references: [
                importFrom("BuildXL.Cache.ContentStore").Hashing.dll,
                importFrom("BuildXL.Engine.ProcessesTestBase").ProcessesTestBase.dll,
                importFrom("BuildXL.Engine").ProcessPipExecutor.dll,
                importFrom("BuildXL.Engine").Processes.dll,
                importFrom("BuildXL.Engine").Processes.External.dll,
                importFrom("BuildXL.Pips").dll,
                importFrom("BuildXL.Utilities").dll,
                importFrom("BuildXL.Utilities").Native.dll,
                importFrom("BuildXL.Utilities").Storage.dll,
                importFrom("BuildXL.Utilities").Configuration.dll,
                importFrom("BuildXL.Utilities").Utilities.Core.dll,
                importFrom("BuildXL.Utilities.UnitTests").TestProcess.exe,
                importFrom("BuildXL.Utilities.UnitTests").Storage.dll,
                Processes.test_BuildXL_Processes_dll,
                importFrom("System.Reflection.Metadata").pkg,
            ],
            runtimeContent: [
                TestSubstituteProcessExecutionShim.exe,
                ...addIfLazy(qualifier.targetRuntime === "win-x64", () => [
                    {
                        subfolder: a`x64`,
                        contents: [
                            DetoursTest64.inputFile,
                            DetoursTest64.exe.binaryFile
                        ]
                    },
                    {
                        subfolder: a`x86`,
                        contents: [
                            DetoursTest86.inputFile,
                            DetoursTest86.exe.binaryFile
                        ]
                    },
                    {
                        subfolder: r`SubstitutePlugin/x64`,
                        contents: [ SubstitutePlugin64.dll.binaryFile ]
                    },
                    {
                        subfolder: r`SubstitutePlugin/x86`,
                        contents: [ SubstitutePlugin86.dll.binaryFile ]
                    }
                ]),
                ...addIfLazy(
                    Context.getCurrentHost().os === "win"
                        && qualifier.targetRuntime === "win-x64"
                        && platform === "x64",
                    () => [
                        {
                            subfolder: a`ARM64`,
                            contents: [
                                importFrom("BuildXL.Sandbox.Windows.Arm64DetoursTests")
                                    .withQualifier({platform: "arm64"})
                                    .buildExecutable().binaryFile,
                            ],
                        },
                    ]),
            ],
            defineConstants: [
                platform === "x64"
                    ? "TEST_PLATFORM_X64"
                    : "TEST_PLATFORM_X86",
            ]
        });
    }

    @@public
    export const test_Processes_Detours_x64_dll = test("x64");

    @@public
    export const test_Processes_Detours_x86_dll = test("x86");
}
