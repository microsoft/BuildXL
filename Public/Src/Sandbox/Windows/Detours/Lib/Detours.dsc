// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Detours.BuildXlFork {
    
    export declare const qualifier: BuildXLSdk.PlatformDependentQualifier;
    
    const preprocessorSymbols = {
        items: [
            "DETOURS_X86_X64",
            "_MBCS",
            ...qualifier.platform === "x64" ? ["DETOURS_X64", "DETOURS_64BIT"] : (qualifier.platform !== "x64" ? ["DETOURS_X86", "DETOURS_32BIT"] : undefined),
        ],
    };
    
    export const clRunnerDefaultValue = Native.Templates.nativeBuildersClRunnerTemplate.merge({
        preprocessorSymbols: [...preprocessorSymbols.items],
        disableSpecificWarnings: [4505, 4702, 4722],
        runtimeTypeInfo: false,
        compilerDeterminism: true,
        /** Prefast is explicitly disabled for the Detours library because this code was a fork of the Detours library. */
        enablePreFast: false,
    });

    export const libRunnerDefaultValue = Native.Templates.nativeBuildersLibRunnerTemplate.merge({ libDeterminism: true });
    export const linkRunnerDefaultValue = Native.Templates.nativeBuildersLinkRunnerTemplate.merge({ linkDeterminism: true });
    
    export const detoursNativeBinaryInnerTemplates = Native.Templates.defaultNativeBinaryInnerTemplates.merge<Native.Binary.NativeBinaryTemplates>(
        {
            clRunner: clRunnerDefaultValue,
            libRunner: libRunnerDefaultValue,
            linkRunner: linkRunnerDefaultValue,
        });

    export interface BuilderDefaultValues {
        innerTemplates: Native.Binary.NativeBinaryTemplates;
        platform: string;
        linkTimeCodeGeneration?: Native.Link.LinkTimeCodeGenerationOption;
    }

    export const staticLibraryBuilderDefaultValue : BuilderDefaultValues = {
        innerTemplates: detoursNativeBinaryInnerTemplates,
        platform: qualifier.platform,
        linkTimeCodeGeneration: qualifier.configuration === "release" ? Native.Link.LinkTimeCodeGenerationOption.use : undefined,
    };
    
    export const nativeDllBuilderDefaultValue : BuilderDefaultValues = {
        innerTemplates: detoursNativeBinaryInnerTemplates,
        platform: qualifier.platform,
        linkTimeCodeGeneration: qualifier.configuration === "release" ? Native.Link.LinkTimeCodeGenerationOption.use : undefined,
    };
    
    export const nativeExeBuilderDefaultValue : BuilderDefaultValues = {
        innerTemplates: detoursNativeBinaryInnerTemplates,
        platform: qualifier.platform,
        linkTimeCodeGeneration: qualifier.configuration === "release" ? Native.Link.LinkTimeCodeGenerationOption.use : undefined,
    };
    
    export const clRunnerForDetoursLib = clRunnerDefaultValue.merge({warningLevel: Native.Cl.ClWarningLevel.level4});
    
    export const detoursNativeBinaryInnerTemplatesForLib = detoursNativeBinaryInnerTemplates.merge(
        {
            clRunner: clRunnerForDetoursLib,
            libRunner: libRunnerDefaultValue,
            linkRunner: linkRunnerDefaultValue,
        });
    
    export const lib = Native.StaticLibrary.build(
        staticLibraryBuilderDefaultValue.merge<Native.StaticLibrary.Arguments>({
            innerTemplates: detoursNativeBinaryInnerTemplatesForLib,
            outputFileName: a`Detours.lib`,
            sources: [
                f`detours.cpp`,
                f`creatwth.cpp`,
                f`disasm.cpp`,
                f`image.cpp`,
                f`modules.cpp`,
                f`Detours.ds`,
                f`tracing.cpp`,
            ],
            includes: [
                f`uimports.cpp`,
                f`tracing.h`,
                f`target.h`,
                Detours.Include.includes,
                Detours.Integration.includes,
                importFrom("WindowsSdk").UM.include,
                importFrom("WindowsSdk").Shared.include,
                importFrom("WindowsSdk").Ucrt.include,
                importFrom("VisualCpp").include,
            ],
        })
    );
}
