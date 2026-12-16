// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as Native from "Sdk.Native";
import {Transformer} from "Sdk.Transformers";

namespace Core {
    export declare const qualifier: BuildXLSdk.PlatformDependentQualifier;

    const headers = glob(d`.`, "*.h");

    /** All DetoursServices *.h files plus Sandbox/Common headers, consumed by native libraries and the Detours unit-test specs (UnitTests/BuildXL.Detours.UnitTests.dsc, Arm64DetoursTests/BuildXL.Arm64DetoursTests.dsc). */
    @@public
    export const includes = [
        Transformer.sealPartialDirectory(d`.`, headers),
        importFrom("BuildXL.Sandbox.Common").Include.includes,
    ];

    export const pathToDeviceMapLib: PathAtom = a`${qualifier.platform.replace("x", qualifier.configuration)}`;
    const useDeviceMap = BuildXLSdk.Flags.isMicrosoftInternal
        && (qualifier.platform === "x86" || qualifier.platform === "x64");

    const buildXlForkSharedSettings = Runtime.isHostOsWindows && Detours.BuildXlFork.nativeDllBuilderDefaultValue.merge<Native.Dll.Arguments>({
            includes: [
                ...headers,
                importFrom("BuildXL.Sandbox.Common").Include.includes,
                ...addIfLazy(useDeviceMap, () => [
                    importFrom("BuildXL.DeviceMap").Contents.all,
                ]),
                Detours.Include.includes,
                Detours.Integration.includes,
                importFrom("WindowsSdk").UM.include,
                importFrom("WindowsSdk").Shared.include,
                importFrom("WindowsSdk").Ucrt.include,
                importFrom("VisualCpp").include,
            ],
            preprocessorSymbols: [
                {name: "DETOURSSERVICES_EXPORTS"},
                {name: "BUILDXL_DETOURS_BUILD_XL_FORK"},
                ...addIf(useDeviceMap,
                    {name: "FEATURE_DEVICE_MAP"}
                ),
            ],
            libraries: [
                Detours.BuildXlFork.lib.binaryFile,
                ...importFrom("WindowsSdk").UM.standardLibs,
                ...addIfLazy(useDeviceMap, () => [
                    importFrom("BuildXL.DeviceMap").Contents.all.getFile(r`${pathToDeviceMapLib}/DeviceMap.lib`),
                ]),
                importFrom("VisualCpp").lib,
                importFrom("WindowsSdk").Ucrt.lib,
            ],
    });

    const pinnedPublicDetoursSharedSettings = Runtime.isHostOsWindows && Detours.PinnedPublic.nativeDllBuilderDefaultValue.merge<Native.Dll.Arguments>({
            includes: [
                ...headers,
                importFrom("BuildXL.Sandbox.Common").Include.includes,
                ...addIfLazy(useDeviceMap, () => [
                    importFrom("BuildXL.DeviceMap").Contents.all,
                ]),
                Detours.PinnedPublic.includes,
                Detours.Integration.includes,
                importFrom("WindowsSdk").UM.include,
                importFrom("WindowsSdk").Shared.include,
                importFrom("WindowsSdk").Ucrt.include,
                importFrom("VisualCpp").include,
            ],
            preprocessorSymbols: [
                {name: "DETOURSSERVICES_EXPORTS"},
                {name: "BUILDXL_DETOURS_PINNED_PUBLIC"},
                ...addIf(useDeviceMap,
                    {name: "FEATURE_DEVICE_MAP"}
                ),
            ],
            libraries: [
                Detours.PinnedPublic.lib.binaryFile,
                ...importFrom("WindowsSdk").UM.standardLibs,
                ...addIfLazy(qualifier.platform === "arm64", () => [
                    importFrom("WindowsSdk").UM.lib.getFile(r`runtimeobject.lib`),
                ]),
                ...addIfLazy(useDeviceMap, () => [
                    importFrom("BuildXL.DeviceMap").Contents.all.getFile(r`${pathToDeviceMapLib}/DeviceMap.lib`),
                ]),
                importFrom("VisualCpp").lib,
                importFrom("WindowsSdk").Ucrt.lib,
            ],
    });

