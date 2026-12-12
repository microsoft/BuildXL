// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import {Artifact, Cmd, Transformer, Tool} from "Sdk.Transformers";

const root = d`.`;
const dynamicCodeCovString = "DynamicCodeCov";
const AUTH_TOKEN_ENV_VAR_NAME_JSON_KEY = '"AuthTokenEnvVarName"';
/**
 * QTest exit code for a shard that wrote its complete result set but had failing tests.
 * Matches QTest's FrameworkRunner.ShardCompletedWithTestFailuresExitCode.
 */
const qTestShardCompletedWithTestFailuresExitCode = 5;
/** QTest exit codes for general failure (2) and expected retries (42); BuildXL retries the process on both. */
const qTestRetryExitCodes = [2, 42];

// QTest have its own logic to enfore the timeout.
// The internal QTest timeout = qTestTimeoutSec * qTestAttemptCount
// The maximum value of qTestTimeoutSec is 600(10 mins) and qTestAttemptCount is 100.
// So the maxium runtime of QTest is 1000 mins.
// BuildXL, therefore setting the timeout to 1005 mins, so QTest could have 5 mins for cleaning up.
@@public
export const qtestDefaultTimeoutInMilliseconds = 60300000; // 1005 mins

const isWindows: boolean = Context.isWindowsOS();

@@public
export const qTestTool: Transformer.ToolDefinition = {
    exe: isWindows ? f`${root}/bin/DBS.QTest.exe` : f`${root}/bin/DBS.QTest.Linux`,
    description: "CloudBuild QTest",
    // bin/SRM holds a regex cache that QTest (via CredScan) rewrites at runtime, so it must not be a declared input.
    runtimeDependencies: globR(d`${root}/bin`, "*").filter(f => !f.isWithin(d`${root}/bin/SRM`)),
    untrackedDirectoryScopes: isWindows
      ? [
          d`${Context.getMount("ProgramData").path}`,
          d`${Context.getMount("ProgramFilesX86").path}`,
          d`${Context.getMount("ProgramFiles").path}`,
          d`${Context.getMount("AppData").path}`,
          d`${Context.getMount("LocalAppData").path}`,
          // To ensure that dmps are generated during crashes, QTest now includes procdmp.exe
          // However, this tool reads dbghelp.dll located in the following directory in CloudBuild machines
          d`C:/Debuggers`,
          // QTest (via CredScan) writes a regex cache to the SRM directory at runtime.
          d`${Context.getMount("BuildEnginePath").path}/Sdk/Sdk.QTest/bin/SRM`,
        ]
      : [
          d`/tmp/.dotnet/shm/`,
          // Newer .NET runtimes store user-scoped named mutexes here instead of under /tmp.
          d`${Context.getUserHomeDirectory().path}/.dotnet/corefx/Runtime/SharedMemory`,
          d`${Context.getUserHomeDirectory().path}/.config/Microsoft/VisualStudio Services/`,
          d`/usr/share/Microsoft VisualStudio Services/11.0/Cache/`,
          d`/var/log/keysinuse/`,
        ],
    untrackedFiles: isWindows
      ? undefined
      : [
          f`/etc/keysinuse/keysinuse.cnf`,
          // The 1ES network isolation proxy CA is agent infrastructure, not a QTest input.
          f`/usr/local/share/ca-certificates/1es-network-isolation-proxy-ca.crt`,
          f`${Context.getUserHomeDirectory().path}/.dotnet/corefx/cryptography/x509stores/my/defaultcertificate.pfx`
        ],
    dependsOnWindowsDirectories: true,
    dependsOnAppDataDirectory: true,
    dependsOnCurrentHostOSDirectories: true,
    prepareTempDirectory: true,
    timeoutInMilliseconds: qtestDefaultTimeoutInMilliseconds,
};
const defaultArgs: QTestArguments = {
    testAssembly: undefined,
    qTestType: undefined,
    qTestTargetIdForTelemetry: undefined,
    qTestTargetIdForFlakyTestSuppression: undefined,
    useVsTest150: true,
    qTestPlatform: QTestPlatform.unspecified,
    qTestDotNetFramework: QTestDotNetFramework.unspecified,
    tags: [
        'test',
        'telemetry:QTest'
    ],
    // On ADO/1ESHP there is always a Geneva monitoring agent listening. Turn on Geneva telemetry by default when running in this environment.
    emitGenevaTelemetry: isRunningOnAzureDevOps(),
};

const enum CoverageOptions {
    None,
    DynamicFull,
    DynamicChangeList,
    Custom
}

function getCodeCoverageOption(args: QTestArguments): CoverageOptions {
    // With admin privilege, currently we cannot upload test result.
    // Dynamic code coverage may include uploading coverage result. So, to be on the safe side,
    // currently we force the coverage option to none when admin privilege is required.
    if (args.privilegeLevel === "admin") return CoverageOptions.None;

    // Allow disabling code coverage collection to override the global value
    if (args.qTestDisableCodeCoverage === true)
    {
        //Debug.writeLine("Coverage Disabled");
         return CoverageOptions.None;
    }

    if (Environment.hasVariable("[Sdk.BuildXL.CBInternal]CodeCoverageOption")) {
        switch (Environment.getStringValue("[Sdk.BuildXL.CBInternal]CodeCoverageOption")) {
            case CoverageOptions.DynamicChangeList.toString():
                return CoverageOptions.DynamicChangeList;
            case CoverageOptions.DynamicFull.toString():
                return CoverageOptions.DynamicFull;
            case CoverageOptions.Custom.toString():
                return CoverageOptions.Custom;
            default:
                return CoverageOptions.None;
        }
    }

    return CoverageOptions.None;
}

function getQCodeCoverageEnumType(coverageOption: CoverageOptions): string {
    switch(coverageOption) {
        case CoverageOptions.DynamicChangeList:
        case CoverageOptions.DynamicFull:
            return dynamicCodeCovString;
        default:
            return coverageOption.toString();
    }
 }

function qTestTypeToString(args: QTestArguments) : string {
    switch (args.qTestType) {
        case QTestType.msTest_retail:
            if (args.qTestMsTestPlatformRootPath)
                return "MsTest_Retail";
            else
                Contract.fail("qTestMsTestPlatformRootPath must be set for msTest_retail type.");
        case QTestType.msTest_latest:
            return args.useVsTest150 ? "MsTest_150" : "MsTest_Latest";
        case QTestType.Gradle:
            return "Gradle";
        case QTestType.Console:
            return "Console";
        default:
            Contract.fail("Invalid value specified for macro QTestType");
    };
}
function qTestPlatformToString(qTestPlatform: QTestPlatform) : string {
    switch (qTestPlatform) {
        case QTestPlatform.x86:
            return "X86";
        case QTestPlatform.x64:
            return "X64";
        case QTestPlatform.arm:
            return "Arm";
        case QTestPlatform.unspecified:
        default:
            return "Unspecified";
    };
}

function qtestDotNetCoreRuntimeArchitectureToString(qTestDotNetCoreRuntimeArchitecture: QTestDotnetCoreRuntimeArchitecture) : string {
    switch (qTestDotNetCoreRuntimeArchitecture) {
        case QTestDotnetCoreRuntimeArchitecture.x86:
            return "X86";
        case QTestDotnetCoreRuntimeArchitecture.x64:
            return "X64";
        case QTestDotnetCoreRuntimeArchitecture.unspecified:
        default:
            return "Unspecified";
    };
}

