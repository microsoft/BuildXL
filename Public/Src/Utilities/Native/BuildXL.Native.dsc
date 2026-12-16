// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as Deployment from "Sdk.Deployment";
import {Transformer} from "Sdk.Transformers";
import * as Managed from "Sdk.Managed";
import * as Shared from "Sdk.Managed.Shared";
import * as MacServices from "BuildXL.Sandbox.MacOS";
import { Sandbox as LinuxSandbox } from "BuildXL.Sandbox.Linux";

namespace Native {
    @@public
    export const securityDlls = BuildXLSdk.isDotNetCoreOrStandard ? [
        // In netCoreApp2.2 accesscontrol is missing enum: System.Security.AccessControl.AccessControlType
        importFrom("System.IO.Pipes.AccessControl").pkg,

        // .NET 10 promoted System.Threading.AccessControl into the BCL, so referencing the
        // NuGet package here would cause CS0433 ambiguity for types like EventWaitHandleAccessRule.
        ...addIf(qualifier.targetFramework !== "net10.0" && qualifier.targetFramework !== "net11.0",
            importFrom("System.Threading.AccessControl").pkg),

        ...addIf(!BuildXLSdk.isDotNetCore,
            importFrom("System.Security.AccessControl").pkg,
            importFrom("System.IO.FileSystem.AccessControl").pkg
        ),

        
        ...addIf(!BuildXLSdk.isDotNetCore,
                importFrom("System.Security.Principal.Windows").pkg)
    ] : [];

    @@public
    export const nativeWin = [ 
        ...addIfLazy(qualifier.targetRuntime === "win-x64" && BuildXLSdk.isHostOsWin, () => [
            importFrom("BuildXL.Sandbox.Windows").Deployment.natives
        ])
    ];

    @@public
    export const nativeLinux = [
        ...addIfLazy(BuildXLSdk.isTargetRuntimeLinux && BuildXLSdk.isHostOsLinux, () => [
            importFrom("BuildXL.Sandbox.Linux").Deployment.natives,
            importFrom("BuildXL.Sandbox.Linux.eBPF").Deployment.natives
        ])
    ];

    /**
     * Unlike the Windows and Linux natives, the macOS interop library is consumed as a prebuilt NuGet
     * package rather than built from source, so it does not require a macOS host and can be deployed
     * when cross-compiling for osx-x64 from any host OS.
    *
     * This will likely be undone in the future to build the macos package top to bottom from source
     * on macOS and align with the Windows and Linux paths. But that's why there's no BuildXLSdk.isHostOsOsx condition below.
     */
    @@public
    export const nativeOsx = [
        ...addIfLazy(BuildXLSdk.isTargetRuntimeOsx, () => [
            importFrom("BuildXL.Sandbox.MacOS").Deployment.natives
        ])
    ];

    @@public
    export const dll = BuildXLSdk.library({
        assemblyName: "BuildXL.Native",
        sources: globR(d`.`, "*.cs"),
        generateLogs: true,
        excludeTracing: true,
        addNotNullAttributeFile: true,
        references: [
            // IMPORTANT!!! Do not add non-bxl dependencies or any bxl projects with external dependencies into this project
            //              any non-bxl dependencies should go to BuildXL.Native.Extensions instead

            ...securityDlls,
            Utilities.Core.dll,
        ],
        runtimeContent: [
            ...nativeWin,
            ...nativeLinux,
            ...nativeOsx,
        ],
        internalsVisibleTo: [
            "BuildXL.Native.Extensions",
            "BuildXL.Processes",
            "BuildXL.ProcessPipExecutor",
            "Test.BuildXL.Processes.Detours",
            "Test.BuildXL.Storage",
            "Test.BuildXL.Native",
        ]
    });
}
