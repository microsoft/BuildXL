// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as Managed from "Sdk.Managed";
import * as BuildXLSdk from "Sdk.BuildXL";

namespace Test.Ninja {
    // The Ninja integration tests require sandboxing and a macOS-specific Ninja tool package.
    export declare const qualifier : BuildXLSdk.DefaultQualifierWithoutMacOS;

    @@public
    export const dll = BuildXLSdk.test({
        runTestArgs: {
            unsafeTestRunArguments: {
                // These tests require Detours to run itself, so we won't detour the test runner process itself
                runWithUntrackedDependencies: !BuildXLSdk.Flags.IsEBPFSandboxForTestsEnabled,
            },
            parallelBucketCount: 12
        },
        assemblyName: "Test.BuildXL.FrontEnd.Ninja",
        sources: globR(d`.`, "*.cs"),
        references: [
            importFrom("Newtonsoft.Json").pkg,
            importFrom("BuildXL.Utilities").dll,
            importFrom("BuildXL.Utilities").Configuration.dll,
            importFrom("BuildXL.Utilities").Script.Constants.dll,
            importFrom("BuildXL.Utilities").Utilities.Core.dll,
            importFrom("BuildXL.FrontEnd").Core.dll,
            importFrom("BuildXL.FrontEnd").Nuget.dll,
            importFrom("BuildXL.Engine").Engine.dll,
            importFrom("BuildXL.Core.UnitTests").EngineTestUtilities.dll,
            importFrom("BuildXL.Utilities.UnitTests").TestUtilities.dll,
            importFrom("BuildXL.Utilities.UnitTests").TestUtilities.XUnitV3.dll,
            importFrom("BuildXL.FrontEnd").Core.dll,
            importFrom("BuildXL.FrontEnd").Ninja.dll,
            importFrom("BuildXL.FrontEnd").Ninja.Serialization.dll,
            importFrom("BuildXL.FrontEnd").Script.dll,
            importFrom("BuildXL.FrontEnd").Sdk.dll,
            importFrom("BuildXL.FrontEnd").TypeScript.Net.dll,
            Script.dll,
            Core.dll,
            importFrom("BuildXL.Engine").Processes.dll,
            ...BuildXLSdk.tplPackages,
            importFrom("BuildXL.Utilities").Native.dll,
            importFrom("BuildXL.Engine").Scheduler.dll,
            importFrom("BuildXL.Pips").dll,
        ],
        runtimeContent: [
            {
                subfolder: "tools/Ninjson",
                contents: [ importFrom("BuildXL.Tools.Ninjson").pkg.contents ]
            },
            {
                subfolder: "tools/NinjaGraphBuilder",
                contents: [ importFrom("BuildXL.Tools").NinjaGraphBuilder.exe ]
            },
            {
                subfolder: "ninjsonMock",
                contents: [NinjsonMock.exe]
            }
        ]
    });
}
