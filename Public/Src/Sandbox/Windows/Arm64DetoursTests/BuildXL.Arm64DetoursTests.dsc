// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

import * as Native from "Sdk.Native";
import * as BuildXLSdk from "Sdk.BuildXL";

export declare const qualifier: BuildXLSdk.PlatformDependentQualifier;

@@public
export function buildExecutable(): Native.Exe.NativeExeImage {
    Contract.assert(
        Context.getCurrentHost().os === "win" && qualifier.platform === "arm64",
        "The ARM64 execution fixture requires a Windows host and ARM64 target.");

    return Native.Exe.build({
        outputFileName: a`Arm64DetoursTest.exe`,
        innerTemplates: {
            clRunner: {
                runtimeLibrary: qualifier.configuration === "debug"
                    ? Native.Cl.RuntimeLibrary.multithreadedDebug
                    : Native.Cl.RuntimeLibrary.multithreaded,
            },
            linkRunner: {
                enableCetcompat: false,
            },
        },
        sources: [
            f`Main.cpp`,
            f`../DetoursServices/ProcessImageReader.cpp`,
        ],
        includes: [
            ...importFrom("BuildXL.Sandbox.Windows").Core.includes,
            importFrom("BuildXL.Sandbox.Windows").Detours.PinnedPublic.includes,
            importFrom("BuildXL.Sandbox.Windows").Detours.Integration.includes,
            importFrom("WindowsSdk").UM.include,
            importFrom("WindowsSdk").Shared.include,
            importFrom("WindowsSdk").Ucrt.include,
            importFrom("VisualCpp").include,
        ],
        libraries: [
            ...importFrom("WindowsSdk").UM.standardLibs,
            // Required by the ARM64 static CRT's /DEFAULTLIB directive.
            importFrom("WindowsSdk").UM.lib.getFile(r`runtimeobject.lib`),
            importFrom("VisualCpp").lib,
            importFrom("WindowsSdk").Ucrt.lib,
        ],
    });
}
