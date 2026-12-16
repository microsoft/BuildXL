// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as Native from "Sdk.Native";
import * as BuildXLSdk from "Sdk.BuildXL";
import * as BoostTest from "Sdk.Native.Tools.BoostTest";

export declare const qualifier: BuildXLSdk.DefaultQualifier;

// Unit tests run in x64 only
const testx64 = UnitTests.withQualifier({platform: "x64", configuration : qualifier.configuration}).test;
const CoreArm64 = importFrom("BuildXL.Sandbox.Windows").Core.withQualifier({
    platform: "arm64",
    configuration: qualifier.configuration,
});

namespace UnitTests {
    export declare const qualifier: BuildXLSdk.PlatformDependentQualifier;

    export const test = Context.getCurrentHost().os === "win" && BoostTest.test({
        outputFileName: PathAtom.create("DetoursUnitTests.exe"),
        sources: [
            ...globR(d`.`, "*.cpp"),
            f`../DetoursServices/DetouredProcessInjectorPolicy.cpp`,
            f`../DetoursServices/ProcessInjectionDiagnostics.cpp`,
        ],
        preprocessorSymbols: [
            {name: "BUILDXL_DETOURS_TEST_IMPORTS"},
        ],
        includes: [
            ...globR(d`.`, "*.h"),
            f`../DetoursServices/TestNatives/ProcessArchitectureTestFixture.h`,
            ...importFrom("BuildXL.Sandbox.Windows").Core.includes,
            importFrom("BuildXL.Sandbox.Windows").Detours.Include.includes,
            importFrom("BuildXL.Sandbox.Windows").Detours.Integration.includes,
            importFrom("WindowsSdk").UM.include,
            importFrom("WindowsSdk").Shared.include,
            importFrom("WindowsSdk").Ucrt.include,
            importFrom("VisualCpp").include,
        ],
        libraries: [
            ...importFrom("WindowsSdk").UM.standardLibs,
            importFrom("VisualCpp").lib,
            importFrom("WindowsSdk").Ucrt.lib,
            importFrom("BuildXL.Sandbox.Windows").Core.testDll.importLibrary,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTestDll.importLibrary,
        ],
        additionalDependencies: [
            importFrom("BuildXL.Sandbox.Windows").Core.testDll.debugFile,
            importFrom("BuildXL.Sandbox.Windows").Core.importUpdateFailureTestDll.debugFile,
            importFrom("BuildXL.Sandbox.Windows").Core.buildXlForkTraceBridgeTestDll.debugFile,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTraceBridgeTestDll.debugFile,
            importFrom("BuildXL.Sandbox.Windows").Core.buildXlForkTracePayloadTestDll.debugFile,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTracePayloadTestDll.debugFile,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTestDll.debugFile,
        ],
        runtimeContent: [
            importFrom("BuildXL.Sandbox.Windows").Core.testDll.binaryFile,
            importFrom("BuildXL.Sandbox.Windows").Core.importUpdateFailureTestDll.binaryFile,
            importFrom("BuildXL.Sandbox.Windows").Core.buildXlForkTraceBridgeTestDll.binaryFile,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTraceBridgeTestDll.binaryFile,
            importFrom("BuildXL.Sandbox.Windows").Core.buildXlForkTracePayloadTestDll.binaryFile,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTracePayloadTestDll.binaryFile,
            CoreArm64.pinnedPublicDetoursPayloadDll.binaryFile,
            importFrom("BuildXL.Sandbox.Windows").Core.pinnedPublicDetoursTestDll.binaryFile,
        ]
    });
}