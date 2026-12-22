// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Text;
using BuildXL.Processes;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;

namespace BuildXL.ProcessPipExecutor
{
    /// <summary>
    /// Overall completion status of a sandboxed process.
    /// </summary>
    public enum SandboxedProcessPipExecutionStatus
    {
        /// <summary>
        /// The sandboxed process was unable to run.
        /// </summary>
        PreparationFailed,

        /// <summary>
        /// The sandboxed process executed but terminated with failures.
        /// </summary>
        ExecutionFailed,

        /// <summary>
        /// The sandboxed process executed successfully.
        /// </summary>
        Succeeded,

        /// <summary>
        /// The execution was canceled by
        ///   (1) The user due to ctrl-c
        ///   (2) BuildXL due to resource exhaustion
        ///   (3) BuildXL due to user-specified pip timeout.
        /// </summary>
        Canceled,

        /// <summary>
        /// File accesses may not have been property observed.
        /// </summary>
        FileAccessMonitoringFailed,

        /// <summary>
        /// The sandboxed process was able to run, but BuildXL failed during post-processing the result of shared opaque directories
        /// </summary>
        SharedOpaquePostProcessingFailed,
    }

    /// <summary>
    /// Result of running a <see cref="BuildXL.Pips.Operations.Process" /> pip in a <see cref="SandboxedProcess" />.
    /// </summary>
    public sealed class SandboxedProcessPipExecutionResult
    {
        /// <summary>
        /// Result with <see cref="SandboxedProcessPipExecutionStatus.PreparationFailed"/> and no execution-time information
        /// (execution-time fields are defaulted, possibly to null; for other statuses they are guaranteed present).
        /// Contains the error code of the failure, if the process was started.
        /// </summary>
        /// <param name="exitCode">The error code form execution of the process if it ran</param>
        /// <param name="detouringStatuses">The detours statuses recorded for this pip</param>
        /// <param name="maxDetoursHeapSize">The max detours heap size for the processes of this pip</param>
        /// <param name="pipProperties">Additional pip properties that need to be bubbled up to session telemetry</param>
        /// <returns>A new instance of SandboxedProcessPipExecutionResult.</returns>
        internal static SandboxedProcessPipExecutionResult PreparationFailure(
            int exitCode = 0,
            IReadOnlyList<ProcessDetouringStatusData> detouringStatuses = null,
            long maxDetoursHeapSize = 0,
            Dictionary<string, int> pipProperties = null)
        {
            return new SandboxedProcessPipExecutionResult(
                SandboxedProcessPipExecutionStatus.PreparationFailed,
                observedFileAccesses: default(SortedReadOnlyArray<ObservedFileAccess, ObservedFileAccessExpandedPathComparer>),
                sharedDynamicDirectoryWriteAccesses: null,
                encodedStandardError: null,
                encodedStandardOutput: null,
                numberOfWarnings: 0,
                unexpectedFileAccesses: null,
                primaryProcessTimes: null,
                jobAccountingInformation: null,
                exitCode: exitCode,
                sandboxPrepMs: 0,
                processSandboxedProcessResultMs: 0,
                processStartTime: 0L,
                allReportedFileAccesses: null,
                detouringStatuses: detouringStatuses,
                maxDetoursHeapSize: maxDetoursHeapSize,
                pipProperties: pipProperties,
                timedOut: false,
                hasAzureWatsonDeadProcess: false,
                createdDirectories: null,
                fileAccessesBeforeFirstUndeclaredReWrite: null);
        }

        internal static SandboxedProcessPipExecutionResult FailureButRetryAble(
            SandboxedProcessPipExecutionStatus status,
            RetryInfo retryInfo,
            long maxDetoursHeapSize = 0,
            ProcessTimes primaryProcessTimes = null)
        {
            return new SandboxedProcessPipExecutionResult(
                status,
                observedFileAccesses: default(SortedReadOnlyArray<ObservedFileAccess, ObservedFileAccessExpandedPathComparer>),
                sharedDynamicDirectoryWriteAccesses: null,
                encodedStandardError: null,
                encodedStandardOutput: null,
                numberOfWarnings: 0,
                unexpectedFileAccesses: null,
                primaryProcessTimes: primaryProcessTimes,
                jobAccountingInformation: null,
                exitCode: 0,
                sandboxPrepMs: 0,
                processSandboxedProcessResultMs: 0,
                processStartTime: 0L,
                allReportedFileAccesses: null,
                detouringStatuses: null,
                maxDetoursHeapSize: maxDetoursHeapSize,
                pipProperties: null,
                timedOut: false,
                hasAzureWatsonDeadProcess: false,
                retryInfo: retryInfo,
                createdDirectories: null,
                fileAccessesBeforeFirstUndeclaredReWrite: null);
        }