function qTestDotNetFrameworkToString(qTestDotNetFramework: QTestDotNetFramework) : string {
    switch (qTestDotNetFramework) {
        case QTestDotNetFramework.framework40:
            return "Framework40";
        case QTestDotNetFramework.framework45:
            return "Framework45";
        case QTestDotNetFramework.framework46:
            return "Framework46";
        case QTestDotNetFramework.frameworkCore10:
            return "FrameworkCore10";
        case QTestDotNetFramework.frameworkCore20:
            return "FrameworkCore20";
        case QTestDotNetFramework.frameworkCore21:
            return "FrameworkCore21";
        case QTestDotNetFramework.frameworkCore22:
            return "FrameworkCore22";
        case QTestDotNetFramework.frameworkCore30:
            return "FrameworkCore30";
        case QTestDotNetFramework.netcoreApp:
            return "netcoreApp";
        case QTestDotNetFramework.unspecified:
        default:
            return "Unspecified";
    };
}
function validateArguments(args: QTestArguments): void {
    if (args.qTestDirToDeploy && args.qTestInputs) {
        Contract.fail("Do not specify both qTestDirToDeploy and qTestInputs. Specify your inputs using only one of these arguments");
    }

    if (args.qTestDirToDeploy && args.qTestInputPaths) {
        Contract.fail("Do not specify both qTestDirToDeploy and qTestInputPaths. Specify your inputs using only one of these arguments");
    }
}

/**
 * Find Flaky Supression file from the .config directory of source code
 */
function findFlakyFile(): File {
    let configDir = d`${Context.getMount("SourceRoot").path}/.config`;
    let flakyDir = d`${configDir}/flakytests`;
    let flakyFileName = a`CloudBuild.FlakyTests.json`;

    return File.exists(f`${flakyDir}/${flakyFileName}`)
        ?  f`${flakyDir}/${flakyFileName}`
        : (File.exists(f`${configDir}/${flakyFileName}`) ? f`${configDir}/${flakyFileName}` : undefined);
}

/**
 * Create a Manifest of input files for QTest to populate the test sandbox.
 */
function createInputsManifest(args: QTestArguments) : File {
    let inputsArray: Array<Path | RelativePath | PathAtom> = [];
    if (args.qTestDirToDeploy) {
        inputsArray = args.qTestDirToDeploy.contents.mapMany(f => [f.path, args.qTestDirToDeploy.path.getRelative(f.path)]);
    }
    else
    {
        if (args.qTestInputs) {
            inputsArray = args.qTestInputs.mapMany(f => [f.path, f.name]);
        }

        if (args.qTestInputPaths) {
            inputsArray = inputsArray.concat(args.qTestInputPaths.mapMany(p => [p.path, p.name]));
        }
    }

    if (inputsArray && inputsArray.length > 0) {
        let manifestTempDir = Context.getTempDirectory("inputsManifestDirectory");
        return Transformer.writeFile(p`${manifestTempDir}/QTestInputsManifestFile.txt`, inputsArray);
    }
    return undefined;
}

/**
 * Get context info file and how this process's Azure DevOps reporting context is generated. Microsoft internal cloud service use only
 */
function getContextInfoFile(args: QTestArguments, shard?: ShardProcessArguments) : [File, ContextInfoGeneration] {

    // If the privilege level is admin, QTest will most likely be executed in VM. However, currently running QTest in VM can result in
    // the following exeception:
    //
    // System.Security.Cryptography.CryptographicException: Key not valid for use in specified state.
    //  at System.Security.Cryptography.ProtectedData.Unprotect(Byte[] encryptedData, Byte[] optionalEntropy, DataProtectionScope scope)
    //  at DBS.Common.SecretStore.FileSystemSecretStoreBase.ReadBinarySecret(String secretKey)
    //  at DBS.Common.Rpc.partials.QSecretHelper.ReadFromSecretStore[T](ISecretStore secretStore, String secretKeyName)
    //  at VSTS.Common.AuthTokenUtils.GetDecryptedAuthToken(String authToken, String jobId, ISecretStore secretStore)
    //  at VSTS.Common.VssConnectionUtil.GetVssCredentials(VstsRequestInfo message, String optionalSecretStoreRoot)
    //  at DBS.QTest.VstsUtils.QTestVstsTestResultUploader.<GetVstsTestUploaderInstance>d__27.MoveNext()
    //  ---    End of stack trace from previous location where exception was thrown ---
    //  at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    //  at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task)
    //  at DBS.QTest.VstsUtils.QTestVstsTestResultUploader.<CreateAbortedTestRunAndUploadLogs>d__18.MoveNext()
    //  ---    End of stack trace from previous location where exception was thrown ---
    //  at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    //  at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task)
    //  at System.Runtime.CompilerServices.TaskAwaiter`1.GetResult()
    //  at DBS.QTest.Program.Main(String[] args)
    //
    // This is because, if the build is launched from Vsts, then the "VstsRequestInfo" in the context info file
    // generated by CB runner is non-null. Somehow, this setting makes QTest try to upload the test result, which
    // for sure cannot be done from the VM.
    //
    // QTest team should investigate this.

    // TODO: Renaming the internal flag passing from GBR, will remove the old one when the new one roll out from GBR
    let infoFile = (args.privilegeLevel === "admin")
        ? undefined
        : (
            Environment.getFileValue("[Sdk.BuildXL.CBInternal]qtestContextInfo") ||
            Environment.getFileValue("[Sdk.BuildXL]qtestContextInfo") ||
            Environment.getFileValue("QTEST_CONTEXT_INFO_JSON_PATH") // For Linux
          );
    
    // If the context info file is already set, assume the file is being provided from the outside and just honor it.
    // Otherwise, only an unsharded process running on ADO gets a generated file (see getContextInfoGeneration),
    // so just return whatever value we have (even if it is undefined).
    const generation = getContextInfoGeneration(infoFile, shard);
    if (generation !== "file") {
        return [infoFile, generation];
    }

    // We are running on ADO. Generate the context file based on the environment.
    const contextInfoPath = p`${Context.getNewOutputDirectory("QTestContextInfo")}/QTestContextInfo.json`;
    const pullRequestId = Environment.getStringValue("SYSTEM_PULLREQUEST_PULLREQUESTID");
    const prId = pullRequestId !== undefined ? pullRequestId : "";

    // We could use our JSON facilities (Sdk.Json package), but Office generates a very restrictive config file for its pip graph fragment generator which does not include
    // the JSON package. Considering this is just a pretty straighforward JSON file, we can just generate it as a string and avoid the breaking change.
    infoFile = Transformer.writeAllText(contextInfoPath, 
    `{
  "RequestInfo": {
    "ProjectId": "${Environment.getStringValue("SYSTEM_TEAMPROJECTID")}",
    "VstsUrl": "${Environment.getStringValue("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI")}",
    "ProjectName": "${Environment.getStringValue("SYSTEM_TEAMPROJECT")}",
    "JobId": "${Environment.getStringValue("SYSTEM_JOBID")}",
    "VstsBuildId": "${Environment.getStringValue("BUILD_BUILDID")}",
    "VstsPullRequestId": "${prId}"
  },
  "BranchName": "${Environment.getStringValue("BUILD_SOURCEBRANCHNAME")}",
  "BuildQueue": "${Environment.getStringValue("SYSTEM_DEFINITIONID")}",
  "AuthTokenEnvVarName": "SYSTEM_ACCESSTOKEN"
}`);

    return [infoFile, generation];
}

/**
 * How the Azure DevOps reporting context is generated for a QTest process.
 */
type ContextInfoGeneration = "none" | "file" | "join-environment";

