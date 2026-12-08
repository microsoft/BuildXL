// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Artifact, Cmd, Transformer} from "Sdk.Transformers";
import {CoreRT} from "Sdk.MacOS";
import * as Managed from "Sdk.Managed";
import * as Shared from "Sdk.Managed.Shared";
import * as Frameworks from "Sdk.Managed.Frameworks";
import * as Json from "Sdk.Json";
import * as Csc from "Sdk.Managed.Tools.Csc";

export declare const qualifier: Managed.TargetFrameworks.MachineQualifier.Current;

const pkgContents = importFrom("BuildXL.Tools.AppHostPatcher").Contents.all;
const currentOs = Context.getCurrentHost().os;
const isMacOS = currentOs === "macOS";
const isLinuxOS = currentOs === "unix";
const isWinOS = currentOs === "win";
const framework = Frameworks.framework;

function contentFilter(file: File): boolean {
    return isMacOS
            ? (file.extension === a`.dylib` || file.extension === a`.a` || file.extension === a`.h`)
            :
        isLinuxOS
            ? (file.extension === a`.so` || file.extension === a`.a` || file.extension === a`.o`)
            :
        isWinOS
            ? (file.extension === a`.dll` || file.extension === a`.lib` || file.extension === a`.h`)
            : Contract.fail("Unknown os: " + currentOs);
}

const patcherExecutable =
    isWinOS   ? pkgContents.getFile(r`tools/win-x64/AppHostPatcher.exe`) :
    isMacOS   ? Csc.compile({
        sources: [f`Program.cs`],
        references: Managed.Helpers.computeCompileClosure(framework, []),
        targetType: "exe",
        platform: "anycpu",
        out: "AppHostPatcher.dll",
        defines: framework.conditionalCompileDefines,
        tags: [],
    }).binary.binary :
    isLinuxOS ? pkgContents.getFile(r`tools/linux-x64/AppHostPatcher`) :
    undefined;

const patcher: Transformer.ToolDefinition = {
    exe: patcherExecutable,
    dependsOnCurrentHostOSDirectories: true,
    runtimeDirectoryDependencies: isMacOS ? [] : [
        pkgContents
    ]
};

@@public
export function patchBinary(args: Arguments) : Result {
    // Bug 2320602: For Windows, this only supports win-x64, but we should also support win-x86 because we create
    //              32-bit program for Detours crossbitness UTs.
    const targetsWindows = args.targetRuntimeVersion === "win-x64";
    // const targetsWindows = args.targetRuntimeVersion === "win-x64" || args.targetRuntimeVersion === "win-x86";

    const contents: StaticDirectory = 
        args.targetRuntimeVersion === "win-x64"
            ? importFrom("Microsoft.NETCore.App.Host.win-x64.8.0").Contents.all
            :
        args.targetRuntimeVersion === "linux-x64"
            ? importFrom("Microsoft.NETCore.App.Host.linux-x64.8.0").Contents.all
            :
        args.targetRuntimeVersion === "osx-x64"
            ? importFrom("Microsoft.NETCore.App.Host.osx-x64.8.0").Contents.all
            :
        args.targetRuntimeVersion === "osx-arm64"
            ? importFrom("Microsoft.NETCore.App.Host.osx-arm64.8.0").Contents.all
            : Contract.fail("Unknown target runtime: " + args.targetRuntimeVersion);

    // Pick the apphost based on the target OS, not the current OS
    const apphostBinary = targetsWindows
        ? contents.getFile(r`/runtimes/${args.targetRuntimeVersion}/native/apphost.exe`)
        : contents.getFile(r`/runtimes/${args.targetRuntimeVersion}/native/apphost`);

    const arguments : Argument[] = [
        Cmd.argument(Artifact.input(apphostBinary)),
        Cmd.argument(Artifact.input(args.binary)),
    ];

    const wd = Context.getNewOutputDirectory("AppHostPatcher");
    const outputFileName = args.binary.nameWithoutExtension + (targetsWindows ? ".exe" : "");
    const outputPath = p`${wd}/Output/${outputFileName}`;

    let executeArgs: Transformer.ExecuteArguments = {
        tool: patcher,
        arguments: arguments,
        workingDirectory: wd,
        outputs: [
            outputPath,
        ],
        environmentVariables: [
            { name: "COMPlus_EnableDiagnostics", value: "0" }, // Disables debug pipe creation
        ]
    };

    if (isMacOS) {
        const runtimeConfig = Json.write(p`${wd}/AppHostPatcher.runtimeconfig.json`, {
            runtimeOptions: {
                tfm: qualifier.targetFramework,
                framework: {
                    name: framework.runtimeFrameworkName,
                    version: framework.runtimeConfigVersion,
                },
            },
        }, '"');
        executeArgs = Frameworks.Helpers.wrapInDotNetExeForCurrentOs(qualifier.targetFramework, executeArgs);
        executeArgs = executeArgs.merge<Transformer.ExecuteArguments>({
            arguments: [
                Cmd.argument("exec"),
                Cmd.option("--runtimeconfig ", Artifact.input(runtimeConfig)),
            ].prependWhenMerged(),
        });
    }

    const result = Transformer.execute(executeArgs);

    let patchOutputFile = result.getOutputFile(outputPath);
    if (args.targetRuntimeVersion === "osx-arm64") {
        // Patching changes the Mach-O contents and invalidates the apphost's original signature.
        // Apple Silicon requires the resulting executable to have a valid signature, so apply an
        // ad-hoc signature with the macOS codesign tool before including it in the deployment.
        Contract.assert(isMacOS, "osx-arm64 apphosts must be ad-hoc signed on a macOS host.");

        const signedOutputPath = p`${wd}/SignedOutput/${outputFileName}`;
        const signResult = Transformer.execute({
            tool: {
                exe: f`/bin/bash`,
                dependsOnCurrentHostOSDirectories: true,
            },
            arguments: [
                Cmd.argument("-c"),
                Cmd.rawArgument('"'),
                Cmd.args(["cp", Artifact.input(patchOutputFile), Artifact.output(signedOutputPath)]),
                Cmd.rawArgument(" && "),
                Cmd.args(["/usr/bin/codesign", "--force", "--sign", "-", Artifact.none(signedOutputPath)]),
                Cmd.rawArgument('"'),
            ],
            workingDirectory: wd,
        });

        patchOutputFile = signResult.getOutputFile(signedOutputPath);
    }

    return {
        contents: [
            ...contents.getContent().filter(f => contentFilter(f)),
        ],
        patchOutputFile: patchOutputFile
    };
}

@@public
export interface Arguments {
    binary: File,
    targetRuntimeVersion: Managed.RuntimeVersion,
}

/**
 * Binary files that AppHostPatcher patched. These files are part of Assembly.runtimeContent
 * @patchOutputFile: This file is the executable file. Also part of 'contents' as a way to identify the patched output file.
 */
@@public
export interface Result {
    contents: File[],
    patchOutputFile: File,
}