    const nativesSources = [
        f`Assertions.cpp`,
        f`DebuggingHelpers.cpp`,
        f`DetoursServices.cpp`,
        f`DetouredScope.cpp`,
        f`StringOperations.cpp`,
        f`stdafx.cpp`,
        f`MetadataOverrides.cpp`,
        f`PolicySearch.cpp`,
        f`DeviceMap.cpp`,
        f`SendReport.cpp`,
        f`DetouredProcessInjector.cpp`,
        f`DetouredProcessInjectorPolicy.cpp`,
        f`ProcessArchitecture.cpp`,
        f`ProcessArchitectureDetector.cpp`,
        f`ProcessImageReader.cpp`,
        f`ProcessInjectionPlanner.cpp`,
        f`ProcessPayloadValidator.cpp`,
        f`ProcessInjectionDiagnostics.cpp`,
        f`SubstituteProcessExecution.cpp`,
        f`PathTree.cpp`,
        f`TreeNode.cpp`
    ];

    const nativesExports = [
        {name: "DllMain"},
        {name: "IsDetoursDebug"},
        {name: "CreateDetachedProcess"},
        {name: "FindFileAccessPolicyInTree"},
        {name: "NormalizeAndHashPath"},
        {name: "AreBuffersEqual"},
        {name: "RemapDevices"},
        {name: "CreateDetouredProcess"},
        {name: "DetouredProcessInjector_Create"},
        {name: "DetouredProcessInjector_CreateWithArchitecturePaths"},
        {name: "DetouredProcessInjector_Destroy"},
        {name: "DetouredProcessInjector_Inject"},
    ];