/**
 * The reporting context is only used for uploading test results to ADO, so it is generated only when running on Azure DevOps
 * and the context info file is not provided. An unsharded process gets a generated context info file. Shards do not upload
 * results, so they get nothing. The join uploads the combined results and receives its context through pass-through
 * environment variables, so per-build identifiers do not change its fingerprint.
 */
function getContextInfoGeneration(infoFile: File, shard?: ShardProcessArguments) : ContextInfoGeneration {
    if (infoFile !== undefined || !isRunningOnAzureDevOps()) {
        return "none";
    }

    if (shard === undefined) {
        return "file";
    }

    return shard.kind === "join" ? "join-environment" : "none";
}

/**
 * Detect if the current environment is Azure DevOps by checking for the existence of specific environment variables
 *  that are only present in Azure DevOps environment.
 */
@@public
export function isRunningOnAzureDevOps(): boolean {
    return Environment.hasVariable("BUILD_BUILDID") 
        && Environment.hasVariable("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI") 
        && Environment.hasVariable("SYSTEM_TEAMPROJECT");
}

/**
 * Detect if the current environment is CloudBuild by checking for the existence of specific environment variable
 */
@@public
export function isRunningOnCloudBuild(): boolean {
    return Environment.hasVariable("BUILDXL_IS_IN_CLOUDBUILD");
}

interface IQTestContextInfoJson {
    AuthTokenEnvVarName?: string
}

function parseQTestContextInfoJson(qTestContextInfoFile: File): IQTestContextInfoJson {
    if (isWindows) {
        // On some CB builds with pip fragment generator, reading the file below can trigger a DFA
        // Because we need this logic only for Linux, we can skip it, at least for now
        // See work item #2250022
        return {};
    }

    // Here we are interested in the "AuthTokenEnvVarName" field in the context info file, which is used to pass the 
    // environment variable name that contains the auth token for uploading test result to ADO. 
    // The token may be provided in the case of a pre-build generated info file, so here we check for the existence of the file
    // as a source file.
    if (qTestContextInfoFile && File.exists(f`${qTestContextInfoFile.path}`)) {
        const qtestContextInfoFileRawContents: string = File.readAllText(f`${qTestContextInfoFile}`);
        // TODO: Replace this with a real JSON parser
        let envVarNameStartIndex: number = qtestContextInfoFileRawContents.indexOf(AUTH_TOKEN_ENV_VAR_NAME_JSON_KEY);
        if (envVarNameStartIndex !== -1) {
            envVarNameStartIndex = qtestContextInfoFileRawContents.indexOf(
                '"',
                envVarNameStartIndex + AUTH_TOKEN_ENV_VAR_NAME_JSON_KEY.length
            ) + 1; // Find the starting quotation mark
            let envVarNameEndIndex: number = qtestContextInfoFileRawContents.indexOf('"', envVarNameStartIndex); // Find the ending quotation mark
            const authTokenEnvVarName: string = qtestContextInfoFileRawContents.slice(
                envVarNameStartIndex,
                envVarNameEndIndex
            );
            return { AuthTokenEnvVarName: authTokenEnvVarName };
        }
    }

    return {};
}

/**
 * Evaluate (i.e. schedule) QTest runner with specified arguments.
 */
@@public
export function runQTest(args: QTestArguments): Result {
    return runQTestProcess(args);
}

/**
 * QTest exit code for a shard that wrote its complete result set but had failing tests.
 * Matches QTest's FrameworkRunner.ShardCompletedWithTestFailuresExitCode.
 */
/**
 * Describes one process scheduled by runShardedQTest.
 * A "shard" runs one partition of the tests and writes a single result set.
 * The "join" runs after all shards, reads every shard's result set and reports the logical QTest result.
 */
interface ShardProcessArgumentsBase {
    /** Required by QTest to validate the expected shard count for both execution and join. */
    count: number;
}

interface SingleShardProcessArguments extends ShardProcessArgumentsBase {
    kind: "shard";
    /** One-based shard index. */
    index: number;
    logsDirectory: Directory;
    outputs: Transformer.Output[];
}

interface JoinProcessArguments extends ShardProcessArgumentsBase {
    kind: "join";
    logsDirectoriesFile: File;
    resultFiles: File[];
}

type ShardProcessArguments = SingleShardProcessArguments | JoinProcessArguments;

function isSingleShardProcessArguments(shard: ShardProcessArguments): shard is SingleShardProcessArguments {
    return shard.kind === "shard";
}

function isJoinProcessArguments(shard: ShardProcessArguments): shard is JoinProcessArguments {
    return shard.kind === "join";
}

