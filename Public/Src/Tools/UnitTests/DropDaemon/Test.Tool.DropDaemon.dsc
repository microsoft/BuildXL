// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Cmd} from "Sdk.Transformers";
import * as BuildXLSdk from "Sdk.BuildXL";

namespace Test.Tool.DropDaemon {
    export declare const qualifier: BuildXLSdk.DefaultQualifier;

    export const dll = !(BuildXLSdk.Flags.isMicrosoftInternal && Context.getCurrentHost().os === "win") ? undefined : BuildXLSdk.test({
        assemblyName: "Test.Tool.DropDaemon",
        sources: globR(d`.`, "*.cs"),
        appConfig: f`Test.Tool.DropDaemon.dll.config`,
        references: [
            importFrom("BuildXL.Cache.ContentStore").Hashing.dll,
            importFrom("BuildXL.Cache.ContentStore").UtilitiesCore.dll,
            importFrom("BuildXL.Engine").Scheduler.dll,
            importFrom("BuildXL.Tools.DropDaemon").exe,
            importFrom("BuildXL.Tools").ServicePipDaemon.dll,
            Test.Tool.ServicePipDaemonTestUtilities.dll,
            importFrom("BuildXL.Utilities").dll,
            importFrom("BuildXL.Utilities").Ipc.dll,
            importFrom("BuildXL.Utilities").Ipc.Providers.dll,
            importFrom("BuildXL.Utilities").Storage.dll,
            importFrom("BuildXL.Utilities").Native.dll,
            importFrom("BuildXL.Utilities").Utilities.Core.dll,
            importFrom("BuildXL.Utilities.Instrumentation").Tracing.dll,
            importFrom("ArtifactServices.App.Shared").pkg,
            importFrom("ItemStore.Shared").pkg,
            importFrom("Drop.App.Core").pkg,
            importFrom("Drop.Client").pkg,
            importFrom("Microsoft.AspNet.WebApi.Client").pkg,
            importFrom("Microsoft.VisualStudio.Services.ArtifactServices.Shared").pkg,
            importFrom("Microsoft.VisualStudio.Services.BlobStore.Client").pkg,
            importFrom("Microsoft.VisualStudio.Services.BlobStore.Client.Cache").pkg,
            importFrom("Microsoft.VisualStudio.Services.Client").pkg,
            importFrom("Microsoft.VisualStudio.Services.InteractiveClient").pkg,
            importFrom("Microsoft.Azure.Storage.Common").pkg,

            // SBOM related
            ...importFrom("BuildXL.Tools.DropDaemon").dropDaemonSbomPackages(),
            importFrom("Serilog.Sinks.Console").pkg, // This is an SBOM specific dependency, but it is only needed for tests
        ],

        // Keep the pinned JSON packages, including Pipelines when the selected JSON asset requires its package.
        // Except on net11, where ASP.NET Core 11 needs the runtime's newer JSON.
        deploymentOptions: {
            ignoredSelfContainedRuntimeFilenames: qualifier.targetFramework === "net11.0" ? [] : [
                a`System.Text.Encodings.Web.dll`,
                a`System.Text.Json.dll`,
                ...addIf(importFrom("System.Text.Json").pkg.dependencies.some(p => p === importFrom("System.IO.Pipelines").pkg),
                    a`System.IO.Pipelines.dll`),
            ],
        },
    });
}