    /** Legacy fork bridge for managed process creation/injection; deployment.dsc deploys it alongside the WinDetours2 bridge for sandbox-kind selection. */
    @@public
    export const buildXlForkNativeBridgeDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        buildXlForkSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: PathAtom.create("BuildXLNatives.dll"),
            preprocessorSymbols: [{name: "BUILDXL_NATIVES_LIBRARY"}],
            sources: nativesSources,
            exports: nativesExports,
        })
    );

    /** Pinned public Detours bridge for managed process creation/injection; deployment.dsc deploys it for WinDetours2 sandbox-kind selection. */
    @@public
    export const pinnedPublicDetoursNativeBridgeDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        pinnedPublicDetoursSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: PathAtom.create("BuildXLNatives2.dll"),
            preprocessorSymbols: [{name: "BUILDXL_NATIVES_LIBRARY"}],
            sources: nativesSources,
            exports: nativesExports,
        })
    );

    /**
     * Remaps DetourUpdateProcessWithDll / BuildXLDetourUpdateProcessWithDllEx imports to failing test implementations.
     * UnitTests/BuildXL.Detours.UnitTests.dsc consumes this bridge to exercise injection-failure paths.
     */
    @@public
    export const importUpdateFailureTestDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        pinnedPublicDetoursSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: a`ImportUpdateFailureTestNatives.dll`,
            preprocessorSymbols: [
                {name: "BUILDXL_NATIVES_LIBRARY"},
                {name: "DetourUpdateProcessWithDll", value: "TestDetourUpdateProcessWithDll"},
                {name: "BuildXLDetourUpdateProcessWithDllEx", value: "TestBuildXLDetourUpdateProcessWithDllEx"},
            ],
            includes: [f`ProcessArchitectureDetector.cpp`, f`TestNatives/ProcessArchitectureTestFixture.h`],
            sources: [
                ...nativesSources.filter(source => source.name !== a`ProcessArchitectureDetector.cpp`),
                f`TestNatives/ProcessArchitectureTestNatives.cpp`,
                f`TestNatives/ImportUpdateFailureTestNatives.cpp`,
            ],
            exports: [
                ...nativesExports,
                {name: "ExerciseImportUpdateFailure"},
            ],
        })
    );

    const traceBridgeSources = [
        ...nativesSources,
        f`TestNatives/DetoursTraceBridgeTestNatives.cpp`,
    ];

    const traceBridgeExports = [
        ...nativesExports,
        {name: "BuildXLDetourTraceInitialize"},
        {name: "BuildXLDetourTraceRelease"},
        {name: "BuildXLDetourTraceEnabled"},
        {name: "BuildXLDetourTraceMessage"},
        {name: "DetoursTraceLegacyMessage"},
    ];

    /** Legacy fork trace bridge consumed by UnitTests/BuildXL.Detours.UnitTests.dsc for native trace-provider lifecycle tests. */
    @@public
    export const buildXlForkTraceBridgeTestDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        buildXlForkSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: a`DetoursTraceBridgeTestNatives.BuildXLFork.dll`,
            preprocessorSymbols: [{name: "BUILDXL_NATIVES_LIBRARY"}],
            includes: [
                Transformer.sealPartialDirectory(d`../Detours/Lib`, [
                    f`../Detours/Lib/tracing.h`,
                    f`../Detours/Lib/target.h`,
                ]),
            ],
            sources: traceBridgeSources,
            exports: traceBridgeExports,
        })
    );

    /** Pinned public Detours trace bridge consumed by UnitTests/BuildXL.Detours.UnitTests.dsc for native trace-provider lifecycle tests. */
    @@public
    export const pinnedPublicDetoursTraceBridgeTestDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        pinnedPublicDetoursSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: a`DetoursTraceBridgeTestNatives.PinnedPublicDetours.dll`,
            preprocessorSymbols: [{name: "BUILDXL_NATIVES_LIBRARY"}],
            sources: traceBridgeSources,
            exports: traceBridgeExports,
        })
    );

    /** Native policy/architecture helpers linked and deployed by UnitTests/BuildXL.Detours.UnitTests.dsc; the test runner does not itself run under Detours. */
    @@public
    export const testDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
    {
        outputFileName: PathAtom.create("BuildXLTestNatives.dll"),
        preprocessorSymbols: [
            {name: "BUILDXL_NATIVES_LIBRARY"},
            {name: "BUILDXL_DETOURS_TEST_EXPORTS"},
            {name: "TEST"}],
        includes: [
            f`PathTree.h`,
            f`TreeNode.h`,
            f`stdafx.h`,
            f`stdafx-win.h`,
            f`targetver.h`,
            f`UtilityHelpers.h`,
            f`DataTypes.h`,
            f`DetoursTestApi.h`,
            f`ProcessArchitecture.h`,
            f`ProcessArchitectureDetector.cpp`,
            f`ProcessArchitectureDetector.h`,
            f`TestNatives/ProcessArchitectureTestFixture.h`,
            f`ProcessImageReader.h`,
            f`ProcessInjectionPlanner.h`,
            f`ProcessPayloadValidator.h`,
            f`UniqueHandle.h`,
            f`StringOperations.h`,
            f`DebuggingHelpers.h`,
            f`Assertions.h`,
            Detours.Include.includes,
            Detours.Integration.includes,
            importFrom("WindowsSdk").UM.include,
            importFrom("WindowsSdk").Shared.include,
            importFrom("WindowsSdk").Ucrt.include,
            importFrom("VisualCpp").include,
        ],
        sources: [
            f`Assertions.cpp`,
            f`ProcessArchitecture.cpp`,
            f`TestNatives/ProcessArchitectureTestNatives.cpp`,
            f`ProcessImageReader.cpp`,
            f`ProcessInjectionPlanner.cpp`,
            f`ProcessPayloadValidator.cpp`,
            f`StringOperations.cpp`,
            f`PathTree.cpp`,
            f`TreeNode.cpp`
        ],
        libraries: [
            ...importFrom("WindowsSdk").UM.standardLibs,
            importFrom("VisualCpp").lib,
            importFrom("WindowsSdk").Ucrt.lib
        ]
    });

    /** Export-enumeration/import-writer helpers linked and deployed by UnitTests/BuildXL.Detours.UnitTests.dsc for pinned public Detours tests. */
    @@public
    export const pinnedPublicDetoursTestDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        pinnedPublicDetoursSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: PathAtom.create("PinnedPublicDetoursTestNatives.dll"),
            sources: [
                f`TestNatives/PinnedPublicDetoursTestNatives.cpp`,
            ],
            exports: [
                {name: "PinnedPublicDetoursEnumerateExports"},
                {name: "PinnedPublicDetoursUpdateImportsForMachine"},
                {name: "PinnedPublicDetoursUpdateImportsLegacy"},
            ],
        })
    );

    const detoursServicesSources = [
        f`Assertions.cpp`,
        f`CanonicalizedPath.cpp`,
        f`PolicyResult.cpp`,
        f`PolicyResult_common.cpp`,
        f`DebuggingHelpers.cpp`,
        f`DetoursServices.cpp`,
        f`DetouredFunctions.cpp`,
        f`DetoursHelpers.cpp`,
        f`FileAccessHelpers.cpp`,
        f`DetouredScope.cpp`,
        f`StringOperations.cpp`,
        f`SendReport.cpp`,
        f`stdafx.cpp`,
        f`MetadataOverrides.cpp`,
        f`HandleOverlay.cpp`,
        f`PolicySearch.cpp`,
        f`DeviceMap.cpp`,
        f`DetouredProcessInjector.cpp`,
        f`DetouredProcessInjectorPolicy.cpp`,
        f`ProcessArchitecture.cpp`,
        f`ProcessArchitectureDetector.cpp`,
        f`ProcessImageReader.cpp`,
        f`ProcessInjectionPlanner.cpp`,
        f`ProcessPayloadValidator.cpp`,
        f`ProcessInjectionDiagnostics.cpp`,
        f`SubstituteProcessExecution.cpp`,
        f`FilesCheckedForAccess.cpp`,
        f`PathTree.cpp`,
        f`TreeNode.cpp`
    ];

    const detoursServicesExports = [
        {name: "DllMain"},
        {name: "CreateDetouredProcess"},
        {name: "DetouredProcessInjector_Create"},
        {name: "DetouredProcessInjector_CreateWithArchitecturePaths"},
        {name: "DetouredProcessInjector_Destroy"},
        {name: "DetouredProcessInjector_Inject"},
    ];

    const tracePayloadSources = [
        ...detoursServicesSources.filter(source => source.name !== a`DetoursServices.cpp`),
        f`TestNatives/DetoursTracePayloadTestNatives.cpp`,
    ];

    const tracePayloadExports = [
        {name: "DllMain"},
        {name: "BuildXLDetourTraceInitialize"},
        {name: "DetoursTracePayloadDetach"},
    ];

    /** Legacy fork trace payload deployed by UnitTests/BuildXL.Detours.UnitTests.dsc to exercise explicit trace teardown. */
    @@public
    export const buildXlForkTracePayloadTestDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        buildXlForkSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: a`DetoursTracePayloadTestNatives.BuildXLFork.dll`,
            preprocessorSymbols: [{name: "DETOURS_SERVICES_NATIVES_LIBRARY"}],
            includes: [f`DetoursServices.cpp`],
            sources: tracePayloadSources,
            exports: tracePayloadExports,
        })
    );

    /** Pinned public Detours trace payload deployed by UnitTests/BuildXL.Detours.UnitTests.dsc to exercise explicit trace teardown. */
    @@public
    export const pinnedPublicDetoursTracePayloadTestDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        pinnedPublicDetoursSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: a`DetoursTracePayloadTestNatives.PinnedPublicDetours.dll`,
            preprocessorSymbols: [{name: "DETOURS_SERVICES_NATIVES_LIBRARY"}],
            includes: [f`DetoursServices.cpp`],
            sources: tracePayloadSources,
            exports: tracePayloadExports,
        })
    );

    /** Legacy fork payload deployed by deployment.dsc and selected by sandbox kind for injection into monitored processes. */
    @@public
    export const buildXlForkPayloadDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        buildXlForkSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: PathAtom.create("DetoursServices.dll"),
            preprocessorSymbols: [{name: "DETOURS_SERVICES_NATIVES_LIBRARY"}],
            sources: detoursServicesSources,
            exports: detoursServicesExports,
        })
    );

    /** Pinned public Detours payload deployed by deployment.dsc and selected by WinDetours2 sandbox kind for injection into monitored processes. */
    @@public
    export const pinnedPublicDetoursPayloadDll: Native.Dll.NativeDllImage = Runtime.isHostOsWindows && BuildXLSdk.Native.library(
        pinnedPublicDetoursSharedSettings.merge<Native.Dll.Arguments>({
            outputFileName: PathAtom.create("DetoursServices2.dll"),
            preprocessorSymbols: [{name: "DETOURS_SERVICES_NATIVES_LIBRARY"}],
            sources: detoursServicesSources,
            exports: detoursServicesExports,
        })
    );
}