        internal static SandboxedProcessPipExecutionResult DetouringFailure(SandboxedProcessPipExecutionResult result)
        {
            return new SandboxedProcessPipExecutionResult(
                SandboxedProcessPipExecutionStatus.FileAccessMonitoringFailed,
                observedFileAccesses: result.ObservedFileAccesses,
                sharedDynamicDirectoryWriteAccesses: result.SharedDynamicDirectoryWriteAccesses,
                encodedStandardError: result.EncodedStandardError,
                encodedStandardOutput: result.EncodedStandardOutput,
                numberOfWarnings: result.NumberOfWarnings,
                unexpectedFileAccesses: result.UnexpectedFileAccesses,
                primaryProcessTimes: result.PrimaryProcessTimes,
                jobAccountingInformation: result.JobAccountingInformation,
                exitCode: result.ExitCode,
                sandboxPrepMs: result.SandboxPrepMs,
                processSandboxedProcessResultMs: result.ProcessSandboxedProcessResultMs,
                processStartTime: result.ProcessStartTimeMs,
                allReportedFileAccesses: result.AllReportedFileAccesses,
                detouringStatuses: result.DetouringStatuses,
                maxDetoursHeapSize: result.MaxDetoursHeapSizeInBytes,
                pipProperties: result.PipProperties,
                timedOut: result.TimedOut,
                hasAzureWatsonDeadProcess: result.HasAzureWatsonDeadProcess,
                createdDirectories: result.CreatedDirectories,
                fileAccessesBeforeFirstUndeclaredReWrite: result.FileAccessesBeforeFirstUndeclaredReWrite,
                injectedProcessRuntimeMs: result.InjectedProcessRuntimeMs);
        }

        internal static SandboxedProcessPipExecutionResult RetryProcessDueToUserSpecifiedExitCode(
            int exitCode,
            ProcessTimes primaryProcessTimes,
            JobObject.AccountingInformation? jobAccountingInformation,
            IReadOnlyList<ProcessDetouringStatusData> detouringStatuses,
            long sandboxPrepMs,
            long processSandboxedProcessResultMs,
            long processStartTime,
            long maxDetoursHeapSize,
            Tuple<AbsolutePath, Encoding> encodedStandardError,
            Tuple<AbsolutePath, Encoding> encodedStandardOutput,
            Dictionary<string, int> pipProperties,
            IReadOnlyDictionary<AbsolutePath, IReadOnlyCollection<FileArtifactWithAttributes>> sharedDynamicDirectoryWriteAccesses,
            FileAccessReportingContext unexpectedFileAccesses,
            IReadOnlyDictionary<AbsolutePath, RequestedAccess> fileAccessesBeforeFirstUndeclaredReWrite,
            RetryInfo retryInfo)
        {
            return new SandboxedProcessPipExecutionResult(
                SandboxedProcessPipExecutionStatus.ExecutionFailed,
                observedFileAccesses: default(SortedReadOnlyArray<ObservedFileAccess, ObservedFileAccessExpandedPathComparer>),
                sharedDynamicDirectoryWriteAccesses: sharedDynamicDirectoryWriteAccesses,
                encodedStandardError: encodedStandardError,
                encodedStandardOutput: encodedStandardOutput,
                numberOfWarnings: 0,
                unexpectedFileAccesses: unexpectedFileAccesses,
                primaryProcessTimes: primaryProcessTimes,
                jobAccountingInformation: jobAccountingInformation,
                exitCode: exitCode,
                sandboxPrepMs: sandboxPrepMs,
                processSandboxedProcessResultMs: processSandboxedProcessResultMs,
                processStartTime: processStartTime,
                allReportedFileAccesses: null,
                detouringStatuses: detouringStatuses,
                maxDetoursHeapSize: maxDetoursHeapSize,
                pipProperties: pipProperties,
                timedOut: false,
                hasAzureWatsonDeadProcess: false,
                retryInfo: retryInfo,
                createdDirectories: null,
                fileAccessesBeforeFirstUndeclaredReWrite: fileAccessesBeforeFirstUndeclaredReWrite);
        }

