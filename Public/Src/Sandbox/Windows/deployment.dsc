// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Transformer} from "Sdk.Transformers";
import * as SdkDeployment from "Sdk.Deployment";

namespace Deployment {
    export declare const qualifier: {configuration: "debug" | "release", targetRuntime: "win-x64"};

    const Core64 = Core.withQualifier({platform: "x64"});
    const Core86 = Core.withQualifier({platform: "x86"});
    const CoreArm64 = Core.withQualifier({platform: "arm64"});

    @@public
    export const detours: SdkDeployment.Definition = Runtime.isHostOsWindows && {
        contents: [
            {
                subfolder: "x64",
                contents: [{
                    contents: [
                        Core64.buildXlForkPayloadDll.binaryFile,
                        Core64.buildXlForkPayloadDll.debugFile,
                        Core64.pinnedPublicDetoursPayloadDll.binaryFile,
                        Core64.pinnedPublicDetoursPayloadDll.debugFile,
                    ]
                }]
            },
            {
                subfolder: "x86",
                contents: [{
                    contents: [
                        Core86.buildXlForkPayloadDll.binaryFile,
                        Core86.buildXlForkPayloadDll.debugFile,
                        Core86.pinnedPublicDetoursPayloadDll.binaryFile,
                        Core86.pinnedPublicDetoursPayloadDll.debugFile,
                        // BuildXL is only x64 process. No x86.
                    ]
                }],
            },
            {
                subfolder: "ARM64",
                contents: [{
                    contents: [
                        CoreArm64.pinnedPublicDetoursPayloadDll.binaryFile,
                        CoreArm64.pinnedPublicDetoursPayloadDll.debugFile,
                    ]
                }],
            },
        ]
    };

    @@public
    export const natives: SdkDeployment.Definition = Runtime.isHostOsWindows && {
        contents: [
            {
                subfolder: "x64",
                contents: [{
                    contents: [
                        Core64.buildXlForkNativeBridgeDll.binaryFile,
                        Core64.buildXlForkNativeBridgeDll.debugFile,
                        Core64.pinnedPublicDetoursNativeBridgeDll.binaryFile,
                        Core64.pinnedPublicDetoursNativeBridgeDll.debugFile,
                    ]
                }]
            },
        ]
    };
}