function runQTestProcess(args: QTestArguments, shard?: ShardProcessArguments): Result {
    args = Object.merge<QTestArguments>(defaultArgs, args);
    validateArguments(args);

    let logDir = args.qTestLogs || Context.getNewOutputDirectory("qtestlogs");
    let consolePath = p`${logDir}/qtest.stdout`;

    // If QTestArguments does not provide the Flaky Suppression File,
    // attempt to find the file at the source root.
    let flakyFile = args.qTestFlakySuppressionFile ? args.qTestFlakySuppressionFile : findFlakyFile();

    const isShard = shard && isSingleShardProcessArguments(shard);

    let infoFileResult = getContextInfoFile(args, shard);
    let qTestContextInfoFile = infoFileResult[0];
    let isContextFileGenerated = infoFileResult[1] === "file";
    const useEnvironmentReportingContext = infoFileResult[1] === "join-environment";

    let jsProject = args.javaScriptProject;
    let isJSProject = jsProject !== undefined;
    let changeAffectedInputListWrittenFileArg = {};

    let sandboxDir = isJSProject
        ? jsProject.projectFolder
        : Context.getNewOutputDirectory("sandbox");

    let qCodeCoverageEnumType : string = CoverageOptions.None.toString();
    let codeCoverageOption = getCodeCoverageOption(args);
    let changeAffectedInputListWrittenFile = undefined;
    if (codeCoverageOption === CoverageOptions.DynamicChangeList) {
        const parentDir = d`${logDir}`.parent;
        const leafDir = d`${logDir}`.nameWithoutExtension;
        const dir = d`${parentDir}/changeAffectedInput/${leafDir}`;
        changeAffectedInputListWrittenFile = p`${dir}/fileWithImpactedTargets.txt`;
        changeAffectedInputListWrittenFileArg = {changeAffectedInputListWrittenFile : changeAffectedInputListWrittenFile};
    }

    qCodeCoverageEnumType = getQCodeCoverageEnumType(codeCoverageOption);

    // Keep this for dev build. Office has a requirement to run code coverage for dev build and open the result with VS.
    qCodeCoverageEnumType = Environment.hasVariable("[Sdk.BuildXL]qCodeCoverageEnumType") ? Environment.getStringValue("[Sdk.BuildXL]qCodeCoverageEnumType") : qCodeCoverageEnumType;

    const qTestFailOnResultsUploadError = args.qTestFailOnResultsUploadError;
    let commandLineArgs: Argument[] = [
        Cmd.option("--testBinary ", args.testAssembly),
        Cmd.option(
            "--runner ",
            qTestTypeToString(args)
        ),
        Cmd.option(
            "--qTestLogsDir ",
            isJSProject
            ? Artifact.sharedOpaqueOutput(logDir)
            : Artifact.output(logDir)
        ),
        Cmd.option(
            "--qtestAdapterPath ",
            Artifact.input(args.qTestAdapterPath)
        ),
        Cmd.option(
            "--qtestPlatform ",
            qTestPlatformToString(args.qTestPlatform)
        ),
        Cmd.option(
            "--qtestDotNetCoreRuntimeArchitecture ",
            qtestDotNetCoreRuntimeArchitectureToString(args.qtestDotNetCoreRuntimeArchitecture)
        ),
        Cmd.option(
            "--buildPlatform ",
            qTestPlatformToString(args.qTestPlatform)
        ),
        Cmd.option(
            "--qtestDotNetFramework ",
            qTestDotNetFrameworkToString(args.qTestDotNetFramework)
        ),
        Cmd.option(
            "--qTestRetryOnFailureMode ",
            args.qTestRetryOnFailureMode !== undefined
            ? args.qTestRetryOnFailureMode
            : args.qTestRetryOnFailure ? "Full" : undefined
        ),
        Cmd.option("--qTestAttemptCount ", args.qTestAttemptCount),
        Cmd.option("--qTestTimeoutSec ", args.qTestTimeoutSec),
        Cmd.option("--maxConfigurableTimeout ", args.qTestMaxConfigurableTimeout),
        Cmd.option(
            "--qTestRawArgFile ",
            Artifact.input(args.qTestRawArgFile)
        ),
        // Zip sandbox only when inside CloudBuild or when environment variable is specifically set for local build.
        Cmd.flag(
            "--zipSandbox",
            Environment.hasVariable("BUILDXL_IS_IN_CLOUDBUILD") ||
            (Environment.hasVariable("[Sdk.BuildXL]qTestZipSandbox") && Environment.getBooleanValue("[Sdk.BuildXL]qTestZipSandbox"))
        ),
        Cmd.flag("--debug", Environment.hasVariable("[Sdk.BuildXL]debugQTest")),
        Cmd.flag("--qTestIgnoreQTestSkip", args.qTestIgnoreQTestSkip),
        Cmd.option("--qTestAdditionalOptions ", args.qTestAdditionalOptions),
        Cmd.option("--qTestContextInfo ", Artifact.none(qTestContextInfoFile)),
        Cmd.flag("--qTestReportingContextFromEnvironment", useEnvironmentReportingContext),
        Cmd.option("--qTestBuildType ", args.qTestBuildType || "unset"),
        Cmd.option("--testSourceDir ", args.testSourceDir),
        Cmd.option("--buildSystem ", "BuildXL"),
        Cmd.option("--qTestExcludeCcTargetsFile ", Artifact.input(args.qTestExcludeCcTargetsFile)),
        Cmd.option("--QTestFlakyTestManagementSuppressionFile ", Artifact.none(flakyFile)),
        Cmd.flag("--doNotFailForZeroTestCases", isShard || (args.qTestUnsafeArguments && args.qTestUnsafeArguments.doNotFailForZeroTestCases)),
        Cmd.flag("--qTestHonorTrxResultSummary", args.qTestHonorTrxResultSummary),
        Cmd.option("--qTestParserType ", args.qTestParserType),
        Cmd.option("--qCodeCoverageEnumType ", qCodeCoverageEnumType),
        Cmd.option("--QTestCcTargetsFile  ", changeAffectedInputListWrittenFile),
        Cmd.option("--AzureDevOpsLogUploadMode ", args.qTestAzureDevOpsLogUploadMode),
        Cmd.option(
            "--BlameCollectorMode ",
            args.qTestBlameCollectorMode !== undefined
            ? args.qTestBlameCollectorMode
            : args.qTestEnableBlameCollector ? "Always" : "Failure"
        ),
        Cmd.flag("--EnableMsTestTraceLogging", args.qTestEnableMsTestTraceLogging),
        Cmd.option("--VstestConsoleLoggerOptions ", args.qTestVstestConsoleLoggerOptions),
        Cmd.option("--msBuildToolsRoot ", args.qTestMsTestPlatformRootPathValue !== undefined ? args.qTestMsTestPlatformRootPathValue : Artifact.input(args.qTestMsTestPlatformRootPath)),
        Cmd.option("--targetIdForTelemetry ", args.qTestTargetIdForTelemetry),
        Cmd.option("--targetIdForFlakyTestSuppression ", args.qTestTargetIdForFlakyTestSuppression),
        Cmd.option("--additionalQTestArgumentsFile ", Artifact.none(args.additionalQTestArgumentsFile)),
        Cmd.option("--isSharedTestRun ", args.isSharedTestRun ? "true" : "false"),
        Cmd.flag("--waitForDebugger", args.waitForDebugger),
        Cmd.flag("--logging", args.logging),
        // The default is to upload test results to VSTS if the context info file is provided, so make sure we opt out 
        // if specified.
        Cmd.option("--qTestUploadResultsToVsts ", args.qTestUploadResultsToVsts !== undefined ? (args.qTestUploadResultsToVsts ? "true" : "false") : undefined),
        Cmd.option("--qTestFailOnResultsUploadError ", qTestFailOnResultsUploadError !== undefined ? (qTestFailOnResultsUploadError ? "true" : "false") : undefined),
        Cmd.flag("--emitGenevaTelemetry", args.emitGenevaTelemetry),
    ];

    if (shard && isSingleShardProcessArguments(shard)) {
        commandLineArgs = commandLineArgs.concat([
            Cmd.option("--qTestShardIndex ", shard.index),
            Cmd.option("--qTestShardCount ", shard.count),
            Cmd.option("--qTestShardResultLogsDirectory ", Artifact.none(shard.logsDirectory)),
        ]);
    } else if (shard && isJoinProcessArguments(shard)) {
        commandLineArgs = commandLineArgs.concat([
            Cmd.option("--qTestShardCount ", shard.count),
            Cmd.option("--qTestShardJoinLogsDirectoriesFile ", Artifact.input(shard.logsDirectoriesFile)),
        ]);
    }

    if (isJSProject) {
        let jsProjectArguments: Argument[] = [
            Cmd.option(
                "--sandbox ",
                Artifact.none(sandboxDir)
            ),
            Cmd.flag("--inPlaceTestExecution", true),
            Cmd.flag("--isManaged", false)
        ];

        commandLineArgs = commandLineArgs.concat(jsProjectArguments);
    } else {
        // When invoked to run multiple attempts, QTest makes copies of sandbox
        // for each run. To ensure the sandbox does not throw access violations,
        // actual sandbox is designed to be a folder inside sandboxDir
        let qtestSandboxInternal = p`${sandboxDir}/qtest`;

        // Files passed through qTestDirToDeploy or qTestInputs argument are recorded in
        // a manifest file that QTest will then use to generate fresh sandboxes for new runs.
        let inputsFile = createInputsManifest(args);

        let dotnetProjectArguments: Argument[] = [
            Cmd.option(
                "--sandbox ",
                Artifact.none(qtestSandboxInternal)
            ),
            Cmd.option(
                "--qTestInputsManifestFile ",
                Artifact.input(inputsFile)
            ),
            Cmd.option(
                "--copyToSandbox ",
                // Use CopyToSandbox in case qTestDirToDeploy is passed but does not have any contents.
                Artifact.input(inputsFile ? undefined : args.qTestDirToDeploy)
            ),
            Cmd.option(
                "--vstestSettingsFile ",
                qCodeCoverageEnumType === dynamicCodeCovString && args.vstestSettingsFileForCoverage !== undefined
                    ? Artifact.input(args.vstestSettingsFileForCoverage)
                    : Artifact.input(args.vstestSettingsFile)
            ),
        ];

        commandLineArgs = commandLineArgs.concat(dotnetProjectArguments);
    }

    const qTestContextInfoFileContents: { AuthTokenEnvVarName?: string } = parseQTestContextInfoJson(qTestContextInfoFile);
    let unsafeOptions : Transformer.UnsafeExecuteArguments = {
        hasUntrackedChildProcesses: args.qTestUnsafeArguments && args.qTestUnsafeArguments.doNotTrackDependencies,
        untrackedPaths: [
            ...addIf(qTestContextInfoFile !== undefined, qTestContextInfoFile),
            ...addIf(flakyFile !== undefined, flakyFile),
            ...addIfLazy(args.qTestUntrackedPaths !== undefined, () => args.qTestUntrackedPaths),
            // QTest is probing the (symlinked on Windows) build engine directory
            Context.getBuildEngineDirectory(),
        ],
        // Untracked scopes are here in addition to the ToolDefinition because the QTestRunner allows passing in an externally
        // defined ToolDefinition instead of using the built-in qTestTool. In that case, we need to make sure that these scopes
        // are still untracked.
        untrackedScopes: [
            // Untracking Recyclebin here to primarily unblock user scenarios that
            // deal with soft-delete and restoration of files from recycle bin.
            d`${sandboxDir.pathRoot}/$Recycle.Bin`,
            ...(args.qTestUntrackedScopes || []),
            // Untrack logDir to keep logs intact between multiple retries.
            // This also means that logDir will not be cached between build sessions.
            ...addIf(isJSProject, logDir),
            // To ensure that dmps are generated during crashes, QTest now includes procdmp.exe
            // However, this tool reads dbghelp.dll located in the following directory in CloudBuild machines
            d`C:/Debuggers`,
            // QTest (via CredScan) writes a regex cache to the SRM directory at runtime.
            d`${Context.getMount("BuildEnginePath").path}/Sdk/Sdk.QTest/bin/SRM`,
            ...addIfLazy(Context.getCurrentHost().os === "unix", () => [
                d`${Context.getUserHomeDirectory().path}/.dotnet/corefx/cryptography`,
                d`${Context.getUserHomeDirectory().path}/.dotnet/corefx/Runtime/SharedMemory`]),
            ...addIfLazy(Context.getCurrentHost().os === "win", () => [
                d`${Context.getUserHomeDirectory().path}/AppData/LocalLow/Microsoft/CryptnetUrlCache`]),
            // QTest hardcodes D:/Data/Q as a location to write D:\Data\Q\TelemetryConfig when doing telemetry initialization.
            ...addIfLazy(Context.getCurrentHost().os === "win", () => [
                d`D:/Data/Q`])
        ],
        requireGlobalDependencies: true,
        passThroughEnvironmentVariables: [
          "BUILD_SESSION_ID",
          // QTest resolves the upload-error default at runtime without splitting pip fingerprints by build type.
          "ONEESPT_BUILDTYPE",
          ...(isJSProject ? jsProject.passThroughEnvironmentVariables : []),
          ...(qTestContextInfoFileContents.AuthTokenEnvVarName ? [qTestContextInfoFileContents.AuthTokenEnvVarName] : []),
          ...(args.qTestPassThroughEnvironmentVariables || []),
          ...(useEnvironmentReportingContext ? [
              "SYSTEM_TEAMPROJECTID",
              "SYSTEM_TEAMFOUNDATIONCOLLECTIONURI",
              "SYSTEM_TEAMPROJECT",
              "SYSTEM_JOBID",
              "BUILD_BUILDID",
              "SYSTEM_PULLREQUEST_PULLREQUESTID",
              "BUILD_SOURCEBRANCH",
              "SYSTEM_DEFINITIONID",
          ] : []),
          // Pass SYSTEM_ACCESSTOKEN through to enable test result upload when running on Azure DevOps
          ...addIf(isRunningOnAzureDevOps(), "SYSTEM_ACCESSTOKEN")
        ],
    };

    let envVars = [
        ...(args.qTestEnvironmentVariables || []),
        ...(Environment.hasVariable("__CLOUDBUILD_DOTNETCORE_DEPLOYMENT_PATH__") ? [{name: "__CLOUDBUILD_DOTNETCORE_DEPLOYMENT_PATH__", value: Environment.getStringValue("__CLOUDBUILD_DOTNETCORE_DEPLOYMENT_PATH__")}] : [])
    ];

    let outputs: Transformer.Output[] = undefined;
    if (shard) {
        outputs = isSingleShardProcessArguments(shard) ? shard.outputs : [];
    }
    if (isJSProject)
    {
        //TODO: Frontend should be filtering the TEMP variables. We can remove this filter after or in that PR.
        envVars = envVars.concat(jsProject.environmentVariables.filter(o => o.name !== "TEMP" && o.name !== "TMP"));
        if (!isShard) {
            outputs = jsProject.outputs.map(o => typeof o === "Directory" ? <Transformer.Output>{directory: o, kind: "shared"} : <Transformer.Output>{artifact: o, existence: "optional"});
        }
    }
    const processOutputs: Transformer.Output[] = outputs;

    let result = Transformer.execute(
        Object.merge<Transformer.ExecuteArguments>(
            args.tools && args.tools.exec,
            {
                tool: args.qTestTool ? args.qTestTool : qTestTool,
                tags: args.tags,
                description: args.description,
                arguments: commandLineArgs,
                consoleOutput: consolePath,
                workingDirectory: sandboxDir,
                tempDirectory: isJSProject ? jsProject.tempDirectory : Context.getTempDirectory("qtestRunTemp"),
                weight: args.weight,
                environmentVariables: envVars,
                disableCacheLookup: Environment.getFlag("[Sdk.BuildXL]qTestForceTest"),
                additionalTempDirectories : isJSProject ? [] : [sandboxDir],
                privilegeLevel: args.privilegeLevel,
                dependencies: [
                    //When there are test failures, and PDBs are looked up to generate the stack traces,
                    //the original location of PDBs is used instead of PDBs in test sandbox. This is
                    //a temporary solution until a permanent fix regarding the lookup is identified
                    ...(args.qTestInputs || (args.qTestDirToDeploy ? args.qTestDirToDeploy.contents : [])),
                    ...(args.qTestRuntimeDependencies || []),
                    ...(isJSProject ? jsProject.inputs : []),
                    ...(shard && isJoinProcessArguments(shard) ? shard.resultFiles : []),
                    args.qTestMsTestPlatformRootPath,
                    // We declare the context info file as a dependency only when we generate it (and it is therefore not a source file)
                    // Otherwise, this file is untracked and no need to declare it as a dependency (in some contexts it comes from outside of known mountpoints, so adding it here will introduce an error)
                    ...addIf(isContextFileGenerated, qTestContextInfoFile)
                ],
                unsafe: unsafeOptions,
                retryExitCodes: [2, 42],
                acquireSemaphores: args.qTestAcquireSemaphores,
                retryAttemptEnvironmentVariable: "QTEST_RETRIES_EXECUTED",
                processRetries: (args.qTestAttemptCount ? args.qTestAttemptCount : 0) + 3,
                allowUndeclaredSourceReads: isJSProject,
                allowedUndeclaredSourceReadScopes: isJSProject ? jsProject.allowedUndeclaredSourceReadScopes : undefined,
                allowedUndeclaredSourceReadPaths: isJSProject ? jsProject.allowedUndeclaredSourceReadPaths : undefined,
                allowedUndeclaredSourceReadRegexes: isJSProject ? jsProject.allowedUndeclaredSourceReadRegexes : undefined,
                enforceWeakFingerprintAugmentation: isJSProject ? true : undefined,
                outputs: outputs,
                sourceRewritePolicy: args.safeSourceRewritesAreAllowed ? args.safeSourceRewritesAreAllowed : "sourceRewritesAreErrors"
            },
            changeAffectedInputListWrittenFileArg,
            // Shard and join exit codes replace, rather than merge with, any values from args.tools.exec.
            shard ? {
                // A shard with failing tests still succeeds so the join can report the failures. That exit is
                // not cached, so the shard runs again in the next build. The join succeeds only when every test passed.
                successExitCodes: (isShard ? [0, qTestShardCompletedWithTestFailuresExitCode] : [0]).replaceWhenMerged(),
                uncacheableExitCodes: (isShard ? [qTestShardCompletedWithTestFailuresExitCode] : []).replaceWhenMerged(),
                // A process that succeeds fast skips its dependents, which would skip the join.
                succeedFastExitCodes: [].replaceWhenMerged(),
                // Keep only infrastructure retries. A caller-supplied test-failure code would rerun the whole shard;
                // QTest's retry-on-failure already reruns failed tests inside the shard.
                retryExitCodes: qTestRetryExitCodes.replaceWhenMerged(),
            } : {},
            shard ? {outputs: processOutputs.replaceWhenMerged()} : {}
        )
    );

    const qTestLogsDir: StaticDirectory = result.getOutputDirectory(logDir);

    // If code coverage is enabled, schedule a pip that will perform coverage file upload.
    if (qCodeCoverageEnumType === dynamicCodeCovString || qCodeCoverageEnumType === CoverageOptions.Custom.toString()) {
        const parentDir = d`${logDir}`.parent;
        const leafDir = d`${logDir}`.nameWithoutExtension;
        const coverageLogDir = d`${parentDir}/CoverageLogs/${leafDir}`;
        const coverageConsolePath = p`${coverageLogDir}/coverageUpload.stdout`;
        let qtestCodeCovUploadTempDirectory = Context.getTempDirectory("qtestCodeCovUpload");

        const commandLineArgsForUploadPip: Argument[] = [
            Cmd.option("--qTestLogsDir ", isJSProject? Artifact.none(coverageLogDir) : Artifact.output(coverageLogDir)),
            Cmd.option("--qTestContextInfo ", Artifact.none(qTestContextInfoFile)),
            Cmd.option("--coverageDirectory ", Artifact.input(qTestLogsDir)),
            Cmd.option("--qTestBuildType ", args.qTestBuildType || "Unset"),
            Cmd.flag("--logging", true),
            Cmd.option("--buildPlatform ", qTestPlatformToString(args.qTestPlatform)),
            Cmd.option("--qCodeCoverageEnumType ", qCodeCoverageEnumType)
        ];

        Transformer.execute({
            tool: args.qTestTool ? args.qTestTool : qTestTool,
            tags: [
                "test",
                "telemetry:qtest",
                ...(args.tags || []),
            ],
            description: "QTest Coverage Upload",
            arguments: commandLineArgsForUploadPip,
            consoleOutput: coverageConsolePath,
            workingDirectory: qtestCodeCovUploadTempDirectory,
            disableCacheLookup: true,
            unsafe: unsafeOptions,
            retryExitCodes: [2],
            // We declare the context info file as a dependency only when we generate it (and it is therefore not a source file)
            // Otherwise, this file is untracked and no need to declare it as a dependency (in some contexts it comes from outside of known mountpoints, so adding it here will introduce an error)
            dependencies: [...addIf(isContextFileGenerated, qTestContextInfoFile)]
        });
    }

    return <Result>{
        console: result.getOutputFile(consolePath),
        qTestLogs: qTestLogsDir,
        executeResult: result
    };
}

