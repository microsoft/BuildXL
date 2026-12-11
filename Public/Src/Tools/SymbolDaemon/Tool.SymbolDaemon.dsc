// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Artifact, Cmd, Transformer} from "Sdk.Transformers";

import * as BuildXLSdk from "Sdk.BuildXL";
import * as Managed from "Sdk.Managed";
import * as Deployment from "Sdk.Deployment";
import { NetFx } from "Sdk.BuildXL";

export declare const qualifier : BuildXLSdk.Net11Qualifier;

const symstoreX64Libs : Deployment.DeployableItem[] = getSymstoreX64Libs();

@@public
export const exe = !BuildXLSdk.isSymbolToolingEnabled ? undefined : BuildXLSdk.executable({
    assemblyName: "SymbolDaemon",
    rootNamespace: "Tool.SymbolDaemon",
    appConfig: f`SymbolDaemon.exe.config`,
    sources: globR(d`.`, "*.cs"),

    references: [
        importFrom("BuildXL.Cache.ContentStore").Hashing.dll,
        importFrom("BuildXL.Utilities.Instrumentation").Tracing.dll,
        importFrom("BuildXL.Utilities").dll,
        importFrom("BuildXL.Utilities").Authentication.dll,
        importFrom("BuildXL.Utilities").Ipc.dll,
        importFrom("BuildXL.Utilities").Ipc.Providers.dll,
        importFrom("BuildXL.Utilities").Native.dll,
        importFrom("BuildXL.Utilities").Storage.dll,
        importFrom("BuildXL.Utilities").Utilities.Core.dll,
        importFrom("BuildXL.Tools").ServicePipDaemon.dll,
        importFrom("ItemStore.Shared").pkg,
        importFrom("ArtifactServices.App.Shared").pkg,
        importFrom("Microsoft.ApplicationInsights").pkg,
        importFrom("Microsoft.AspNet.WebApi.Client").pkg,
        importFrom("Microsoft.VisualStudio.Services.ArtifactServices.Shared").pkg,
        importFrom("Microsoft.VisualStudio.Services.BlobStore.Client").pkg,
        importFrom("Microsoft.Azure.DedupStorage.Content.WebApi").pkg,
        importFrom("Microsoft.VisualStudio.Services.Client").pkg,
        importFrom("Microsoft.VisualStudio.Services.InteractiveClient").pkg,
        importFrom("Newtonsoft.Json").pkg,
        importFrom("Microsoft.VisualStudio.Services.Symbol.App.Core").pkg,
        importFrom("Microsoft.VisualStudio.Services.Symbol.App.Indexer").pkg,
        // The indexer binds against System.Linq.Async 4.0.0.0, which BuildXLSdk.bclAsyncPackages omits on net10.0 and later.
        // Versions built for net10.0 (e.g., 0.2.592) use the BCL's System.Linq.AsyncEnumerable instead, so remove this reference
        // when the indexer is upgraded.
        importFrom("System.Linq.Async").pkg,

        importFrom("Symbol.Client").pkg,
        importFrom("Microsoft.Azure.Storage.Common").pkg,
        importFrom("Microsoft.Windows.Debuggers.SymstoreInterop").pkg,
        importFrom("System.Reflection.Metadata").pkg,
        ...addIf(BuildXLSdk.isFullFramework,
                NetFx.System.Net.Http.dll
            ),
        ...BuildXLSdk.systemThreadingTasksDataflowPackageReference,
    ],
    runtimeContent: symstoreX64Libs,
    internalsVisibleTo: [
        "Test.Tool.SymbolDaemon",
    ]
});

function getSymstoreX64Libs() : File[] {
    if (!BuildXLSdk.isSymbolToolingEnabled) {
        return undefined;
    }
    
    switch (qualifier.targetFramework)
    {
        case "net11.0":
            return importFrom("Microsoft.Windows.Debuggers.SymstoreInterop").Contents.all.getFiles(
                [
                    "lib/native/x64/dbgcore.dll",
                    "lib/native/x64/dbghelp.dll",
                    "lib/native/x64/symsrv.dll",
                    "lib/native/x64/SymStore.dll",
                ]);
        default:
            Contract.fail(`Unsupported target framework '${qualifier.targetFramework}' for x64 Symstore libraries.`);
    }
}
