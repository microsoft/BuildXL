// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as Managed from "Sdk.Managed";

const sdkRoot = Context.getMount("SdkRoot").path;

@@public
export function inBoxSdks(minimalDev: boolean) : Deployment.Definition {
    return createSdkDeploymentDefinition(false, minimalDev, false);
}

@@public
export const inBoxServerSdks = createSdkDeploymentDefinition(true, false, false);

/**
 * Basic sdks without the binary tools, for evaluation purposes only
 */
@@public
export const evaluationOnlySdks = createSdkDeploymentDefinition(false, false, true);

function createSdkDeploymentDefinition(serverDeployment: boolean, minimalDeployment: boolean, evaluationOnly: boolean) : Deployment.Definition {
    return {
        contents: [
            // Deploy the CloudTest SDK as part of the main deployment. Only do this for the latest .NET version (net10) since that should be the version used by the main bxl deployment as well.
            ...addIfLazy(!serverDeployment && (qualifier.targetRuntime === "win-x64" || qualifier.targetRuntime === "linux-x64") && qualifier.targetFramework === "net10.0", () => [
                importFrom("BuildXL.Tools.CloudTestClient").withQualifier({
                    targetFramework: "net10.0",
                }).selectDeployment(evaluationOnly)
            ]),
            {
                // CODESYNC: Public\Src\FrontEnd\Core\FrontEndHostController.cs (TryCreateInBoxSDKResolver)
                subfolder: "Sdk",
                contents: [
                    {
                        subfolder: "Sdk.Prelude",
                        contents: glob(d`${sdkRoot}/Prelude`, "*.dsc")
                    },
                    {
                        subfolder: "Sdk.Transformers",
                        contents: glob(d`${sdkRoot}/Transformers`, "*.dsc")
                    },
                    {
                        subfolder: "Sdk.Managed.Tools.BinarySigner",
                        contents: glob(d`${sdkRoot}/Managed/Tools/BinarySigner`, "*.dsc")
                    },
                    {
                        subfolder: "Sdk.Hashing",
                        contents: glob(d`${sdkRoot}/Hashing`, "*.dsc")
                    },
                    {
                        subfolder: "Sdk.Json",
                        contents: [ 
                            importFrom("Sdk.Json").deployment
                        ]
                    },
                    {
                        subfolder: "Sdk.Graph",
                        contents: [ 
                            importFrom("Sdk.Graph").deployment
                        ]
                    },
                    {
                        subfolder: "Sdk.Workflow",
                        contents: [ 
                            importFrom("Sdk.Workflow").deployment
                        ]
                    },
                    // If any new deployment is added below, please consider adding an 'evaluation only' version of it. This
                    // consists of just the specs, but not binaries. The evaluation only SDK is used to deploy SDKs alongside
                    // the VSCode plugin. The plugin only needs specs to evaluate, and adding binaries will make the vsix 
                    // unnecessarily heavy.
                    ...addIfLazy(!serverDeployment && (qualifier.targetRuntime === "win-x64" || qualifier.targetRuntime === "linux-x64"), () => [
                        {
                            subfolder: "Sdk.Drop",
                            contents: [ 
                                importFrom("BuildXL.Tools.DropDaemon").withQualifier({
                                    targetFramework: "net11.0"
                                }).selectDeployment(evaluationOnly)
                            ]
                        },
                    ]),
                    ...addIfLazy(!serverDeployment && qualifier.targetRuntime === "win-x64" || qualifier.targetRuntime === "linux-x64", () => [
                        {
                            subfolder: "Sdk.QTest",
                            contents: [ 
                                importFrom("BuildXL.Tools.QTest").selectDeployment(evaluationOnly)
                            ]
                        },
                        // Daemon tools are not included in the minimal deployment
                        ...addIf(!minimalDeployment, 
                            {
                                subfolder: "Sdk.Symbols",
                                contents: [
                                    importFrom("BuildXL.Tools.SymbolDaemon").withQualifier({
                                        targetFramework: "net11.0",
                                        targetRuntime: "win-x64"
                                    }).selectDeployment(true)
                                ]
                            },
                            {
                                subfolder: "Sdk.Materialization",
                                contents: [
                                    importFrom("BuildXL.Tools.MaterializationDaemon").withQualifier({
                                        targetFramework: "net11.0",
                                        targetRuntime: "win-x64"
                                    }).selectDeployment(true)
                                ]
                            },
                            {
                                subfolder: "Sdk.BlobDaemon",
                                contents: [
                                    importFrom("BuildXL.Tools.BlobDaemon").withQualifier({
                                        targetFramework: "net11.0",
                                        targetRuntime: "win-x64"
                                    }).selectDeployment(true)
                                ]
                            }
                        ),
                        ...addIf(!minimalDeployment && !evaluationOnly,
                        {
                            subfolder: "Daemon.Bin",
                            contents: [
                                // Symbol and Materialization daemons are Windows-only and unused on Linux, so only ship
                                // them in the win-x64 package. They share this folder with BlobDaemon to dedup the
                                // self-contained .NET runtime and keep the package small (see PR 863740).
                                ...addIf(qualifier.targetRuntime === "win-x64",
                                    importFrom("BuildXL.Tools.SymbolDaemon").withQualifier({
                                        targetFramework: "net11.0",
                                        targetRuntime: "win-x64"
                                    }).exe,
                                    importFrom("BuildXL.Tools.MaterializationDaemon").withQualifier({
                                        targetFramework: "net11.0",
                                        targetRuntime: "win-x64"
                                    }).exe
                                ),
                                // BlobDaemon is supported on Linux too. Build it for the package's own target runtime so
                                // that the matching self-contained runtime (e.g., libhostpolicy.so on Linux) is deployed
                                // next to the application host.
                                importFrom("BuildXL.Tools.BlobDaemon").withQualifier({
                                    targetFramework: "net11.0",
                                    targetRuntime: qualifier.targetRuntime
                                }).exe
                            ]
                        }),
                        {
                            subfolder: "Sdk.JavaScript",
                            contents: [ 
                                importFrom("Sdk.JavaScript").deployment
                            ]
                        },
                        {
                            subfolder: "Sdk.Guardian",
                            contents: [ 
                                BuildXLSdk.Flags.isMicrosoftInternal ? importFrom("Sdk.Guardian").internalDeployment : importFrom("Sdk.Guardian").deployment
                            ]
                        },
                    ])
                ]
            }
        ]
    };
}