/**
 * Runs a QTest target as several native test shards followed by one join, and returns the join as the logical QTest result.
 *
 * With count > 1, this schedules:
 * - One shard process for each index from 1 to count. QTest passes the index and count to the test runner through
 *   QTEST_SHARD_INDEX and QTEST_SHARD_COUNT, and the runner must run only its partition of the tests. Each shard writes
 *   exactly one complete result set (XML, JSON and a completion marker) into its own logs directory.
 * - One join process that depends on every shard's result files, combines them and reports the logical QTest result.
 *
 * sharding.configureShard supplies the per-shard runner settings and outputs. Each shard gets its own output root,
 * logs, QTest logs and temporary directory; the caller must keep every path the runner writes under that output root.
 * With count = 1, this calls runQTest and schedules no shards or join.
 */
@@public
export function runShardedQTest(args: QTestArguments, sharding: QTestShardingArguments): ShardedQTestResult {
    Contract.requires(sharding.count > 0, "Shard count must be positive.");
    if (sharding.count === 1) {
        return { result: runQTest(args), shards: [] };
    }

    // The QTest package pinned by this SDK may predate the shard protocol.
    Contract.requires(args.qTestTool !== undefined, "Sharding requires an explicitly supplied QTest tool that supports the shard protocol.");
    // QTest's shard mode rejects VM execution, repeated runs and QTest-managed coverage at run time. These checks report the
    // same limitations while the graph is built. Repeated runs would give a shard several complete result sets, while the
    // join expects exactly one per shard. QTest's retry-on-failure is supported: it reruns failed tests inside the shard
    // and merges them into that shard's single result set.
    Contract.requires(args.privilegeLevel !== "admin", "QTest sharding does not support VM execution.");
    Contract.requires(args.qTestAttemptCount === undefined || args.qTestAttemptCount === 1, "QTest sharding does not support repeated runs.");
    Contract.requires(getCodeCoverageOption(args) === CoverageOptions.None, "QTest sharding does not support QTest-managed coverage.");
    Contract.requires(!Environment.hasVariable("[Sdk.BuildXL]qCodeCoverageEnumType") || Environment.getStringValue("[Sdk.BuildXL]qCodeCoverageEnumType") === "None", "QTest sharding does not support the global QTest coverage override.");
    // QTest reads an additional arguments file at run time, after these checks, so it could re-enable an unsupported setting.
    Contract.requires(!args.additionalQTestArgumentsFile, "QTest sharding does not support an additional QTest arguments file.");

    let shards: QTestShardResult[] = [];
    let logsDirectories: Path[] = [];
    let resultFiles: File[] = [];
    for (let index = 1; index <= sharding.count; index++) {
        const shardRoot = Context.getNewOutputDirectory("qtestShard");
        const runnerRoot = d`${shardRoot}/runner`;
        const logsDirectory = d`${shardRoot}/logs`;
        const xml = p`${logsDirectory}/QTestResults.xml`;
        const json = p`${logsDirectory}/QTestResults.json`;
        const completion = p`${logsDirectory}/QTestShardCompletion.json`;
        const shardOptions = sharding.configureShard(index, sharding.count, runnerRoot);
        const runnerOutputs = shardOptions.outputs || [];
        for (const output of runnerOutputs) {
            Contract.requires(getOutputPath(output).isWithin(runnerRoot), "Shard outputs must be inside the provided output root.");
        }

        const shardProject = args.javaScriptProject
            ? args.javaScriptProject.override<JavaScriptProject>({
                tempDirectory: Context.getTempDirectory("qtestShardTemp"),
                outputs: [],
            })
            : undefined;
        const shardArgs = args.override<QTestArguments>({
            javaScriptProject: shardProject,
            qTestLogs: d`${shardRoot}/qtestLogs`,
            qTestEnvironmentVariables: (args.qTestEnvironmentVariables || []).concat(shardOptions.environmentVariables || []),
        });
        const outputs: Transformer.Output[] = [
            xml,
            json,
            completion,
            {artifact: p`${logsDirectory}/QTestShardCompletion.json.tmp`, existence: "temporary"},
            {artifact: p`${logsDirectory}/QTestShardCompletion.json.lock`, existence: "temporary"},
            ...runnerOutputs,
        ];
        const result = runQTestProcess(shardArgs, {
            kind: "shard",
            index: index,
            count: sharding.count,
            logsDirectory: logsDirectory,
            outputs: outputs,
        });
        const shardFiles = [
            result.executeResult.getOutputFile(xml),
            result.executeResult.getOutputFile(json),
            result.executeResult.getOutputFile(completion),
        ];
        logsDirectories = logsDirectories.push(logsDirectory.path);
        resultFiles = resultFiles.concat(shardFiles);
        shards = shards.push({
            index: index,
            outputRoot: runnerRoot,
            result: result,
            resultFiles: shardFiles,
        });
    }

    const listFile = Transformer.writeFile(p`${Context.getNewOutputDirectory("qtestShardList")}/directories.txt`, logsDirectories);
    // Each shard already applied retry-on-failure; the join only combines their results.
    const joinArgs = args.override<QTestArguments>({
        qTestRetryOnFailureMode: "None",
    });
    const result = runQTestProcess(joinArgs, {
        kind: "join",
        count: sharding.count,
        logsDirectoriesFile: listFile,
        resultFiles: resultFiles,
    });
    return { result: result, shards: shards };
}