        internal static SandboxedProcessPipExecutionResult MismatchedMessageCountFailure(SandboxedProcessPipExecutionResult result, bool disableRetries)
            => RetriableResult(result, SandboxedProcessPipExecutionStatus.FileAccessMonitoringFailed, RetryInfo.GetDefault(RetryReason.MismatchedMessageCount, disableRetries, processWasNotStarted: false));

        internal static SandboxedProcessPipExecutionResult SandboxInternalErrorFailure(SandboxedProcessPipExecutionResult result, bool disableRetries)
            => RetriableResult(result, SandboxedProcessPipExecutionStatus.ExecutionFailed, RetryInfo.GetDefault(RetryReason.SandboxInternalError, disableRetries, processWasNotStarted: false));

        private static SandboxedProcessPipExecutionResult RetriableResult(SandboxedProcessPipExecutionResult result, SandboxedProcessPipExecutionStatus status, RetryInfo retryInfo)
            => new(
                   status,
                   result.ObservedFileAccesses,
                   result.SharedDynamicDirectoryWriteAccesses,
                   result.EncodedStandardOutput,
                   result.EncodedStandardError,
                   result.NumberOfWarnings,
                   result.UnexpectedFileAccesses,
                   result.PrimaryProcessTimes,
                   result.JobAccountingInformation,
                   result.ExitCode,
                   result.SandboxPrepMs,
                   result.ProcessSandboxedProcessResultMs,
                   result.ProcessStartTimeMs,
                   result.AllReportedFileAccesses,
                   result.DetouringStatuses,
                   result.MaxDetoursHeapSizeInBytes,
                   result.PipProperties,
                   result.TimedOut,
                   result.HasAzureWatsonDeadProcess,
                   result.CreatedDirectories,
                   result.FileAccessesBeforeFirstUndeclaredReWrite,
                   retryInfo: retryInfo,
                   result.InjectedProcessRuntimeMs);

        /// <summary>
        /// Indicates if the pip succeeded.
        /// </summary>
        public readonly SandboxedProcessPipExecutionStatus Status;

        /// <summary>
        /// All write accesses that were detected on shared dynamic directories
        /// </summary>
        /// <remarks>
        /// Keys are the paths to each shared dynamic directory. Values are paths where
        /// write attempts occurred.
        /// </remarks>
        public readonly IReadOnlyDictionary<AbsolutePath, IReadOnlyCollection<FileArtifactWithAttributes>> SharedDynamicDirectoryWriteAccesses;

        /// <summary>
        /// Observed accesses that were reported explicitly (e.g. as part of a directory dependency).
        /// </summary>
        public readonly SortedReadOnlyArray<ObservedFileAccess, ObservedFileAccessExpandedPathComparer> ObservedFileAccesses;

        /// <summary>
        /// The max Detours heap size for processes of this pip.
        /// </summary>
        public readonly long MaxDetoursHeapSizeInBytes;

        /// <summary>
        /// Context containing counters for unexpected file accesses reported so far (allowlisted, cacheable-allowlisted, etc),
        /// and a list of those unexpected file accesses which were not allowlisted (violations).
        /// Note that these counts includes both error and warning level violations, depending on enforcement configuration.
        /// Additional unexpected accesses may be reported using this context (e.g. based on deferred validation of <see cref="ObservedFileAccesses"/>).
        /// Note that this field is present (non-null) even if there were no unexpected accesses.
        /// </summary>
        public readonly FileAccessReportingContext UnexpectedFileAccesses;

        /// <summary>
        /// Optional path to standard output.
        /// </summary>
        public readonly Tuple<AbsolutePath, Encoding> EncodedStandardOutput;

        /// <summary>
        /// Optional path to standard error.
        /// </summary>
        public readonly Tuple<AbsolutePath, Encoding> EncodedStandardError;

        /// <summary>
        /// Numbers of warnings in <code>EncodedStandardOutput</code> and <code>EncodedStandardError</code>.
        /// </summary>
        public readonly int NumberOfWarnings;

        /// <summary>
        /// Gets the timings of the primary process (the one started directly). This does not account for any child processes.
        /// </summary>
        public readonly ProcessTimes PrimaryProcessTimes;

        /// <summary>
        /// If available, gets the accounting information for the job representing the entire process tree that was executed (i.e., including child processes).
        /// </summary>
        public readonly JobObject.AccountingInformation? JobAccountingInformation;

