// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Transformer} from "Sdk.Transformers";
import * as SdkDeployment from "Sdk.Deployment";

namespace Deployment {
    export declare const qualifier: {configuration: "debug" | "release", targetRuntime: "linux-x64"};

    @@public
    export const natives : SdkDeployment.Definition = Context.getCurrentHost().os === "unix" && {
        contents: [
            // CODESYNC: config.dsc
            // An override allows deploying eBPF binaries built on a host with a newer kernel.
            Environment.hasVariable("BuildXLEbpfSandboxDeploymentOverridePath")
                ? f`${Environment.getPathValue("BuildXLEbpfSandboxDeploymentOverridePath")}/${qualifier.configuration}/${qualifier.targetRuntime}/bxl-ebpf-runner`
                : eBPFSandbox.sandbox
        ]
    };
}