function getOutputPath(output: Transformer.Output): Path {
    if (typeof output === "Path") {
        return <Path>output;
    }
    if (typeof output === "File") {
        return (<File>output).path;
    }
    if (typeof output === "Directory") {
        return (<Directory>output).path;
    }
    const directoryOutput = <Transformer.DirectoryOutput>output;
    if (directoryOutput.directory !== undefined) {
        return directoryOutput.directory.path;
    }
    const artifact = (<Transformer.FileOrPathOutput>output).artifact;
    return typeof artifact === "File" ? (<File>artifact).path : <Path>artifact;
}

/** Arguments for runShardedQTest. */
@@public
export interface QTestShardingArguments {
    /** Number of shards to run. One runs the target unsharded through runQTest. */
    count: number;

    /**
     * Called once for each shard with its one-based index, the shard count and a private output root.
     * Returns the runner settings and outputs for that shard. Every runner-written path must be under the output root.
     */
    configureShard: (index: number, count: number, outputRoot: Directory) => QTestShardOptions;
}

/** Runner settings and outputs for one shard, returned by QTestShardingArguments.configureShard. */
@@public
export interface QTestShardOptions {
    /**
     * Environment variables added to this shard's QTest process and passed to the test runner, after
     * QTestArguments.qTestEnvironmentVariables. Values are part of the shard's fingerprint and may differ
     * between shards, for example paths under the shard's output root.
     */
    environmentVariables?: Transformer.EnvironmentVariable[];