        /// <summary>
        /// All reported file accesses.
        /// </summary>
        /// <remarks>
        /// This field is null if <see cref=" BuildXL.Utilities.Configuration.ISandboxConfiguration.LogObservedFileAccesses"/> is false or 
        /// <see cref=" BuildXL.Utilities.Configuration.IUnsafeSandboxConfigurationWithSafeOrSafer.MonitorFileAccesses"/> is false.
        /// </remarks>
        public readonly IReadOnlyList<ReportedFileAccess> AllReportedFileAccesses;

        /// <summary>
        /// Optional list of all Detouring Status messages received.
        /// </summary>
        public IReadOnlyList<ProcessDetouringStatusData> DetouringStatuses { get; internal set; }

        /// <summary>
        /// Extract a pip property and the count of that property, if a value matching the PipProperty regex was defined in the process output
        /// </summary>
        public Dictionary<string, int> PipProperties { get; set; }

        /// <summary>
        /// Running time injected via a <c>##bxl[runtimeSecs]=value</c> hint line in the process output,
        /// when <see cref="BuildXL.Pips.Operations.Process.EnableBuildXLHintScanning"/> is enabled. Null when no valid hint was found.
        /// </summary>
        public long? InjectedProcessRuntimeMs { get; set; }

        /// <summary>
        /// A flag to denote if the process was retried based on a User set retry code
        /// </summary>
        public bool HadUserRetries { get; set; }

        /// <summary>
        /// Indicates the reason for pip failure. Can be retried on the same or a different worker.
        /// </summary>
        public RetryInfo RetryInfo { get; set; }

        /// <summary>
        /// Collection of directories that were succesfully created during pip execution. 
        /// </summary>
        /// <remarks>
        /// Observe there is no guarantee those directories still exist. However, there was a point during the execution of the associated pip when these directories 
        /// were not there, the running pip created them and the creation was successful. 
        /// Only populated if allowed undeclared reads is on, since these are used for computing directory fingerprint enumeration when undeclared files are allowed.
        /// </remarks>
        public IReadOnlySet<AbsolutePath> CreatedDirectories { get; }

        /// <summary>
        /// The requested accesses per path before the first undeclared rewrite.
        /// </summary>
        /// <remarks>
        /// We are interested in knowing whether the pip is using this path as an input before an undeclared rewrite. At this point just for telemetry purposes: If the path 
        /// was accessed before the rewrite, BuildXL may not have had the opportunity to hash the original content, and we want to understand how often this happens.
        /// </remarks>
        public IReadOnlyDictionary<AbsolutePath, RequestedAccess> FileAccessesBeforeFirstUndeclaredReWrite { get; }

        /// <summary>
        /// How long the process has been suspended
        /// </summary>
        public long SuspendedDurationMs { get; set; }

        private bool ProcessCompletedExecution(SandboxedProcessPipExecutionStatus status) =>
            status != SandboxedProcessPipExecutionStatus.PreparationFailed && 
            status != SandboxedProcessPipExecutionStatus.Canceled &&
            status != SandboxedProcessPipExecutionStatus.ExecutionFailed;

        /// <summary>
        /// Maintains a linked list of previous <see cref="SandboxedProcessPipExecutionResult" /> resulting from inline retries.
        /// </summary>
        /// <remarks>
        /// The value is null if there has been no retry.
        /// </remarks>
        public SandboxedProcessPipExecutionResult PreviousResult { get; set; }

