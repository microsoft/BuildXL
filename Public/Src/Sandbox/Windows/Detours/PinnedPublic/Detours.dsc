// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

// Builds the public microsoft/Detours source snapshot at
// third_party/detours via the ThirdParty_detours mount; README.md records the pinned revision.
// WinDetours2 uses this library in BuildXLNatives2.dll and DetoursServices2.dll;
// Detours.BuildXlFork remains the legacy implementation. The vendored src already has the
// cross-width-imports.patch adapter applied; builds compile that tree without applying the patch.
// Carry the patch forward when updating the pin, re-vendor the result, and run the README's
// maintainer-only reproduction and drift checks. That README documents the pin-update procedure.

import {Transformer} from "Sdk.Transformers";

namespace Detours.PinnedPublic {
    export declare const qualifier: BuildXLSdk.PlatformDependentQualifier;

    const sourceRoot = d`${Context.getMount("ThirdParty_detours").path}/src`;
    const integrationRoot = d`../Integration`;

    @@public
    export const includes = Transformer.sealSourceDirectory(sourceRoot);

    const detoursSourceClRunner = Native.Templates.nativeBuildersClRunnerTemplate.merge({
        preprocessorSymbols: [
            {name: "WIN32_LEAN_AND_MEAN"},
            {name: "_WIN32_WINNT", value: "0x0600"},
            {name: "DETOUR_DEBUG", value: qualifier.configuration === "debug" ? "1" : "0"},
        ],
        warningLevel: Native.Cl.ClWarningLevel.level4,
        treatSpecificWarningsAsErrors: [4777, 4800],
        runtimeTypeInfo: false,
        compilerDeterminism: true,
        enablePreFast: false,
    });

    const libraryClRunner = detoursSourceClRunner.merge({
        forcedIncludeFiles: [
            f`${integrationRoot}/Detours.BuildXL.Trace.h`,
        ],
    });

    const consumerClRunner = Native.Templates.nativeBuildersClRunnerTemplate.merge({
        disableSpecificWarnings: [
            4505,
            4702,
            4722,
            ...addIf(qualifier.platform === "arm64", 4746),
        ],
        runtimeTypeInfo: false,
        compilerDeterminism: true,
        enablePreFast: false,
        volatile: qualifier.platform === "arm64" ? Native.Cl.VolatileInterpretation.ms : undefined,
    });

    const consumerInnerTemplates = Native.Templates.defaultNativeBinaryInnerTemplates.merge<Native.Binary.NativeBinaryTemplates>({
        clRunner: consumerClRunner,
        libRunner: Native.Templates.nativeBuildersLibRunnerTemplate.merge({libDeterminism: true}),
        linkRunner: Native.Templates.nativeBuildersLinkRunnerTemplate.merge({
            linkDeterminism: true,
            enableCetcompat: qualifier.platform === "arm64" ? false : undefined,
        }),
    });

    const libraryInnerTemplates = consumerInnerTemplates.merge<Native.Binary.NativeBinaryTemplates>({
        clRunner: libraryClRunner,
    });

    @@public
    export interface BuilderDefaultValues {
        innerTemplates: Native.Binary.NativeBinaryTemplates;
        platform: string;
        linkTimeCodeGeneration?: Native.Link.LinkTimeCodeGenerationOption;
    }

    @@public
    export const nativeDllBuilderDefaultValue: BuilderDefaultValues = {
        innerTemplates: consumerInnerTemplates,
        platform: qualifier.platform,
        linkTimeCodeGeneration: qualifier.configuration === "release"
            ? Native.Link.LinkTimeCodeGenerationOption.use
            : undefined,
    };

    const staticLibraryBuilderDefaultValue: BuilderDefaultValues = {
        innerTemplates: libraryInnerTemplates,
        platform: qualifier.platform,
        linkTimeCodeGeneration: qualifier.configuration === "release"
            ? Native.Link.LinkTimeCodeGenerationOption.use
            : undefined,
    };

    @@public
    export const lib = Runtime.isHostOsWindows && Native.StaticLibrary.build(staticLibraryBuilderDefaultValue.merge<Native.StaticLibrary.Arguments>({
        outputFileName: a`Detours.PinnedPublic.lib`,
        sources: [
            f`${sourceRoot}/detours.cpp`,
            f`${sourceRoot}/modules.cpp`,
            f`${sourceRoot}/disasm.cpp`,
            f`${sourceRoot}/image.cpp`,
            f`${sourceRoot}/creatwth.cpp`,
            f`${sourceRoot}/disolx86.cpp`,
            f`${sourceRoot}/disolx64.cpp`,
            f`${sourceRoot}/disolia64.cpp`,
            f`${sourceRoot}/disolarm.cpp`,
            f`${sourceRoot}/disolarm64.cpp`,
            f`${integrationRoot}/Detours.BuildXL.cpp`,
        ],
        includes: [
            includes,
            Detours.Integration.includes,
            importFrom("WindowsSdk").UM.include,
            importFrom("WindowsSdk").Shared.include,
            importFrom("WindowsSdk").Ucrt.include,
            importFrom("VisualCpp").include,
        ],
    }));
}