    /** Additional runner outputs for this shard, such as coverage or reporter files. Each must be under the shard's output root. */
    outputs?: Transformer.Output[];
}

/** One scheduled shard. */
@@public
export interface QTestShardResult {
    /** One-based shard index. */
    index: number;

    /** The output root passed to configureShard for this shard. */
    outputRoot: Directory;

    /** The shard's QTest process. Use result.executeResult to read the outputs declared in QTestShardOptions.outputs. */
    result: Result;

    /** The shard's complete result set: QTest's XML and JSON results and its completion marker. The join depends on all of them. */
    resultFiles: File[];
}

/** The result of runShardedQTest. */
@@public
export interface ShardedQTestResult {
    /**
     * The logical QTest result: the join process, or the single unsharded process when the shard count is one.
     * Consumers may add a final barrier for independent checks.
     */
    result: Result;

    /** The scheduled shards, in index order. Empty when the shard count is one. */
    shards: QTestShardResult[];
}

/**
 * Specifies the type of runner that need to be used to execute tests
 */
@@public
export const enum QTestType {
    /** Uses VsTest 12.0 to execute tests */
    @@Tool.option("--runner MsTest_Latest")
    msTest_latest = 1,
    @@Tool.option("--runner Gradle")
    Gradle = 2,
    @@Tool.option("--runner Console")
    Console = 3,
    /** Uses vstest from the provided Microsoft.TestPlatform package to execute tests. Microsoft.TestPlatform above 15.0.0 is supported. */
    @@Tool.option("--runner MsTest_Retail")
    msTest_retail = 4
}

/**
 * Specifies the Platform that need to be used to execute tests
 */
@@public
export const enum QTestPlatform {
    @@Tool.option("--qtestPlatform unspecified")
    unspecified = 1,
    @@Tool.option("--qtestPlatform x86")
    x86,
    @@Tool.option("--qtestPlatform x64")
    x64,
    @@Tool.option("--qtestPlatform arm")
    arm,
}

@@public
export const enum QTestDotnetCoreRuntimeArchitecture {
    @@Tool.option("--qtestDotNetCoreRuntimeArchitecture unspecified")
    unspecified = 1,
    @@Tool.option("--qtestDotNetCoreRuntimeArchitecture x86")
    x86,
    @@Tool.option("--qtestDotNetCoreRuntimeArchitecture x64")
    x64,
}

/**
 * Specifies the Framework version that need to be used to execute tests
 */
@@public
export const enum QTestDotNetFramework {
    @@Tool.option("--qtestDotNetFramework unspecified")
    unspecified = 1,
    @@Tool.option("--qtestDotNetFramework framework40")
    framework40,
    @@Tool.option("--qtestDotNetFramework framework45")
    framework45,
    @@Tool.option("--qtestDotNetFramework framework46")
    framework46,
    @@Tool.option("--qtestDotNetFramework frameworkCore10")
    frameworkCore10,
    @@Tool.option("--qtestDotNetFramework frameworkCore20")
    frameworkCore20,
    @@Tool.option("--qtestDotNetFramework frameworkCore21")
    frameworkCore21,
    @@Tool.option("--qtestDotNetFramework frameworkCore22")
    frameworkCore22,
    @@Tool.option("--qtestDotNetFramework frameworkCore30")
    frameworkCore30,
    @@Tool.option("--qtestDotNetFramework netcoreApp")
    netcoreApp
}

/**
 * Arguments of DBS.QTest.exe
 */
