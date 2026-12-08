// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

config({
    // No orphan projects are owned by this configuration.
    projects: [],

    // Packages that define the build extent.
    modules: [
        ...globR(d`Public/Src`, "module.config.dsc"),
        ...globR(d`Public/Sdk/UnitTests`, "module.config.dsc"),
        ...globR(d`Private/QTest`, "module.config.dsc"),
        ...globR(d`Private/AdoBuildRunner`, "module.config.dsc"),
        ...globR(d`Private/InternalSdk`, "module.config.dsc"),
        ...globR(d`Private/Tools`, "module.config.dsc"),
        ...globR(d`Public/Sdk/SelfHost`, "module.config.dsc"),
    ],

    frontEnd: {
        enabledPolicyRules: [
            "NoTransformers",
            "EnforceSomeTypeSanity"
        ]
    },

    resolvers: [
        // These are the new cleaned up Sdk's
        {
            kind: "DScript",
            modules: [
                f`Public/Sdk/Public/Prelude/package.config.dsc`, // Prelude cannot be named module because it is a v1 module
                f`Public/Sdk/Public/Transformers/package.config.dsc`, // Transformers cannot be renamed yet because office relies on the filename
                ...globR(d`Public/Sdk`, "module.config.dsc"),
            ]
        },
        {
            // The credential provider should be set by defining the env variable NUGET_CREDENTIALPROVIDERS_PATH.
            kind: "Nuget",

            esrpSignConfiguration :  Context.getCurrentHost().os === "win" && Environment.getFlag("ENABLE_ESRP") ? {
                signToolPath: p`${Environment.expandEnvironmentVariablesInString(Environment.getStringValue("SIGN_TOOL_PATH"))}`,
                signToolConfiguration: Environment.getPathValue("ESRP_SESSION_CONFIG"),
                signToolEsrpPolicy: Environment.getPathValue("ESRP_POLICY_CONFIG"),
                signToolAadAuth: p`${Context.getMount("SourceRoot").path}/Secrets/CodeSign/EsrpAuthentication.json`,
            } : undefined,

            repositories: importFile(f`config.microsoftInternal.dsc`).isMicrosoftInternal
                ? {
                    // If nuget resolver failed to download VisualCpp tool, then download it
                    // manually from "BuildXL.Selfhost" feed into some folder, and specify
                    // that folder as the value of "MyInternal" feed below.
                    // "MyInternal": "E:/BuildXLInternalRepos/NuGetInternal",
                    // CODESYNC: bxl.sh, Shared\Scripts\bxl.ps1
                    "BuildXL.Selfhost": "https://pkgs.dev.azure.com/cloudbuild/_packaging/BuildXL.Selfhost/nuget/v3/index.json",
                    // Note: From a compliance point of view it is important that MicrosoftInternal has a single feed.
                    // If you need to consume packages make sure they are upstreamed in that feed.
                  }
                : Environment.getFlag("[Sdk.BuildXL]usePublicDepsOnlyFeed")
                  ? {
                      // When the flag is set, use the feed that upstreams only publicly accessible packages.
                      // This ensures the BuildXL repo keeps building from publicly available sources.
                      // Like the internal block above, keep this to a single feed and never add additional
                      // feeds here.
                      // CODESYNC: .azdo/scripts/SetVariablePats.ps1
                      "BuildXL.Internal.PublicDepsOnly" : "https://1essharedassets.pkgs.visualstudio.com/1esPkgs/_packaging/BuildXL.Internal.PublicDepsOnly/nuget/v3/index.json",
                    }
                  : {
                      "buildxl-selfhost" : "https://pkgs.dev.azure.com/artifacts-public/PublicTools/_packaging/BuildXL.External.Dependencies/nuget/v3/index.json",
                      "nuget.org" : "https://api.nuget.org/v3/index.json",
                    },

            packages: [
                { id: "NLog", version: "4.7.7" },
                { id: "CLAP", version: "4.6" },
                { id: "CLAP-DotNetCore", version: "4.6" },

                { id: "RuntimeContracts", version: "0.5.0" }, // Be very careful with updating this version, because CloudBuild and other repository needs to be updated as will
                { id: "RuntimeContracts.Analyzer", version: "0.4.3" }, // The versions are different because the analyzer has higher version for now.

                { id: "Microsoft.NETFramework.ReferenceAssemblies.net472", version: "1.0.0" },

                { id: "System.Diagnostics.DiagnosticSource", version: "10.0.14" },

                // Roslyn
                // The old compiler used by integration tests only.
                { id: "Microsoft.Net.Compilers", version: "4.0.1" }, // Update Public/Src/Engine/UnitTests/Engine/Test.BuildXL.Engine.dsc if you change the version of Microsoft.Net.Compilers.
                { id: "Microsoft.NETCore.Compilers", version: "4.0.1" },
                // The package with an actual csc.dll
                { id: "Microsoft.Net.Compilers.Toolset", version: "4.8.0" },

                // These packages are used by log generators and because they're old
                // we can't use the latest language features there.
                { id: "Microsoft.CodeAnalysis.Common", version: "3.8.0" },
                { id: "Microsoft.CodeAnalysis.CSharp", version: "3.8.0" },
                { id: "Microsoft.CodeAnalysis.VisualBasic", version: "3.8.0" },
                { id: "Microsoft.CodeAnalysis.Workspaces.Common", version: "3.8.0",
                    dependentPackageIdsToSkip: ["SQLitePCLRaw.bundle_green", "System.Composition"],
                    dependentPackageIdsToIgnore: ["SQLitePCLRaw.bundle_green", "System.Composition"],
                },
                { id: "Microsoft.CodeAnalysis.CSharp.Workspaces", version: "3.8.0" },

                // Transitive dependency of Microsoft.CodeAnalysis.CSharp.Workspaces
                { id: "Humanizer.Core", version: "2.2.0" },

                // Old code analysis libraries, for tests only
                { id: "Microsoft.CodeAnalysis.Common", version: "2.10.0", alias: "Microsoft.CodeAnalysis.Common.Old" },
                { id: "Microsoft.CodeAnalysis.CSharp", version: "2.10.0", alias: "Microsoft.CodeAnalysis.CSharp.Old", dependentPackageIdsToSkip: ["Microsoft.CodeAnalysis.Common"] },
                { id: "Microsoft.CodeAnalysis.VisualBasic", version: "2.10.0", alias: "Microsoft.CodeAnalysis.VisualBasic.Old" },

                // Roslyn Analyzers
                { id: "Microsoft.CodeAnalysis.Analyzers", version: "3.3.1" },
                { id: "Microsoft.CodeAnalysis.NetAnalyzers", version: "5.0.3"},

                { id: "AsyncFixer", version: "1.6.0" },
                { id: "ErrorProne.NET.CoreAnalyzers", version: "0.6.1-beta.1" },
                { id: "protobuf-net.BuildTools", version: "3.0.101" },
                { id: "Microsoft.VisualStudio.Threading.Analyzers", version: "17.6.40"},
                { id: "Microsoft.CodeAnalysis.PublicApiAnalyzers", version: "3.3.4" },

                // MEF
                // Transitive dependency of Microsoft.VisualStudio.Composition
                { id: "Microsoft.Composition", version: "1.0.30" },
                { id: "System.Composition.AttributedModel", version: "1.0.31" },
                { id: "System.Composition.Convention", version: "1.0.31" },
                { id: "System.Composition.Hosting", version: "1.0.31" },
                { id: "System.Composition.Runtime", version: "1.0.31" },
                { id: "System.Composition.TypedParts", version: "1.0.31" },

                { id: "Microsoft.Diagnostics.Tracing.TraceEvent", version: "3.0.7" },
                { id: "Microsoft.Extensions.Http", version: "7.0.0" },

                // Transitive dependency of Microsoft.VisualStudio.Telemetry
                { id: "Microsoft.Diagnostics.Tracing.EventSource.Redist", version: "1.1.28" },
                // Transitive dependency of NLog
                { id: "Microsoft.Extensions.PlatformAbstractions", version: "1.1.0" },
                // Transitive dependency of Microsoft.VisualStudio.Composition
                { id: "Microsoft.Tpl.Dataflow", version: "4.5.24" },

                { id: "Microsoft.TypeScript.Compiler", version: "1.8" },
                { id: "Newtonsoft.Json", version: "13.0.4" },
                // Transitive dependency of Microsoft.AspNet.WebApi.Client
                { id: "Newtonsoft.Json.Bson", version: "1.0.1" },
                { id: "System.Reflection.Metadata", version: "10.0.15" },
                { id: "System.Formats.Nrbf", version: "10.0.15" },
                // The VBCS logger is used by QuickBuild and runs in the context of old VS installations, so it cannot use a higher version
                // Please do not upgrade this dll (or if you do, make sure this happens in coordination with the QuickBuild team)
                { id: "System.Reflection.Metadata", version: "5.0.0", alias: "System.Reflection.Metadata.ForVBCS" },

                { id: "System.Threading.Tasks.Dataflow", version: "10.0.15" },
                // VBCSCompiler is used in CB against older versions of MSBuild that don't have binding redirects for the newer versions of System.Threading.Tasks.Dataflow.
                { id: "System.Threading.Tasks.Dataflow", alias: "System.Threading.Tasks.Dataflow.ForVBCS", version: "8.0.0" },

                // Nuget
                { id: "NuGet.Packaging", version: "6.9.1" },
                { id: "NuGet.Configuration", version: "6.9.1" },
                { id: "NuGet.Common", version: "6.9.1" },
                { id: "NuGet.Protocol", version: "6.9.1" },
                { id: "NuGet.Versioning", version: "6.9.1" }, 
                { id: "NuGet.CommandLine", version: "6.9.1" },
                { id: "NuGet.Frameworks", version: "6.9.1"}, // needed for qtest on .net core

                // ProjFS (virtual file system)
                { id: "Microsoft.Windows.ProjFS", version: "1.2.19351.1" },

                // RocksDb
                { id: "RocksDbSharp", version: "11.8.1-20261021.3", alias: "RocksDbSharpSigned" },
                { id: "RocksDbNative", version: "11.8.1-20261021.3" },

                { id: "JsonDiffPatch.Net", version: "2.1.0" },

                // BuildXL macOS native interop library.
                { id: "Microsoft.BuildXL.Interop.Runtime.osx-x64", version: "0.1.0-20260914.6" },

                // Event hubs
                { id: "Microsoft.Azure.Amqp", version: "2.6.1" },
                { id: "Azure.Core.Amqp", version: "1.3.0"},
                { id: "Azure.Messaging.EventHubs", version: "5.9.0" },
                // Transitive dependency of Microsoft.Azure.Storage.Common
                { id: "Microsoft.Azure.KeyVault.Core", version: "2.0.4" },
                { id: "Microsoft.IdentityModel.Logging", version: "8.25.0" },
                { id: "Microsoft.IdentityModel.Tokens", version: "8.25.0" },
                { id: "System.IdentityModel.Tokens.Jwt", version: "8.25.0" },
                { id: "Microsoft.IdentityModel.JsonWebTokens", version: "8.25.0" },

                // Key Vault
                { id: "Azure.Security.KeyVault.Secrets", version: "4.5.0" },
                { id: "Azure.Security.KeyVault.Certificates", version: "4.5.1" },
                { id: "Azure.Identity", version: "1.17.1" },
                { id: "Microsoft.Identity.Client", version: "4.78.0" },
                { id: "Microsoft.IdentityModel.Abstractions", version: "8.25.0" },
                { id: "Microsoft.Identity.Client.Extensions.Msal", version: "4.78.0" },
                { id: "Azure.Core", version: "1.50.0" },
                { id: "Azure.Identity.Broker", version: "1.1.0" },
                { id: "System.Memory.Data", version: "8.0.1" },
                { id: "System.ClientModel", version: "1.8.0" },

                // Authentication
                { id: "Microsoft.Identity.Client.Broker", version: "4.78.0" },
                { id: "Microsoft.Identity.Client.NativeInterop", version: "0.19.4" },
                { id: "Azure.ResourceManager", version: "1.13.0"},
                
                // Package sets
                ...importFile(f`config.nuget.vssdk.dsc`).pkgs,
                ...importFile(f`config.nuget.aspNetCore.dsc`).pkgs,
                ...importFile(f`config.nuget.dotnetcore.dsc`).pkgs,
                ...importFile(f`config.nuget.grpc.dsc`).pkgs,
                ...importFile(f`config.microsoftInternal.dsc`).pkgs,

                // Azure Blob Storage SDK
                { id: "Azure.Storage.Blobs", version: "12.26.0" },
                { id: "Azure.Storage.Common", version: "12.25.0" },
                { id: "Azure.Storage.Queues", version: "12.24.0" },
                { id: "System.IO.Hashing", version: "9.0.23" },
                { id: "Azure.Storage.Blobs.Batch", version: "12.10.0" },
                { id: "Azure.Storage.Blobs.ChangeFeed", version: "12.0.0-preview.34" },

                // Kusto SDK - for direct ingestion
                { id: "Microsoft.Azure.Kusto.Data", version: "14.0.3" },
                { id: "Microsoft.Azure.Kusto.Ingest", version: "14.0.3" },
                { id: "Microsoft.Azure.Kusto.Ingest.Common", version: "14.0.3" },
                { id: "Microsoft.Azure.Kusto.Cloud.Platform.Msal", version: "14.0.3" },
                { id: "Microsoft.Azure.Kusto.Cloud.Platform", version: "14.0.3" },
                { id: "Azure.Data.Tables", version: "12.10.0" },

                // xUnit shared (needed by v3 test adapter at runtime)
                { id: "xunit.abstractions", version: "2.0.3" },

                // xUnit v3
                { id: "xunit.v3", version: "3.2.2" },
                { id: "xunit.v3.assert", version: "3.2.2" },
                { id: "xunit.v3.common", version: "3.2.2" },
                { id: "xunit.v3.extensibility.core", version: "3.2.2" },
                { id: "xunit.v3.core.mtp-v1", version: "3.2.2" },
                { id: "xunit.v3.mtp-v1", version: "3.2.2" },
                { id: "xunit.v3.runner.common", version: "3.2.2" },
                { id: "xunit.v3.runner.inproc.console", version: "3.2.2" },
                { id: "xunit.v3.runner.console", version: "3.2.2" },
                { id: "xunit.analyzers", version: "1.27.0" },
                { id: "xunit.runner.visualstudio", version: "3.1.5", alias: "xunit.runner.visualstudio.v3" },
                { id: "Microsoft.Testing.Platform", version: "1.9.1" },
                { id: "Microsoft.Testing.Platform.MSBuild", version: "1.9.1" },
                { id: "Microsoft.Testing.Extensions.Telemetry", version: "1.9.1" },
                { id: "Microsoft.Testing.Extensions.TrxReport.Abstractions", version: "1.9.1" },

                // SQL
                { id: "Microsoft.Data.SqlClient", version: "5.2.1" },
                { id: "Microsoft.Data.SqlClient.SNI", version: "5.2.0" },
                { id: "Microsoft.Data.SqlClient.SNI.runtime", version: "5.2.0" },
                { id: "Microsoft.IdentityModel.Protocols.OpenIdConnect", version: "6.35.0" },
                { id: "Microsoft.IdentityModel.Protocols", version: "6.35.0" },
                { id: "Microsoft.SqlServer.Server", version: "1.0.0" },
                { id: "System.Runtime.Caching", version: "9.0.3" },

                // Sbom dependencies
                { id: "Serilog", version: "4.3.1" },
                { id: "Serilog.Sinks.Console", version: "6.0.0" },

                // microsoft test platform
                { id: "Microsoft.TestPlatform.TestHost", version: "16.4.0"},
                { id: "Microsoft.TestPlatform.ObjectModel", version: "17.13.0"},
                { id: "Microsoft.NET.Test.Sdk", version: "15.9.0" },
                { id: "Microsoft.CodeCoverage", version: "15.9.0" },

                // Transitive dependency of Microsoft.Sbom.Common
                { id: "System.Private.Uri", version: "4.3.2" },

                // CloudStore dependencies
                // Transitive dependencies of Microsoft.Net.Http
                { id: "Microsoft.Bcl", version: "1.1.10" },
                { id: "Microsoft.Bcl.AsyncInterfaces", version: "10.0.15" },

                { id: "Microsoft.Bcl.Build", version: "1.0.14" },
                // Transitive dependency of System.Formats.Nrbf
                { id: "Microsoft.Bcl.HashCode", version: "6.0.0" },

                { id: "Pipelines.Sockets.Unofficial", version: "2.2.0" },
                { id: "System.Diagnostics.PerformanceCounter", version: "6.0.0" },
                { id: "System.Threading.Channels", version: "9.0.23" },
                { id: "System.Threading.RateLimiting", version: "7.0.0" },

                { id: "System.Linq.Async", version: "4.0.0"},
                { id: "Polly", version: "7.2.2" },
                { id: "Polly.Contrib.WaitAndRetry", version: "1.1.1" },

                // Azurite node app compiled to standalone executable
                // Sources for this package are: https://github.com/Azure/Azurite
                // This packaged is produced by the pipeline: https://dev.azure.com/mseng/Domino/_build?definitionId=13199
                { id: "BuildXL.Azurite.Executables", version: "1.0.0-CI-20230614-171424" },

                // Testing
                { id: "System.Security.Cryptography.ProtectedData", version: "10.0.15" },
                { id: "System.Configuration.ConfigurationManager", version: "10.0.15" },
                { id: "System.Diagnostics.EventLog", version: "10.0.15" },

                // WARNING: FluentAssertions moved to a commercial license starting from V8.0.0
                // NEVER EVER UPDATE THIS PACKAGE BEYOND V7
                // See: https://github.com/fluentassertions/fluentassertions/pull/2943
                // See: https://xceed.com/fluent-assertions-faq/
                { id: "FluentAssertions", version: "5.3.0" },

                { id: "DotNet.Glob", version: "2.0.3" },
                { id: "Minimatch", version: "2.0.0" },
                { id: "Microsoft.ApplicationInsights", version: "2.23.0", dependentPackageIdsToIgnore: ["System.RunTime.InteropServices"] },
                { id: "Microsoft.ApplicationInsights.Agent.Intercept", version: "2.4.0" },
                { id: "Microsoft.ApplicationInsights.DependencyCollector", version: "2.22.0" },
                { id: "Microsoft.ApplicationInsights.PerfCounterCollector", version: "2.22.0" },
                { id: "Microsoft.ApplicationInsights.WindowsServer", version: "2.22.0" },
                { id: "Microsoft.ApplicationInsights.WindowsServer.TelemetryChannel", version: "2.22.0" },
                { id: "Microsoft.Extensions.Caching.Memory", version: "1.0.0" },
                { id: "Microsoft.Extensions.Caching.Abstractions", version: "1.0.0" },
                { id: "System.Security.Cryptography.Xml", version: "10.0.15" },
                { id: "System.Text.Encodings.Web", version: "10.0.15" },
                { id: "System.Security.Permissions", version: "7.0.0" },
                { id: "System.Windows.Extensions", version: "7.0.0" },
                { id: "System.Drawing.Common", version: "7.0.0" },
                { id: "Microsoft.Win32.SystemEvents", version: "7.0.0" },
                { id: "System.Security.Cryptography.Pkcs", version: "10.0.15" },
                { id: "Microsoft.Bcl.Cryptography", version: "10.0.15" },

                { id: "ILRepack", version: "2.0.16" },

                { id: "Validation", version: "2.5.42"},

                // VSTS managed API
                { id: "Microsoft.TeamFoundation.DistributedTask.WebApi", version: "19.245.0-preview",
                    dependentPackageIdsToSkip: ["*"] },

                // MSBuild. These should be used for compile references only, as at runtime one can only practically use MSBuilds from Visual Studio / dotnet CLI
                { id: "Microsoft.Build", version: "18.9.6" },
                { id: "Microsoft.Build.Runtime", version: "18.9.6" },
                { id: "Microsoft.Build.Tasks.Core", version: "18.9.6" },
                { id: "Microsoft.Build.Utilities.Core", version: "18.9.6" },
                { id: "Microsoft.Build.Framework", version: "18.9.6" },
                { id: "Microsoft.NET.StringTools", version: "18.9.6" },
                { id: "Microsoft.Build.Locator", version: "1.5.5" },
                { id: "System.Reflection.MetadataLoadContext", version: "10.0.15"},

                { id: "System.Resources.Extensions", version: "10.0.15",
                    dependentPackageIdsToSkip: ["System.Memory"]},

                // Buffers and Memory
                { id: "System.Buffers", version: "4.6.1" }, /* Change Sync: BuildXLSdk.cacheBindingRedirects() */ // A different version, because StackExchange.Redis uses it.
                { id: "System.Memory", version: "4.6.3" }, /* Change Sync: BuildXLSdk.cacheBindingRedirects() */
                { id: "System.Runtime.CompilerServices.Unsafe", version: "6.1.2" }, /* Change Sync: BuildXLSdk.cacheBindingRedirects() */
                { id: "System.IO.Pipelines", version: "10.0.15" },
                { id: "System.Numerics.Vectors", version: "4.6.1" }, /* Change Sync: BuildXLSdk.cacheBindingRedirects() */

                // Extra dependencies to make MSBuild work
                { id: "Microsoft.VisualStudio.Setup.Configuration.Interop", version: "3.2.2146"},
                { id: "System.CodeDom", version: "10.0.15"},
                { id: "System.Text.Encoding.CodePages", version: "9.0.23" },

                // Used for MSBuild input/output prediction
                // The current version of Microsoft.Build that is referenced by the prediction package does not 
                // support .NET 8 anymore, so we have to skip the dependency on Microsoft.Build when importing
                // The Build package is being explicitly added anyway (with the Net9 qualifier) when needed
                { id: "Microsoft.Build.Prediction", version: "1.2.27", dependentPackageIdsToSkip: ["Microsoft.Build"] },

                { id: "SharpZipLib", version: "1.3.3" },

                { id: "ObjectLayoutInspector", version: "0.1.4" },

                // Ninja JSON graph generation helper
                { id: "BuildXL.Tools.Ninjson", version: "1.11.6", osSkip: [ "macOS" ] },
                { id: "BuildXL.Tools.AppHostPatcher", version: "2.0.0" },

                // ANTLR
                { id: "Antlr4.Runtime.Standard", version: "4.7.2" },

                // For C++ testing
                { id: "boost", version: "1.71.0.0" },

                // Needed for SBOM Generation
                { id: "Microsoft.Extensions.Logging.Abstractions", version: "10.0.14" },
                { id: "packageurl-dotnet", version: "2.0.0" },
                { id: "System.Reactive", version: "6.1.0" },

                // CredScan
                { id: "Crc32.NET", version: "1.2.0" },

                // Windows CoW on ReFS
                { id: "Microsoft.CopyOnWrite", version: "0.6.0" },

                // Windows SDK
                // CODESYNC: This version should be updated together with the version number in Public/Sdk/Experimental/Msvc/WindowsSdk/windowsSdk.dsc
                { id: "Microsoft.Windows.SDK.cpp", version: "10.0.22621.755", osSkip: [ "macOS", "unix" ] },
                { id: "Microsoft.Windows.SDK.CPP.x86", version: "10.0.22621.755", osSkip: [ "macOS", "unix" ] },
                { id: "Microsoft.Windows.SDK.CPP.x64", version: "10.0.22621.755", osSkip: [ "macOS", "unix" ] },

                // AdoBuildRunner brings these along
                { id: "System.CommandLine", version: "2.0.0-beta4.22272.1" },
                { id: "Microsoft.Extensions.Http", version: "8.0.0", alias: "Microsoft.Extensions.Http.v8" },
                { id: "Microsoft.Extensions.Http.Resilience", version: "8.0.0", dependentPackageIdsToSkip: ["Microsoft.Extensions.Http"] },
                { id: "Microsoft.Extensions.Http.Diagnostics", version: "8.0.0", dependentPackageIdsToSkip: ["Microsoft.Extensions.Http"] },
                { id: "Microsoft.Extensions.Resilience", version: "8.0.0" },
                { id: "Microsoft.Extensions.Diagnostics", version: "8.0.0" },
                { id: "Microsoft.Extensions.Logging.Configuration", version: "8.0.0" },
                { id: "Microsoft.Extensions.Diagnostics.ExceptionSummarization", version: "8.0.0" },
                { id: "Microsoft.Extensions.Diagnostics.Abstractions", version: "8.0.0" },
                { id: "Microsoft.Extensions.Compliance.Abstractions", version: "8.0.0" },
                { id: "Microsoft.Extensions.DependencyInjection.AutoActivation", version: "8.0.0"},
                { id: "Microsoft.Extensions.Telemetry", version: "8.0.0" },
                { id: "Microsoft.Extensions.AmbientMetadata.Application", version: "8.0.0" },
                { id: "Microsoft.Extensions.DiagnosticAdapter", version: "3.1.32" },
                { id: "Microsoft.Extensions.Telemetry.Abstractions", version: "8.0.0" },
                { id: "Microsoft.Extensions.Options.ConfigurationExtensions", version: "8.0.0" },
                { id: "Polly.Core", version: "8.0.0" },
                { id: "Polly.Extensions", version: "8.0.0" },
                { id: "Microsoft.Bcl.TimeProvider", version: "8.0.1" },
                { id: "Polly.RateLimiting", version: "8.0.0" },
                { id: "Microsoft.IO.RecyclableMemoryStream", version: "3.0.1" },

                // Compression streams
                { id: "ZstdSharp.Port", version: "0.8.4" },

                // dotnet-gcdump
                { id: "dotnet-gcdump", version: "9.0.661903"},
                // dotnet-stack
                { id: "dotnet-stack", version: "9.0.652701"},
            ],
        },

        importFile(f`config.microsoftInternal.dsc`).resolver,

        // .NET Runtimes.
        { kind: "SourceResolver", modules: [f`Public\Sdk\SelfHost\Libraries\Dotnet-Runtime-8-External\module.config.dsc`] },
        { kind: "SourceResolver", modules: [f`Public\Sdk\SelfHost\Libraries\Dotnet-Runtime-9-External\module.config.dsc`] },
        { kind: "SourceResolver", modules: [f`Public\Sdk\SelfHost\Libraries\Dotnet-Runtime-10-External\module.config.dsc`] },
        { kind: "SourceResolver", modules: [f`Public\Sdk\SelfHost\Libraries\Dotnet-Runtime-11-External\module.config.dsc`] },

        {
            kind: "Download",

            downloads: [
                // XNU kernel sources
                {
                    moduleName: "Apple.Darwin.Xnu",
                    url: "https://github.com/apple/darwin-xnu/archive/xnu-4903.221.2.tar.gz",
                    hash: "VSO0:D6D26AEECA99240D2D833B6B8B811609B9A6E3516C0EE97A951B64F9AA4F90F400",
                    archiveType: "tgz",
                },

                // DotNet Core Runtime 11.0.0
                {
                    moduleName: "DotNet-Runtime.win-x64.11.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/11.0.0/dotnet-runtime-11.0.0-win-x64.zip",
                    hash: "VSO0:0B2549BA0497FA206B32F4B7EC99BD05FA24B2E5ED0B4BE732EAB26A813D186900",
                    archiveType: "zip",
                    requiredFiles: [r`dotnet.exe`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-x64.11.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/11.0.0/dotnet-runtime-11.0.0-osx-x64.tar.gz",
                    hash: "VSO0:A30BCE12CD0C42D19FEF633E971B734675425C962D653D40EF1C3D2816C0B5DF00",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-arm64.11.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/11.0.0/dotnet-runtime-11.0.0-osx-arm64.tar.gz",
                    hash: "VSO0:92E2FA49B60E0F34ED893389B07C2238F09790DAEBE28C31B1AB870D94247E6C00",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.linux-x64.11.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/11.0.0/dotnet-runtime-11.0.0-linux-x64.tar.gz",
                    hash: "VSO0:A892D613662D76848A3820EF5AFB54832D6537F097E65BEF56D4241C52A3368000",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },

                // DotNet Core Runtime 10.0.15
                {
                    moduleName: "DotNet-Runtime.win-x64.10.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.15/dotnet-runtime-10.0.15-win-x64.zip",
                    hash: "VSO0:84EFE0380C74C08C869078E52B5FEA342A0C1C29CB2CFCB0A2AAA4829EDD374300",
                    archiveType: "zip",
                    requiredFiles: [r`dotnet.exe`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-x64.10.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.15/dotnet-runtime-10.0.15-osx-x64.tar.gz",
                    hash: "VSO0:3207A600DE22C8D113E1D4E314A78F5266E5F0A1E6BC9D854CAA047554B7C41200",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-arm64.10.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.15/dotnet-runtime-10.0.15-osx-arm64.tar.gz",
                    hash: "VSO0:0F2F4DC6F70DBFB0439EF4B90FF83FA8E73FD5427C22EAE2AB0166EB2336237200",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.linux-x64.10.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.15/dotnet-runtime-10.0.15-linux-x64.tar.gz",
                    hash: "VSO0:0FAB77C66C10226D5561897F9E8756E61DB5E6D6732F7883CCEE4341BFD8EDE000",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },

                // DotNet Core Runtime 9.0.23
                {
                    moduleName: "DotNet-Runtime.win-x64.9.0", 
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/9.0.23/dotnet-runtime-9.0.23-win-x64.zip",
                    hash: "VSO0:21D55A942EC615A37EC26586F4E38E913E5EAF5394CF21241C736DD2CEA2793D00",
                    archiveType: "zip",
                    requiredFiles: [r`dotnet.exe`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-x64.9.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/9.0.23/dotnet-runtime-9.0.23-osx-x64.tar.gz",
                    hash: "VSO0:52D514F7C6D4AF91F9B7FA31FBB25BB5674B3662058249DDE202632FAF831D6B00",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-arm64.9.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/9.0.23/dotnet-runtime-9.0.23-osx-arm64.tar.gz",
                    hash: "VSO0:D87B78F1D29DFF55B68716B2A42EB7CCE186E9F1B1C4A2A0437A8570169BD02C00",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.linux-x64.9.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/9.0.23/dotnet-runtime-9.0.23-linux-x64.tar.gz",
                    hash: "VSO0:FAC1D9D77266D04A97EB8E06225C9EE85AE7F99A3F496FB094B9B24E4280E27800",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },

                // DotNet Core Runtime 8.0.34
                {
                    moduleName: "DotNet-Runtime.win-x64.8.0", 
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-win-x64.zip",
                    hash: "VSO0:46B0CDF7F1F5D2540360D6F6CDD5248A1579C3DFBA9383E71E31D244D43868FF00",
                    archiveType: "zip",
                    requiredFiles: [r`dotnet.exe`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-x64.8.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-osx-x64.tar.gz",
                    hash: "VSO0:B37493523B0182B63D83361DB622B72672760CF4A5EC755285E5A9C64AD644DD00",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.osx-arm64.8.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-osx-arm64.tar.gz",
                    hash: "VSO0:E5DFCCAD2C023026F16FAC1392DAB98A5D9D74C91A0074B22125FA8DADBE16EE00",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },
                {
                    moduleName: "DotNet-Runtime.linux-x64.8.0",
                    url: "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-linux-x64.tar.gz",
                    hash: "VSO0:DEF07FDE31B6FD73789A2E68E0275E087058E4D417A6867A0C48AE7CE4EB36E200",
                    archiveType: "tgz",
                    requiredFiles: [r`dotnet`],
                },

                // NodeJs
                {
                    moduleName: "NodeJs.win-x64",
                    url: "https://nodejs.org/dist/v24.22.1/node-v24.22.1-win-x64.zip",
                    hash: "VSO0:A01B03925DDA793E1466B42066D00C856CB3EF3CA899F13CAEF15BD94DAA821F00",
                    archiveType: "zip",
                },
                {
                    moduleName: "NodeJs.osx-x64",
                    url: "https://nodejs.org/dist/v24.22.1/node-v24.22.1-darwin-x64.tar.gz",
                    hash: "VSO0:7F3C94D91664037BCCC56C51D640FD5983EC1D14A98278B0068734182B714C6400",
                    archiveType: "tgz",
                },
                {
                    moduleName: "NodeJs.osx-arm64",
                    url: "https://nodejs.org/dist/v24.22.1/node-v24.22.1-darwin-arm64.tar.gz",
                    hash: "VSO0:E10738210792B42BB83F1A79AE788DFB0BE67244393E25619BDBEC9CA012A07B00",
                    archiveType: "tgz",
                },
                {
                    moduleName: "NodeJs.linux-x64",
                    url: "https://nodejs.org/dist/v24.22.1/node-v24.22.1-linux-x64.tar.gz",
                    hash: "VSO0:FFF81473DE286B1D4C0B92B50822E8B2DF960119DF85504AA8518A39C632D52500",
                    archiveType: "tgz",
                },
                {
                    moduleName: "YarnTool",
                    extractedValueName: "yarnPackage",
                    url: importFile(f`config.microsoftInternal.dsc`).isMicrosoftInternal
                        ? 'https://cloudbuild.pkgs.visualstudio.com/_packaging/BuildXL.Selfhost/npm/registry/yarn/-/yarn-1.22.19.tgz'
                        : Environment.getFlag("[Sdk.BuildXL]usePublicDepsOnlyFeed")
                            // CODESYNC: .azdo/scripts/SetVariablePats.ps1
                            ? 'https://1essharedassets.pkgs.visualstudio.com/1esPkgs/_packaging/BuildXL.Internal.PublicDepsOnly/npm/registry/yarn/-/yarn-1.22.19.tgz'
                            : 'https://registry.npmjs.org/yarn/-/yarn-1.22.19.tgz',
                    archiveType: "tgz"
                },
                {
                    moduleName: "MinGit.win-x64",
                    url: 'https://github.com/git-for-windows/git/releases/download/v2.43.0.windows.1/MinGit-2.43.0-64-bit.zip',
                    hash: 'VSO0:15D4663615814ADAE92F449B78A2668C515BD475DFDAC30384EFF84C8413546700',
                    archiveType: "zip"
                },

                // eBPF sandbox
                // CODESYNC: Public/Src/Sandbox/Linux/ebpf/BuildXL.Sandbox.Linux.eBPF.dsc
                {
                    moduleName: "libbpf",
                    url: "https://github.com/libbpf/libbpf/archive/refs/tags/v1.6.3.tar.gz",
                    hash: "VSO0:E368A33CD6669E034C3CDB82EDAA233C547682BFACB32E278B13D705C1A29C3600",
                    archiveType: "tgz",
                    requiredFiles: [
                        r`libbpf-1.6.3/src/bpf.h`,
                        r`libbpf-1.6.3/src/libbpf.h`,
                        r`libbpf-1.6.3/src/btf.h`,
                        r`libbpf-1.6.3/src/libbpf_common.h`,
                        r`libbpf-1.6.3/src/libbpf_legacy.h`,
                        r`libbpf-1.6.3/src/bpf_helpers.h`,
                        r`libbpf-1.6.3/src/bpf_helper_defs.h`,
                        r`libbpf-1.6.3/src/bpf_tracing.h`,
                        r`libbpf-1.6.3/src/bpf_endian.h`,
                        r`libbpf-1.6.3/src/bpf_core_read.h`,
                        r`libbpf-1.6.3/src/skel_internal.h`,
                        r`libbpf-1.6.3/src/libbpf_version.h`,
                        r`libbpf-1.6.3/src/usdt.bpf.h`,
                    ],
                },
                {
                    moduleName: "bpftool",
                    url: "https://github.com/libbpf/bpftool/releases/download/v7.5.0/bpftool-v7.5.0-amd64.tar.gz",
                    hash: "VSO0:DC8B3E7A8B7BC8DC8F7943656AD11FEDA58064FFAB0D8EF3DE8B75FFA0237E0800",
                    archiveType: "tgz",
                    requiredFiles: [r`bpftool`],
                }
            ],
        },
    ],

    qualifiers: {
        defaultQualifier: {
            configuration: "debug",
            targetFramework: "net10.0",
            targetRuntime:
                Context.getCurrentHost().os === "win" ? "win-x64" :
                Context.getCurrentHost().os === "macOS" ? "osx-x64" : "linux-x64",
        },
        namedQualifiers: {
            Debug: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "win-x64",
            },
            DebugNet472: {
                configuration: "debug",
                targetFramework: "net472",
                targetRuntime: "win-x64",
            },
            DebugNet9: {
                configuration: "debug",
                targetFramework: "net9.0",
                targetRuntime: "win-x64",
            },
            DebugNet8: {
                configuration: "debug",
                targetFramework: "net8.0",
                targetRuntime: "win-x64",
            },
            DebugNet10: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "win-x64",
            },
            DebugNet11: {
                configuration: "debug",
                targetFramework: "net11.0",
                targetRuntime: "win-x64",
            },
            DebugDotNetCoreMac: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "osx-x64",
            },
            DebugDotNetCoreMacNet9: {
                configuration: "debug",
                targetFramework: "net9.0",
                targetRuntime: "osx-x64",
            },
            DebugDotNetCoreMacNet8: {
                configuration: "debug",
                targetFramework: "net8.0",
                targetRuntime: "osx-x64",
            },
            DebugDotNetCoreMacNet10: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "osx-x64",
            },
            DebugDotNetCoreMacNet11: {
                configuration: "debug",
                targetFramework: "net11.0",
                targetRuntime: "osx-x64",
            },
            DebugDotNetCoreMacArm64: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "osx-arm64",
            },
            DebugDotNetCoreMacArm64Net11: {
                configuration: "debug",
                targetFramework: "net11.0",
                targetRuntime: "osx-arm64",
            },
            DebugLinux: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "linux-x64",
            },
            DebugLinuxNet9: {
                configuration: "debug",
                targetFramework: "net9.0",
                targetRuntime: "linux-x64",
            },
            DebugLinuxNet8: {
                configuration: "debug",
                targetFramework: "net8.0",
                targetRuntime: "linux-x64",
            },
            DebugLinuxNet10: {
                configuration: "debug",
                targetFramework: "net10.0",
                targetRuntime: "linux-x64",
            },
            DebugLinuxNet11: {
                configuration: "debug",
                targetFramework: "net11.0",
                targetRuntime: "linux-x64",
            },
            // Release
            Release: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "win-x64",
            },
            ReleaseNet472: {
                configuration: "release",
                targetFramework: "net472",
                targetRuntime: "win-x64",
            },
            ReleaseNet9: {
                configuration: "release",
                targetFramework: "net9.0",
                targetRuntime: "win-x64",
            },
            ReleaseNet8: {
                configuration: "release",
                targetFramework: "net8.0",
                targetRuntime: "win-x64",
            },
            ReleaseNet10: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "win-x64",
            },
            ReleaseNet11: {
                configuration: "release",
                targetFramework: "net11.0",
                targetRuntime: "win-x64",
            },
            ReleaseDotNetCoreMac: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "osx-x64",
            },
            ReleaseDotNetCoreMacNet9: {
                configuration: "release",
                targetFramework: "net9.0",
                targetRuntime: "osx-x64",
            },
            ReleaseDotNetCoreMacNet8: {
                configuration: "release",
                targetFramework: "net8.0",
                targetRuntime: "osx-x64",
            },
            ReleaseDotNetCoreMacNet10: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "osx-x64",
            },
            ReleaseDotNetCoreMacNet11: {
                configuration: "release",
                targetFramework: "net11.0",
                targetRuntime: "osx-x64",
            },
            ReleaseDotNetCoreMacArm64: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "osx-arm64",
            },
            ReleaseDotNetCoreMacArm64Net11: {
                configuration: "release",
                targetFramework: "net11.0",
                targetRuntime: "osx-arm64",
            },
            ReleaseLinux: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "linux-x64",
            },
            ReleaseLinuxNet9: {
                configuration: "release",
                targetFramework: "net9.0",
                targetRuntime: "linux-x64",
            },
            ReleaseLinuxNet8: {
                configuration: "release",
                targetFramework: "net8.0",
                targetRuntime: "linux-x64",
            },
            ReleaseLinuxNet10: {
                configuration: "release",
                targetFramework: "net10.0",
                targetRuntime: "linux-x64",
            },
            ReleaseLinuxNet11: {
                configuration: "release",
                targetFramework: "net11.0",
                targetRuntime: "linux-x64",
            },
        }
    },

    mounts: [
        ...importFile(f`unix.mounts.dsc`).mounts,
        {
            name: a`DeploymentRoot`,
            path: p`Out/Bin`,
            trackSourceFileChanges: true,
            isWritable: true,
            isReadable: true,
            isScrubbable: true,
        },
        {
            name: a`CgNpmRoot`,
            path: p`cg/npm`,
            trackSourceFileChanges: true,
            isWritable: false,
            isReadable: true
        },
        {
            // Special scrubbable mount with the content that can be cleaned up by running bxl.exe /scrub
            name: a`ScrubbableDeployment`,
            path: Context.getCurrentHost().os !== "macOS" ? p`Out/Objects/TempDeployment` : p`Out/Objects.noindex/TempDeployment`,
            trackSourceFileChanges: true,
            isWritable: true,
            isReadable: true,
            isScrubbable: true,
        },
        {
            name: a`SdkRoot`,
            path: p`Public/Sdk/Public`,
            trackSourceFileChanges: true,
            isWritable: false,
            isReadable: true,
        },
        {
            name: a`Example`,
            path: p`Example`,
            trackSourceFileChanges: true,
            isWritable: false,
            isReadable: true
        },
        {
            name: a`Sandbox`,
            path: p`Public/Src/Sandbox`,
            trackSourceFileChanges: true,
            isWritable: false,
            isReadable: true
        },
        {
            name: a`NodeJsForUnitTests`,
            path: p`Out/NodeJsForUnitTests`,
            trackSourceFileChanges: true,
            isWritable: true,
            isReadable: true,
            isScrubbable: true,
        },
        {
            name: a`ebpfheaders`,
            path: p`Out/headers/linux-x64`,
            trackSourceFileChanges: false,
            isWritable: true,
            isReadable: true,
            isScrubbable: true
        },
        ...(Environment.getStringValue("BUILDXL_DROP_CONFIG") !== undefined ? 
        [
            {
                // Path used in CloudBuild for things like drop configuration files. These files should not be tracked.
                name: a`CloudBuild`,
                path: Environment.getPathValue("BUILDXL_DROP_CONFIG").parent,
                trackSourceFileChanges: false,
                isWritable: false,
                isReadable: true
            }
        ] : []),
        {
            name: a`ThirdParty_mono`,
            path: p`third_party/mono@abad3612068e7333956106e7be02d9ce9e346f92`,
            trackSourceFileChanges: true,
            isWritable: false,
            isReadable: true
        },
        ...(Environment.hasVariable("TOOLPATH_GUARDIAN") ? 
        [
            {
                name: a`GuardianDrop`,
                path: Environment.getPathValue("TOOLPATH_GUARDIAN").parent,
                isReadable: true,
                isWritable: true,
                trackSourceFileChanges: true
            }
        ] : []),
        ...(Environment.hasVariable("ESRP_POLICY_CONFIG") ?
        [
            {
                name: a`EsrpPolicyConfig`,
                path: Environment.getPathValue("ESRP_POLICY_CONFIG").parent,
                isReadable: true,
                isWritable: false,
                trackSourceFileChanges: true
            }
        ] : []),
        ...(Environment.hasVariable("ESRP_SESSION_CONFIG") ? 
        [
            { 
                name: a`EsrpSessionConfig`,
                path: Environment.getPathValue("ESRP_SESSION_CONFIG").parent,
                isReadable: true,
                isWritable: false,
                trackSourceFileChanges: true
            }
        ] : []),
        ...(Environment.getFlag("ENABLE_ESRP") && Environment.hasVariable("SIGN_TOOL_PATH") ? 
        [
            { 
                name: a`EsrpTool`,
                path: p`${Environment.expandEnvironmentVariablesInString(Environment.getStringValue("SIGN_TOOL_PATH"))}`.parent,
                isReadable: true,
                isWritable: false,
                trackSourceFileChanges: true
            }
        ] : []),
        // CODESYNC: Public/Src/Sandbox/Linux/ebpf/deployment.dsc
        ...(Environment.hasVariable("BuildXLEbpfSandboxDeploymentOverridePath") ?
        [
            // Contains files that might be copied over during the build.
            {
                name: a`BuildXLEbpfSandboxDeploymentOverrideDirectory`,
                path: Environment.getPathValue("BuildXLEbpfSandboxDeploymentOverridePath"),
                isReadable: true,
                isWritable: false,
                trackSourceFileChanges: true
            }
        ] : []),
    ],

    searchPathEnumerationTools: [
        r`cl.exe`,
        r`lib.exe`,
        r`link.exe`,
        r`sn.exe`,
        r`csc.exe`,
        r`BuildXL.LogGen.exe`,
        r`csc.exe`,
        r`ccrefgen.exe`,
        r`ccrewrite.exe`,
        r`FxCopCmd.exe`,
        r`NuGet.exe`
    ],

    ide: {
        // Let the /VS flag generate the projects in the source tree so that add/remove C# file works properly.
        canWriteToSrc: true,
        dotSettingsFile: f`Public/Sdk/SelfHost/BuildXL/BuildXL.sln.DotSettings`,
    },

    cacheableFileAccessAllowlist: Context.getCurrentHost().os !== "win" ? [] : [
        // Allow the debugger to be able to be launched from BuildXL Builds
        {
            name: "JitDebugger",
            toolPath: f`${Environment.getDirectoryValue("SystemRoot")}/system32/vsjitdebugger.exe`,
            pathRegex: `.*${Environment.getStringValue("CommonProgramFiles").replace("\\", "\\\\")}\\\\Microsoft Shared\\\\VS7Debug\\\\.*`
        },
        // cl.exe may write temporary files under its working directory
        {
            name: "cl.exe",
            toolPath: a`cl.exe`,
            pathRegex: ".*.tmp"
        }
    ]
});