        /// <nodoc />
        public SandboxedProcessPipExecutionResult(
            SandboxedProcessPipExecutionStatus status,
            SortedReadOnlyArray<ObservedFileAccess, ObservedFileAccessExpandedPathComparer> observedFileAccesses,
            IReadOnlyDictionary<AbsolutePath, IReadOnlyCollection<FileArtifactWithAttributes>> sharedDynamicDirectoryWriteAccesses,
            Tuple<AbsolutePath, Encoding> encodedStandardOutput,
            Tuple<AbsolutePath, Encoding> encodedStandardError,
            int numberOfWarnings,
            FileAccessReportingContext unexpectedFileAccesses,
            ProcessTimes primaryProcessTimes,
            JobObject.AccountingInformation? jobAccountingInformation,
            int exitCode,
            long sandboxPrepMs,
            long processSandboxedProcessResultMs,
            long processStartTime,
            IReadOnlyList<ReportedFileAccess> allReportedFileAccesses,
            IReadOnlyList<ProcessDetouringStatusData> detouringStatuses,
            long maxDetoursHeapSize,
            Dictionary<string, int> pipProperties,
            bool timedOut,
            bool hasAzureWatsonDeadProcess,
            IReadOnlySet<AbsolutePath> createdDirectories,
            IReadOnlyDictionary<AbsolutePath, RequestedAccess> fileAccessesBeforeFirstUndeclaredReWrite,
            RetryInfo retryInfo = null,
            long? injectedProcessRuntimeMs = null)
        {
            Contract.Requires(!ProcessCompletedExecution(status) || observedFileAccesses.IsValid);
            Contract.Requires(!ProcessCompletedExecution(status) || unexpectedFileAccesses != null);
            Contract.Requires(!ProcessCompletedExecution(status) || primaryProcessTimes != null);
            Contract.Requires(encodedStandardOutput == null || (encodedStandardOutput.Item1.IsValid && encodedStandardOutput.Item2 != null));
            Contract.Requires(encodedStandardError == null || (encodedStandardError.Item1.IsValid && encodedStandardError.Item2 != null));
            Contract.Requires(numberOfWarnings >= 0);
            Contract.Requires(retryInfo == null || status != SandboxedProcessPipExecutionStatus.Succeeded);

            // Protect against invalid combinations of RetryLocation and RetryReason
            Contract.Requires(!retryInfo.CanBeRetriedInlineOrFalseIfNull() || retryInfo.RetryReason != RetryReason.ResourceExhaustion);
            Contract.Requires(!retryInfo.CanBeRetriedInlineOrFalseIfNull() || retryInfo.RetryReason != RetryReason.ProcessStartFailure);
            Contract.Requires(!retryInfo.CanBeRetriedInlineOrFalseIfNull() || retryInfo.RetryReason != RetryReason.TempDirectoryCleanupFailure);
            Contract.Requires(!retryInfo.CanBeRetriedInlineOrFalseIfNull() || retryInfo.RetryReason != RetryReason.RemoteWorkerFailure);

            Status = status;
            ObservedFileAccesses = observedFileAccesses;
            UnexpectedFileAccesses = unexpectedFileAccesses;
            EncodedStandardOutput = encodedStandardOutput;
            EncodedStandardError = encodedStandardError;
            NumberOfWarnings = numberOfWarnings;
            PrimaryProcessTimes = primaryProcessTimes;
            JobAccountingInformation = jobAccountingInformation;
            ExitCode = exitCode;
            SandboxPrepMs = sandboxPrepMs;
            ProcessSandboxedProcessResultMs = processSandboxedProcessResultMs;
            ProcessStartTimeMs = processStartTime;
            AllReportedFileAccesses = allReportedFileAccesses;
            DetouringStatuses = detouringStatuses;
            MaxDetoursHeapSizeInBytes = maxDetoursHeapSize;
            SharedDynamicDirectoryWriteAccesses = sharedDynamicDirectoryWriteAccesses;
            PipProperties = pipProperties;
            InjectedProcessRuntimeMs = injectedProcessRuntimeMs;
            TimedOut = timedOut;
            HasAzureWatsonDeadProcess = hasAzureWatsonDeadProcess;
            RetryInfo = retryInfo;
            CreatedDirectories = createdDirectories ?? CollectionUtilities.EmptySet<AbsolutePath>();
            FileAccessesBeforeFirstUndeclaredReWrite = fileAccessesBeforeFirstUndeclaredReWrite ?? CollectionUtilities.EmptyDictionary<AbsolutePath, RequestedAccess>();
        }

        /// <summary>
        /// The exit code from the execution of this pip.
        /// </summary>
        public int ExitCode { get; internal set; }
        
        /// <summary>
        /// Duration of sandbox preparation in milliseconds
        /// </summary>
        public long SandboxPrepMs { get; internal set; }

        /// <summary>
        /// Duration of ProcessSandboxedProcessResult in milliseconds
        /// </summary>
        public long ProcessSandboxedProcessResultMs { get; set; }

        /// <summary>
        /// Duration of process start time in milliseconds
        /// </summary>
        public long ProcessStartTimeMs { get; set; }

        /// <summary>
        /// Whether it is timedout
        /// </summary>
        public bool TimedOut { get; set; }

        /// <summary>
        /// Whether or not it has an Azure Watson dead process (can be a child process).
        /// </summary>
        public bool HasAzureWatsonDeadProcess { get; }
    }
}