// @@toolName("DBS.QTest.exe")
@@public
export interface QTestArguments extends Transformer.RunnerArguments {
    /** Option to specify the location of the the qtest executable. */
    qTestTool?: Transformer.ToolDefinition,
    /** The assembly built from test projects that contain the unit tests. */
    testAssembly: Artifact | Path;
    /** Directory that includes all necessary artifacts to run the test, will be copied to sandbox by QTest */
    qTestDirToDeploy?: StaticDirectory;
    /** Explicit specification of all inputs instead of using qTestDirToDeploy, this file will be copied to sandbox by QTest */
    qTestInputs?: File[];
    /** Explicit specification of all input paths under opaque directory instead of using qTestDirToDeploy, this file will be copied to sandbox by QTest */
    qTestInputPaths?: Path[];
    /** Explicit specification of extra run time dependencies, will not be copied to sandbox */
    qTestRuntimeDependencies ?: Transformer.InputArtifact[];
    /** Describes the runner to launch tests */
    qTestType?: QTestType;
    /** This makes DBS.QTest.exe use custom test adapters for vstest from a given path in the test run. */
    qTestAdapterPath?: StaticDirectory;
    /** Platform that need to be used to execute tests */
    qTestPlatform?: QTestPlatform;
    /** This is an optional macro and can be used only for the QTestType "MsTest_Latest". This macro helps configure the Platform command-line option of dotnet.exe. */
    qtestDotNetCoreRuntimeArchitecture?: QTestDotnetCoreRuntimeArchitecture;
    /** Framework version that need to be used to execute tests */
    qTestDotNetFramework?: QTestDotNetFramework;
    /** Optional directory where all QTest logs can be written to */
    qTestLogs?: Directory;
    /** Specifies to automatically retry failing tests (Deprecated. Use qTestRetryOnFailureMode.) */
    qTestRetryOnFailure?: boolean;
    /** Specifies to the mode under which to automatically retry failing tests:
     *      'Full': Retry full test target.
     *      'Failed': Retry only the failed test cases from the test target.
     *      'None': Do not retry.
    */
    qTestRetryOnFailureMode?: "Full" | "Failed" | "None";
    /** Executes tests for specified number of times. A test is considered as passed So t
     * only when all attempts pass. Maximum allowed value is 100.*/
    qTestAttemptCount?: number;
    /** Raw arguments that are passed as it is to the underlying test runner */
    qTestRawArgFile?: File;
    /** Maximum runtime allowed for QTests in seconds. Cannot exceed maximum of 600 seconds. */
    qTestTimeoutSec?: number;
    /** Allows overriding the maximum QTest timeout in seconds. */
    qTestMaxConfigurableTimeout?: number;
    /** Helps ignore the QTestSkip test case filter */
    qTestIgnoreQTestSkip?: boolean;
    /** Helps to use VsTest 15.0 instead of default VsTest 12.0 */
    useVsTest150?: boolean;
    /** Optional arguments that will be passed on to the corresponding test runner. */
    qTestAdditionalOptions?: string;
    /** Path to runsettings file that will be passed on to vstest.console.exe. */
    vstestSettingsFile?: File;
    /** vstestSettingsFileForCoverage instead of vstestSettingsFile will be passed on to vstest.console.exe when code coverage is enabled.*/
    vstestSettingsFileForCoverage?: File;
    /** Optionally override to increase the weight of test pips that require more machine resources */
    weight?: number;
    /** Privilege level required by this process to execute. */
    privilegeLevel?: "standard" | "admin";
    /** Specifies the build type */
    qTestBuildType?: string;
    /** Specifies the environment variables to forward to qtest */
    qTestEnvironmentVariables?: Transformer.EnvironmentVariable[];
    /** Specifies the environment variables that are not included in the pip fingerprint */
    qTestPassThroughEnvironmentVariables?: string[];
    /** Specify the path relative to enlistment root of the sources from which the test target is built */
    testSourceDir?: RelativePath;
    /** File which contains a list of target file names excluded for code coverage processing*/
    qTestExcludeCcTargetsFile?: File;
    /** File where Flaky Test Management stores suppression data*/
    qTestFlakySuppressionFile? : File;
    /** Unsafe arguments for QTest. */
    qTestUnsafeArguments?: QTestUnsafeArguments;
    /** Semaphores to acquire */
    qTestAcquireSemaphores?: Transformer.SemaphoreInfo[];
    /** Overrides global setting to disable code coverage collection on this test binary */
    qTestDisableCodeCoverage?: boolean;
    /** Paths out of scope of the build or test project where unsafe file access needs to be permitted */
    qTestUntrackedPaths?: (File | Directory)[];
    /** Directories and their recursive content that are out of scope of the build or test project where unsafe file access needs to be permitted */
    qTestUntrackedScopes?: Directory[];
    /** Specifies whether to fail if vstest platform reports a failure in the trx in the absence of failed test cases. */
    qTestHonorTrxResultSummary?: boolean;
    /** Encapsulates execution details needed to run tests for JavaScript based projects. */
    javaScriptProject?: JavaScriptProject;
    /** Specifies what parser to use to parse QTest results */
    qTestParserType?: string;
    /** Specifies the upload behavior to Azure DevOps for QTest logs. Default mode is OnlyFailedTargets.*/
    qTestAzureDevOpsLogUploadMode?: "AllTargets" | "OnlyFailedTargets" | "None";
    /** When true, additional options are passed to enable blame collector for collecting dmp files. (Deprecated. Use qTestBlameCollectorMode.) */
    qTestEnableBlameCollector?: boolean;
    /** Specifies behavior of Blame Collector. Default is 'Failure' (Only enable when first attempt fails.) */
    qTestBlameCollectorMode?: "Always" | "Failure" | "Never" | "FailureNoCrashDumpCollection";
    /** When true, the DBS.QTest.exe invokes VsTest with diagnostic tracing.*/
    qTestEnableMsTestTraceLogging?: boolean;
    /** Allows additional options to be appended to console logger.*/
    qTestVstestConsoleLoggerOptions?: string;
    /** Specifies the path for tools/net451 directory from Microsoft.TestPlatform package used to acquire vstest.console.exe.  qTestMsTestPlatformRootPath is the input directory for this location. */
    qTestMsTestPlatformRootPathValue?: Path;
    /** Specifies the input directory containing vstest.console.exe.  May be different from qTestMsTestPlatformRootPathValue if, for instance, it is the root of a nuget package.  If qTestMsTestPlatformRootPathValue is set, then qTestMsTestPlatformRootPath should contain the path qTestMsTestPlatformRootPathValue. */
    qTestMsTestPlatformRootPath?: StaticDirectory;
    /** Indicates whether the ado test run is shared across multiple test targets */
    isSharedTestRun?: boolean;
    /** Specifies the path for additional arguments to be passed to DBS.QTest.exe. Not to be confused with qTestAdditionalOptions which passes arguments to the test runner.
     * List of DBS.QTest.exe arguments can be found here: https://dev.azure.com/mseng/Domino/_git/CloudBuild?path=/private/QTest/QTestExe/QTestExeArgumentObject.cs
    */
    additionalQTestArgumentsFile?: File;
    /** Unique Id of this target used for suppressing flaky tests */
    qTestTargetIdForFlakyTestSuppression?: string;
    /** Unique Id of this target used for emitting telemetry to Kusto */
    qTestTargetIdForTelemetry?: string;
    /** Allows safe rewrites over source code files */
    safeSourceRewritesAreAllowed?: SourceRewritePolicy;
    /** Nested tool options */
    tools?: {
        /**
         * Options for tool execution
         * */
        exec?: Transformer.ExecuteArgumentsComposible;
        wrapExec?: (exec: Transformer.ExecuteArguments) => Transformer.ExecuteArguments;
    };
    /** When true, the process will wait for a debugger to attach before starting execution */
    waitForDebugger?: boolean;
    /** When true, logging is enabled */
    logging?: boolean;
    /** When true, test results will be uploaded to VSTS/ADO. When false, uploading is explicitly disabled. */
    qTestUploadResultsToVsts?: boolean;
    /** Overrides QTest's runtime upload-error policy. When omitted, QTest uses ONEESPT_BUILDTYPE (passed through without fingerprinting its value). */
    qTestFailOnResultsUploadError?: boolean;
    /** When true, telemetry will be emitted to Geneva. */
    emitGenevaTelemetry?: boolean;
}

/**
 * Unsafe arguments for QTest.
 */
@@public
export interface QTestUnsafeArguments {
    doNotFailForZeroTestCases: boolean;
    doNotTrackDependencies: boolean;
}

/**
 * Test results from a vstest.console.exe run
 */
@@public
export interface Result {
    /** Console output from the test run. */
    console: DerivedFile;
    /** Location of the QTestLogs directory to consume any other outputs of QTest */
    qTestLogs: StaticDirectory;
    /** Transformer.ExecuteResult object itself. */
    executeResult: Transformer.ExecuteResult;
}