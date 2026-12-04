// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as BuildXLSdk from "Sdk.BuildXL";
import * as Deployment from "Sdk.Deployment";

namespace Tests {
    export declare const qualifier : BuildXLSdk.DefaultQualifier;

    const deployment : Deployment.Definition = {
        contents: qualifier.targetFramework === "net10.0" && qualifier.targetRuntime === "win-x64" ? [
            importFrom("BuildXL.Tools").DistributedBuildRunner.exe,
            importFrom("BuildXL.Tools").VerifyFileContentTable.exe,
        ] : []
    };

    @@public
    export const deployed = (qualifier.targetFramework === "net10.0" && qualifier.targetRuntime === "win-x64") && BuildXLSdk.DeploymentHelpers.deploy({
        definition: deployment, 
        omitFromDrop: qualifier.configuration === "debug",
        targetLocation: r`tests/${qualifier.configuration}`
    });
}