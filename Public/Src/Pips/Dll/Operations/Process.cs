// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.ContractsLight;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BuildXL.Pips.Builders;
using BuildXL.Utilities;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration;
using BuildXL.Pips.Reclassification;

namespace BuildXL.Pips.Operations
{
    /// <summary>
    /// Specification of a Process invocation
    /// </summary>
    public sealed partial class Process : Pip
    {
        /// <summary>
        /// Minimum process weight
        /// </summary>
        public const int MinWeight = 1;

        /// <summary>
        /// Minimum priority.  These pips go last.
        /// </summary>
        public const int MinPriority = 0;

        /// <summary>
        /// Maximum priority.  These pips go first.
        /// </summary>
        public const int MaxPriority = 127;

        /// <summary>
        /// Maximum allowed timeout
        /// </summary>
        public static readonly TimeSpan MaxTimeout = int.MaxValue.MillisecondsToTimeSpan();

        /// <summary>
        /// Process options.
        /// </summary>
        public readonly Options ProcessOptions;

        /// <summary>
        /// Environment variable containing the DirectGraph endpoint supplied during process preparation.
        /// </summary>
        public const string DirectGraphChannelEnvironmentVariable = "BUILDXL_DIRECT_GRAPH_CHANNEL";

        /// <summary>Ephemeral capability token for authenticating the process's DirectGraph stream.</summary>
        public const string DirectGraphAuthenticationTokenEnvironmentVariable = "BUILDXL_DIRECT_GRAPH_TOKEN";

        /// <summary>
        /// Whether this process may create additional pips during execution.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool MayCreatePips => (ProcessOptions & Options.MayCreatePips) != 0;

        /// <summary>
        /// Whether re-execution is disabled after the root process may have run.
        /// Implies <see cref="Options.Uncancellable"/> for resource preemption.
        /// This execution policy does not change successful outputs.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool DisableRetries => (ProcessOptions & Options.DisableRetries) != 0;

        /// <summary>
        /// PreserveOutput Trust level which is used to override the allowPreserveOutput option
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public int PreserveOutputsTrustLevel;

        /// <summary>
        /// Mode for absent path probes under opaque directories.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public readonly AbsentPathProbeInUndeclaredOpaquesMode ProcessAbsentPathProbeInUndeclaredOpaquesMode;

        /// <summary>
        /// If valid, load standard input from that file
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Content)]
        public FileArtifact StandardInputFile => StandardInput.File;

        /// <summary>
        /// If valid, use the data as the standard input.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public PipData StandardInputData => StandardInput.Data;

        /// <summary>
        /// If valid, a standard input is present.
        /// </summary>
        public StandardInput StandardInput { get; }

        /// <summary>
        /// If valid, store standard output in that file
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public FileArtifact StandardOutput { get; }

        /// <summary>
        /// If valid, store standard error in that file
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public FileArtifact StandardError { get; }

        /// <summary>
        /// If valid, create and store sandbox trace file at that location.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public FileArtifact TraceFile { get; }

        /// <summary>
        /// Location where standard output / error may be written to.
        /// Must be valid if any of <see cref="StandardOutput" />, <see cref="StandardError" /> properties are not valid.
        /// </summary>
        /// <remarks>
        /// This property does not participate in cache fingerprinting,
        /// as it doesn't lead to any output that in turn could be consumed by any other tool.
        /// The directory and any files placed in that directory will only be consumed by log events.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public AbsolutePath StandardDirectory { get; }

        /// <summary>
        /// Directory unique to this pip under which outputs may be written.
        /// </summary>
        /// <remarks>
        /// This property does not participate in cache fingerprinting,
        /// If set, this corresponds to the unique output directory as provided by a pip builder.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public AbsolutePath UniqueOutputDirectory { get; }

        /// <summary>
        /// File path of which the source shange affected inputs are written into.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public FileArtifact ChangeAffectedInputListWrittenFile { get; }

        /// <summary>
        /// If valid, points to the response (that is also referenced by <see cref="Arguments" />).
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public FileArtifact ResponseFile { get; }

        /// <summary>
        /// If valid, has the contents that should be written to <see cref="ResponseFile"/> before the process is executed
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public PipData ResponseFileData { get; }

        /// <summary>
        /// The tool to execute.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public FileArtifact Executable { get; }

        /// <summary>
        /// The description of the tool associated with the pip, or StringId.Invalid if the pip doesn't map to a tool.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public readonly StringId ToolDescription;

        /// <summary>
        /// The working directory of the process.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public AbsolutePath WorkingDirectory { get; }

        /// <summary>
        /// The Arguments to the process.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public PipData Arguments { get; }

        /// <summary>
        /// The environment variables.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<EnvironmentVariable> EnvironmentVariables { get; }

        /// <summary>
        /// Verdict for an environment that needs no credential scan.
        /// </summary>
        internal static readonly Task<CredentialScanOutcome> CredentialScanNotRequired = Task.FromResult(CredentialScanOutcome.Succeeded);

        /// <summary>
        /// Runtime-only credential scan outcome for this process's environment.
        /// Already succeeded when no scan applies.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public Task<CredentialScanOutcome> CredentialScanCompletion { get; internal set; } = CredentialScanNotRequired;

        /// <summary>
        /// An interval value that indicates after which time a tool will start issuing warnings that it is running longer than
        /// anticipated.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public TimeSpan? WarningTimeout { get; }

        /// <summary>
        /// A hard timeout after which the Process will be marked as failing due to timeout and terminated.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public TimeSpan? Timeout { get; }

        /// <summary>
        /// Regular file inputs requiring filesystem access. Each member of the array is distinct.
        /// </summary>
        /// <remarks>
        /// <code>Dependencies</code> and
        /// <code>Outputs</code>
        /// together must mention all file artifacts referenced by other properties of this Pip.
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Content)]
        public ReadOnlyArray<FileArtifact> RegularDependencies { get; }

        /// <summary>
        /// Regular directory inputs requiring filesystem access. Each member of the array is distinct.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Content)]
        public ReadOnlyArray<DirectoryArtifact> RegularDirectoryDependencies { get; private set; }

        /// <summary>
        /// Content dependencies needed for hashing, but not for filesystem access by this process.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<FileArtifact> HashOnlyFileDependencies { get; }

        /// <summary>
        /// Opaque directory dependencies needed for hashing, but not for filesystem access.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Content)]
        public ReadOnlyArray<DirectoryArtifact> HashOnlyDirectoryDependencies { get; }

        /// <summary>
        /// All file content dependencies, including hash-only inputs. Enumerated without copying the underlying arrays.
        /// </summary>
        /// <remarks>
        /// The underlying collections are disjoint. Use <see cref="RegularDependencies"/> for byte materialization and access permissions.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public IEnumerable<FileArtifact> Dependencies => HashOnlyFileDependencies.Length == 0
            ? RegularDependencies
            : RegularDependencies.Concat(HashOnlyFileDependencies);

        /// <summary>
        /// All directory content dependencies, including hash-only inputs. Enumerated without copying the underlying arrays.
        /// </summary>
        /// <remarks>
        /// The underlying collections are disjoint. Use <see cref="RegularDirectoryDependencies"/> for byte materialization and access permissions.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public IEnumerable<DirectoryArtifact> DirectoryDependencies => HashOnlyDirectoryDependencies.Length == 0
            ? RegularDirectoryDependencies
            : RegularDirectoryDependencies.Concat(HashOnlyDirectoryDependencies);

        /// <summary>
        /// Order-only dependencies.
        /// </summary>
        /// <remarks>
        /// Order dependencies should not contribute to fingerprinting. As the name implies,
        /// order dependencies only affect the order of process executions. Order dependencies
        /// do not affect the outputs of a process execution, i.e., the outputs are only affected
        /// by files or dependencies that the process consumes, as well as the command-line argument.
        /// So cache look-up should not depend on the order dependencies.
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public ReadOnlyArray<PipId> OrderDependencies { get; }

        /// <summary>
        /// External file dependencies
        /// </summary>
        /// <remarks>
        /// These are file dependencies that are not tracked by the scheduler,
        /// but which must still be declared to make the Detour-based file access watcher happy.
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<AbsolutePath> UntrackedPaths { get; }

        /// <summary>
        /// External file dependencies
        /// </summary>
        /// <remarks>
        /// These are entire subdirectory dependencies that are not tracked by the scheduler,
        /// but which must still be declared to make the Detour-based file access watcher happy.
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<AbsolutePath> UntrackedScopes { get; }

        /// <summary>
        /// Optional list of exit codes that represent success. If <code>null</code>, only 0 represents success.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<int> SuccessExitCodes { get; }

        /// <summary>
        /// Optional list of exit codes that makes BuildXL retry the process.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public ReadOnlyArray<int> RetryExitCodes { get; }

        /// <summary>
        /// Optional list of exit codes that makes BuildXL skip downstream pips after the pip has completed, yet return success..
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<int> SucceedFastExitCodes { get; }

        /// <summary>
        /// Optional list of uncacheable exit codes which prevent BuildXL from caching the pip.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<int> UncacheableExitCodes { get; }

        /// <summary>
        /// Optional regular expression to detect warnings in console error / output.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public RegexDescriptor WarningRegex { get; }

        /// <nodoc/>
        public StringId WarningRegexPattern => WarningRegex.Pattern;

        /// <nodoc/>
        public RegexOptions WarningRegexOptions => WarningRegex.Options;

        /// <summary>
        /// Optional regular expression to detect errors in console error / output.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public RegexDescriptor ErrorRegex { get; }

        /// <nodoc/>
        public StringId ErrorRegexPattern => ErrorRegex.Pattern;

        /// <nodoc/>
        public RegexOptions ErrorRegexOptions => ErrorRegex.Options;

        /// <summary>
        /// When false (or not set): process output is scanned for error messages line by line;
        /// 'errorRegex' is applied to each line and if ANY match is found the ENTIRE line is reported.
        /// 
        /// When true: process output is scanned in chunks of up to 10000 lines; 'errorRegex' is applied to
        /// each chunk and only the matches are reported. Furthermore, if 'errorRegex' contains a capture
        /// group named "ErrorMessage", the value of that group is reported; otherwise, the value of the
        /// entire match is reported.
        /// 
        ///   NOTE: because this scanning is done against chunks of text (instead of the entire process output),
        ///         false negatives are possible if an error message spans across multiple chunks.  The scanning
        ///         is done in chunks because attempting to construct a single string from the entire process
        ///         output can easily lead to an "out of memory" exception.
        /// </summary>
        /// <remarks>
        /// Regarding fingerprinting: <see cref="ErrorRegex"/> is currently a part of the process fingerprint, 
        /// even though it cannot affect the outcome (success vs failure) of the process.  This is kind of
        /// strange and should probably be changed in the future.  In that vain, <see cref="EnableMultiLineErrorScanning"/>
        /// is decided to not be included in the process fingerprint.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool EnableMultiLineErrorScanning { get; }

        /// <summary>
        /// File outputs. Each member of the array is distinct.
        /// </summary>
        /// <remarks>
        /// <code>Dependencies</code> and <code>Outputs</code>
        /// together must mention all file artifacts referenced by other properties of this Pip.
        /// Every output artifact contains an <see cref="FileExistence"/> attribute associated with it.
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<FileArtifactWithAttributes> FileOutputs { get; }

        /// <summary>
        /// Directory outputs. Each member of the array is distinct.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<DirectoryArtifact> DirectoryOutputs { get; }

        /// <summary>
        /// Information about how many semaphore units this pip needs to acquire.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public ReadOnlyArray<ProcessSemaphoreInfo> Semaphores { get; }

        /// <summary>
        /// The temp directory, if access is allowed.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public AbsolutePath TempDirectory { get; }

        /// <summary>
        /// Additional temp directories, but none of them are set to TEMP or TMP.
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public ReadOnlyArray<AbsolutePath> AdditionalTempDirectories { get; }

        /// <summary>
        /// Indicates whether this is a shutdown process for a service.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public ServiceInfo ServiceInfo { get; }

        /// <summary>
        /// The # of process slots this process requires when limiting concurrency of process pips.
        /// The total weight of all proceses running concurrently must be less than or equal to the number of available process slots.
        /// The # of available process slots is typically a function of the number of cores on the machine, but can also be limited by runtime resource exhaustion or be set per-build by configuration.
        /// Valid input range for the weight is [min Int32, max Int32] though all values will be effectively coerced to fit within [1, # of process slots]
        /// If a given weight is greater than or equal to # of available process slots, the process will run alone.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public int Weight { get; }

        /// <summary>
        /// Priority hint for scheduling a process pip.
        /// Higher priorities will be scheduled before lower priorities.
        /// Minimum value is 0, max is 99
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public int Priority { get; }

        /// <summary>
        /// A helper flag to indicate if the Test for execution retries is executing.
        /// </summary>
        public bool TestRetries { get; }

        /// <summary>
        /// Whether this Process is a start or shutdown pip for a service
        /// </summary>
        public bool IsStartOrShutdownKind => ServiceInfo != null && ServiceInfo.IsStartOrShutdownKind;

        /// <summary>
        /// File/directory output paths that are preserved if <see cref="AllowPreserveOutputs"/> is enabled. 
        /// </summary>
        /// <remarks>
        /// If the list is empty, all file and directory outputs are preserved. If the list is not empty,
        /// only given paths are preserved and the rest is deleted.
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<AbsolutePath> PreserveOutputAllowlist { get; }

        /// <summary>
        /// Directory scopes under which the pip is allowed to perform undeclared source reads (if <see cref="Options.AllowUndeclaredSourceReads"/> is enabled)
        /// </summary>
        /// <remarks>
        /// If <see cref="AreUndeclaredSourceReadsRestricted"/> is false, the pip can perform unrestricted undeclared reads. Otherwise, undeclared reads can happen under the listed scopes
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<AbsolutePath> AllowedUndeclaredSourceReadScopes { get; }

        /// <summary>
        /// Paths where the pip is allowed to perform undeclared source reads (if <see cref="Options.AllowUndeclaredSourceReads"/> is enabled)
        /// </summary>
        /// <remarks>
        /// If <see cref="AreUndeclaredSourceReadsRestricted"/> is false, the pip can perform unrestricted undeclared reads. Otherwise, undeclared reads can happen under the listed paths
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<AbsolutePath> AllowedUndeclaredSourceReadPaths { get; }

        /// <summary>
        /// Regular expressions where the pip is allowed to perform matching undeclared source reads (if <see cref="Options.AllowUndeclaredSourceReads"/> is enabled)
        /// </summary>
        /// <remarks>
        /// If <see cref="AreUndeclaredSourceReadsRestricted"/> is false, the pip can perform unrestricted undeclared reads. Otherwise, matching undeclared reads can happen given the listed regexes
        /// </remarks>
        [SuppressMessage("Microsoft.Performance", "CA1819:PropertiesShouldNotReturnArrays")]
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<RegexDescriptor> AllowedUndeclaredSourceReadRegexes { get; }
        
        /// <summary>
        /// Whether the process can perform unrestricted undeclared source reads, or should honor <see cref="AllowedUndeclaredSourceReadScopes"/>, 
        /// <see cref="AllowedUndeclaredSourceReadPaths"/> and <see cref="AllowedUndeclaredSourceReadRegexes"/>
        /// </summary>
        public bool AreUndeclaredSourceReadsRestricted => 
            AllowedUndeclaredSourceReadScopes.Length > 0 || AllowedUndeclaredSourceReadPaths.Length > 0 || AllowedUndeclaredSourceReadRegexes.Length > 0;

        /// <summary>
        /// Class constructor
        /// </summary>
        public Process(
            FileArtifact executable,
            AbsolutePath workingDirectory,
            PipData arguments,
            FileArtifact responseFile,
            PipData responseFileData,
            ReadOnlyArray<EnvironmentVariable> environmentVariables,
            StandardInput standardInput,
            FileArtifact standardOutput,
            FileArtifact standardError,
            AbsolutePath standardDirectory,
            TimeSpan? warningTimeout,
            TimeSpan? timeout,
            ReadOnlyArray<FileArtifact> dependencies,
            ReadOnlyArray<FileArtifactWithAttributes> outputs,
            ReadOnlyArray<DirectoryArtifact> directoryDependencies,
            ReadOnlyArray<DirectoryArtifact> directoryOutputs,
            ReadOnlyArray<PipId> orderDependencies,
            ReadOnlyArray<AbsolutePath> untrackedPaths,
            ReadOnlyArray<AbsolutePath> untrackedScopes,
            ReadOnlyArray<StringId> tags,
            ReadOnlyArray<int> successExitCodes,
            ReadOnlyArray<ProcessSemaphoreInfo> semaphores,
            PipProvenance provenance,
            StringId toolDescription,
            ReadOnlyArray<AbsolutePath> additionalTempDirectories,
            RegexDescriptor warningRegex = default,
            RegexDescriptor errorRegex = default,
            bool enableMultiLineErrorScanning = false,
            AbsolutePath uniqueOutputDirectory = default,
            AbsolutePath tempDirectory = default,
            Options options = default,
            bool testRetries = false,
            ServiceInfo serviceInfo = null,
            ReadOnlyArray<int>? retryExitCodes = null,
            ReadOnlyArray<int>? succeedFastExitCodes = null,
            ReadOnlyArray<int>? uncacheableExitCodes = null,
            ReadOnlyArray<PathAtom>? allowedSurvivingChildProcessNames = null,
            TimeSpan? nestedProcessTerminationTimeout = null,
            AbsentPathProbeInUndeclaredOpaquesMode absentPathProbeMode = AbsentPathProbeInUndeclaredOpaquesMode.Unsafe,
            RewritePolicy rewritePolicy = RewritePolicy.DefaultStrict,
            int? weight = null,
            int? priority = null,
            ReadOnlyArray<AbsolutePath>? preserveOutputAllowlist = null,
            FileArtifact changeAffectedInputListWrittenFile = default,
            int? preserveOutputsTrustLevel = null,
            ReadOnlyArray<IBreakawayChildProcess>? childProcessesToBreakawayFromSandbox = null,
            ReadOnlyArray<AbsolutePath>? outputDirectoryExclusions = null,
            ReadOnlyArray<IInternalReclassificationRule>? reclassificationRules = null,
            int? processRetries = null,
            StringId retryAttemptEnvironmentVariable = default,
            FileArtifact traceFile = default,
            ReadOnlyArray<AbsolutePath>? allowedUndeclaredSourceReadScopes = null,
            ReadOnlyArray<AbsolutePath>? allowedUndeclaredSourceReadPaths = null,
            ReadOnlyArray<RegexDescriptor>? allowedUndeclaredSourceReadRegexes = null,
            ReadOnlyArray<FileArtifact>? hashOnlyFileDependencies = null,
            ReadOnlyArray<DirectoryArtifact>? hashOnlyDirectoryDependencies = null)
        {
            Contract.Requires(executable.IsValid);
            Contract.Requires(workingDirectory.IsValid);
            Contract.Requires(arguments.IsValid);
            Contract.RequiresForAll(environmentVariables, environmentVariable => environmentVariable.Name.IsValid);
            Contract.RequiresForAll(environmentVariables, environmentVariable => environmentVariable.Value.IsValid || environmentVariable.IsPassThrough);
            Contract.Requires(dependencies.IsValid);
            Contract.RequiresForAll(dependencies, dependency => dependency.IsValid);
            Contract.Requires(directoryDependencies.IsValid);
            Contract.RequiresForAll(directoryDependencies, directoryDependency => directoryDependency.IsValid);
            Contract.Requires(outputs.IsValid);
            Contract.RequiresForAll(outputs, output => output.IsValid);
            Contract.Requires(directoryOutputs.IsValid);
            Contract.RequiresForAll(outputs, output => !output.IsSourceFile);
            Contract.RequiresForAll(directoryOutputs, directoryOutput => directoryOutput.IsValid);
            Contract.Requires(orderDependencies.IsValid);
            Contract.RequiresForAll(orderDependencies, dependency => dependency != PipId.Invalid);
            Contract.Requires(untrackedPaths.IsValid);
            Contract.RequiresForAll(untrackedPaths, path => path.IsValid);
            Contract.Requires(untrackedScopes.IsValid);
            Contract.RequiresForAll(untrackedScopes, scope => scope.IsValid);
            Contract.Requires(!timeout.HasValue || timeout.Value <= MaxTimeout);
            Contract.Requires(standardDirectory.IsValid || (standardOutput.IsValid && standardError.IsValid));
            Contract.Requires(provenance != null);
            Contract.Requires(additionalTempDirectories.IsValid);
            Contract.RequiresForAll(additionalTempDirectories, path => path.IsValid);
            Contract.Requires(tags.IsValid);
            Contract.Requires(rewritePolicy.IsValid());

#if DEBUG   // a little too expensive for release builds
            Contract.Requires(Contract.Exists(dependencies, d => d == executable), "The executable must be declared as a dependency");
            Contract.Requires(
                !standardInput.IsFile || Contract.Exists(dependencies, d => d == standardInput.File),
                "If provided, the standard-input artifact must be declared as a dependency");
            // (seteplia) Disabling this contract check. Previous (0.1.x) version of RuntimeContracts did nothing for Contract.Exists
            // and after that issue was fixed, the following precondition started failing.
            // Contract.Requires(
            //     !standardOutput.IsValid || Contract.Exists(outputs, o => o.ToFileArtifact() == standardOutput),
            //     "If provided, the standard-error artifact must be declared as an expected output");
            // Contract.Requires(
            //     !standardError.IsValid || Contract.Exists(outputs, o => o.ToFileArtifact() == standardError),
            //     "If provided, the standard-error artifact must be declared as an expected output");
            Contract.Requires(
                !responseFile.IsValid ^ responseFileData.IsValid,
                "If provided, the response-file artifact must have a corresponding ResponseFileData");

            Contract.Requires(outputs.Length == outputs.Distinct().Count());
            Contract.Requires(directoryOutputs.Length == directoryOutputs.Distinct().Count());
            Contract.Requires(dependencies.Length == dependencies.Distinct().Count());
            Contract.Requires(directoryDependencies.Length == directoryDependencies.Distinct().Count());
            Contract.Requires(untrackedPaths.Length == untrackedPaths.Distinct().Count());
            Contract.Requires(untrackedScopes.Length == untrackedScopes.Distinct().Count());
            Contract.Requires(additionalTempDirectories.Length == additionalTempDirectories.Distinct().Count());
            Contract.RequiresForAll(semaphores, s => s.IsValid);
            Contract.Requires(semaphores.Length == semaphores.Distinct().Count());
            Contract.RequiresForAll(hashOnlyFileDependencies ?? ReadOnlyArray<FileArtifact>.Empty, file => file.IsValid && !dependencies.Contains(file) && file != executable && (!standardInput.IsFile || file != standardInput.File));
            Contract.RequiresForAll(hashOnlyDirectoryDependencies ?? ReadOnlyArray<DirectoryArtifact>.Empty, directory => directory.IsValid && !directoryDependencies.Contains(directory));
#endif

            Provenance = provenance;
            Tags = tags;
            Executable = executable;
            ToolDescription = toolDescription;
            WorkingDirectory = workingDirectory;
            Arguments = arguments;
            ResponseFile = responseFile;
            ResponseFileData = responseFileData;
            StandardOutput = standardOutput;
            StandardError = standardError;
            StandardInput = standardInput;
            StandardDirectory = standardDirectory;
            WarningTimeout = warningTimeout;
            Timeout = timeout;

            // We allow any IEnumerable for these fields, but perform a copy up-front. 
            // See the remarks of RemoveDuplicateFileArtifacts for why it is used on the input / output lists.
            RegularDependencies = dependencies;
            RegularDirectoryDependencies = directoryDependencies;
            HashOnlyFileDependencies = hashOnlyFileDependencies ?? ReadOnlyArray<FileArtifact>.Empty;
            HashOnlyDirectoryDependencies = hashOnlyDirectoryDependencies ?? ReadOnlyArray<DirectoryArtifact>.Empty;
            FileOutputs = outputs;
            DirectoryOutputs = directoryOutputs;
            OrderDependencies = orderDependencies;
            UntrackedPaths = untrackedPaths;
            UntrackedScopes = untrackedScopes;
            EnvironmentVariables = environmentVariables;
            SuccessExitCodes = successExitCodes;
            RetryExitCodes = retryExitCodes ?? ReadOnlyArray<int>.Empty;
            SucceedFastExitCodes = succeedFastExitCodes ?? ReadOnlyArray<int>.Empty;
            UncacheableExitCodes = uncacheableExitCodes ?? ReadOnlyArray<int>.Empty;
            WarningRegex = warningRegex;
            ErrorRegex = errorRegex;
            EnableMultiLineErrorScanning = enableMultiLineErrorScanning;
            UniqueOutputDirectory = uniqueOutputDirectory;
            Semaphores = semaphores;
            TempDirectory = tempDirectory;
            TestRetries = testRetries;
            ServiceInfo = serviceInfo;
            AdditionalTempDirectories = additionalTempDirectories;
            AllowedSurvivingChildProcessNames = allowedSurvivingChildProcessNames ?? ReadOnlyArray<PathAtom>.Empty;
            NestedProcessTerminationTimeout = nestedProcessTerminationTimeout;
            ProcessAbsentPathProbeInUndeclaredOpaquesMode = absentPathProbeMode;
            RewritePolicy = rewritePolicy.StrictDefaultsIfAbsent();
            Weight = weight.HasValue && weight.Value >= MinWeight ? weight.Value : MinWeight;
            Priority = priority.HasValue && priority.Value >= MinPriority ? (priority <= MaxPriority ? priority.Value : MaxPriority) : MinPriority;
            PreserveOutputAllowlist = preserveOutputAllowlist ?? ReadOnlyArray<AbsolutePath>.Empty;
            ChangeAffectedInputListWrittenFile = changeAffectedInputListWrittenFile;

            if (PreserveOutputAllowlist.Length != 0)
            {
                options |= Options.HasPreserveOutputAllowlist;
            }

            if ((options & Options.DisableRetries) != 0)
            {
                // Scheduler preemption assumes the process can be retried. Once this process starts,
                // it may have side effects that make rerunning it unsafe.
                options |= Options.Uncancellable;
            }

            ProcessOptions = options;
            PreserveOutputsTrustLevel = preserveOutputsTrustLevel ?? (int)PreserveOutputsTrustValue.Lowest;
            ChildProcessesToBreakawayFromSandbox = childProcessesToBreakawayFromSandbox ?? ReadOnlyArray<IBreakawayChildProcess>.Empty;
            OutputDirectoryExclusions = outputDirectoryExclusions ?? ReadOnlyArray<AbsolutePath>.Empty;
            ReclassificationRules = reclassificationRules ?? ReadOnlyArray<IInternalReclassificationRule>.Empty;
            ProcessRetries = processRetries;
            RetryAttemptEnvironmentVariable = retryAttemptEnvironmentVariable;
            TraceFile = traceFile;
            AllowedUndeclaredSourceReadScopes = allowedUndeclaredSourceReadScopes ?? ReadOnlyArray<AbsolutePath>.Empty;
            AllowedUndeclaredSourceReadPaths = allowedUndeclaredSourceReadPaths ?? ReadOnlyArray<AbsolutePath>.Empty;
            AllowedUndeclaredSourceReadRegexes = allowedUndeclaredSourceReadRegexes ?? ReadOnlyArray<RegexDescriptor>.Empty;
            // If AllowedUndeclaredSourceReadScopes/Paths/Regexes are non-empty lists, that implicitly enables allowed undeclared source reads
            if (AreUndeclaredSourceReadsRestricted)
            {
                options |= Options.AllowUndeclaredSourceReads;
            }
        }

        /// <summary>
        /// Clone and override select properties.
        /// </summary>
        public Process Override(
            FileArtifact? executable = null,
            AbsolutePath? workingDirectory = null,
            PipData? arguments = null,
            FileArtifact? responseFile = null,
            PipData? responseFileData = null,
            ReadOnlyArray<EnvironmentVariable>? environmentVariables = null,
            StandardInput? standardInput = null,
            FileArtifact? standardOutput = null,
            FileArtifact? standardError = null,
            AbsolutePath? standardDirectory = null,
            TimeSpan? warningTimeout = null,
            TimeSpan? timeout = null,
            ReadOnlyArray<FileArtifact>? dependencies = null,
            ReadOnlyArray<FileArtifactWithAttributes>? fileOutputs = null,
            ReadOnlyArray<DirectoryArtifact>? directoryDependencies = null,
            ReadOnlyArray<DirectoryArtifact>? directoryOutputs = null,
            ReadOnlyArray<PipId>? orderDependencies = null,
            ReadOnlyArray<AbsolutePath>? untrackedPaths = null,
            ReadOnlyArray<AbsolutePath>? untrackedScopes = null,
            ReadOnlyArray<StringId>? tags = null,
            ReadOnlyArray<int>? successExitCodes = null,
            ReadOnlyArray<ProcessSemaphoreInfo>? semaphores = null,
            PipProvenance provenance = null,
            StringId? toolDescription = null,
            ReadOnlyArray<AbsolutePath>? additionalTempDirectories = null,
            RegexDescriptor? warningRegex = null,
            RegexDescriptor? errorRegex = null,
            bool? enableMultiLineErrorScanning = null,
            AbsolutePath? uniqueOutputDirectory = null,
            AbsolutePath? redirectedDirectoryRoot = null,
            AbsolutePath? tempDirectory = null,
            Options? options = null,
            bool? testRetries = null,
            ServiceInfo serviceInfo = null,
            ReadOnlyArray<int>? retryExitCodes = null,
            ReadOnlyArray<int>? succeedFastExitCodes = null,
            ReadOnlyArray<int>? uncacheableExitCodes = null,
            ReadOnlyArray<PathAtom>? allowedSurvivingChildProcessNames = null,
            TimeSpan? nestedProcessTerminationTimeout = null,
            AbsentPathProbeInUndeclaredOpaquesMode absentPathProbeMode = AbsentPathProbeInUndeclaredOpaquesMode.Unsafe,
            RewritePolicy rewritePolicy = RewritePolicy.DefaultStrict,
            int? weight = null,
            int? priority = null,
            ReadOnlyArray<AbsolutePath>? preserveOutputAllowlist = null,
            FileArtifact? changeAffectedInputListWrittenFilePath = default,
            int? preserveOutputsTrustLevel = null,
            FileArtifact? traceFile = default,
            ReadOnlyArray<FileArtifact>? hashOnlyFileDependencies = null,
            ReadOnlyArray<DirectoryArtifact>? hashOnlyDirectoryDependencies = null)
        {
            return new Process(
                executable ?? Executable,
                workingDirectory ?? WorkingDirectory,
                arguments ?? Arguments,
                responseFile ?? ResponseFile,
                responseFileData ?? ResponseFileData,
                environmentVariables ?? EnvironmentVariables,
                standardInput ?? StandardInput,
                standardOutput ?? StandardOutput,
                standardError ?? StandardError,
                standardDirectory ?? StandardDirectory,
                warningTimeout ?? WarningTimeout,
                timeout ?? Timeout,
                dependencies ?? RegularDependencies,
                fileOutputs ?? FileOutputs,
                directoryDependencies ?? RegularDirectoryDependencies,
                directoryOutputs ?? DirectoryOutputs,
                orderDependencies ?? OrderDependencies,
                untrackedPaths ?? UntrackedPaths,
                untrackedScopes ?? UntrackedScopes,
                tags ?? Tags,
                successExitCodes ?? SuccessExitCodes,
                semaphores ?? Semaphores,
                provenance ?? Provenance,
                toolDescription ?? ToolDescription,
                additionalTempDirectories ?? AdditionalTempDirectories,
                warningRegex ?? WarningRegex,
                errorRegex ?? ErrorRegex,
                enableMultiLineErrorScanning ?? EnableMultiLineErrorScanning,
                uniqueOutputDirectory ?? UniqueOutputDirectory,
                tempDirectory ?? TempDirectory,
                options ?? ProcessOptions,
                testRetries ?? TestRetries,
                serviceInfo ?? ServiceInfo,
                retryExitCodes ?? RetryExitCodes,
                succeedFastExitCodes ?? succeedFastExitCodes,
                uncacheableExitCodes ?? UncacheableExitCodes,
                allowedSurvivingChildProcessNames,
                nestedProcessTerminationTimeout,
                absentPathProbeMode,
                rewritePolicy,
                weight,
                priority,
                preserveOutputAllowlist ?? PreserveOutputAllowlist,
                changeAffectedInputListWrittenFilePath ?? ChangeAffectedInputListWrittenFile,
                preserveOutputsTrustLevel ?? PreserveOutputsTrustLevel,
                traceFile: traceFile ?? TraceFile,
                hashOnlyFileDependencies: hashOnlyFileDependencies ?? HashOnlyFileDependencies,
                hashOnlyDirectoryDependencies: hashOnlyDirectoryDependencies ?? HashOnlyDirectoryDependencies)
            {
                // The verdict is runtime state, not a constructor argument.
                CredentialScanCompletion = CredentialScanCompletion,
            };

        }

        /// <inheritdoc />
        public override ReadOnlyArray<StringId> Tags { get; }

        /// <inheritdoc />
        public override PipProvenance Provenance { get; }

        /// <inheritdoc />
        public override PipType PipType => PipType.Process;

        /// <summary>
        /// Whether to ignore nested processes when considering dependencies
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool HasUntrackedChildProcesses => (ProcessOptions & Options.HasUntrackedChildProcesses) != 0;

        /// <summary>
        /// Indicates whether the tool produces path independent outputs (i.e., tool outputs contain full paths).
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool ProducesPathIndependentOutputs => (ProcessOptions & Options.ProducesPathIndependentOutputs) != 0;

        /// <summary>
        /// Indicates if the outputs of this process must be left writable (the build engine may not defensively make them readonly).
        /// This prevents hardlinking of these outputs into the build cache, even if otherwise enabled.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool OutputsMustRemainWritable => (ProcessOptions & Options.OutputsMustRemainWritable) != 0;

        /// <summary>
        /// Whether this process requires admin privilege
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool RequiresAdmin => (ProcessOptions & Options.RequiresAdmin) != 0;

        /// <summary>
        /// Indicates the process may run without deleting prior outputs from a previous run.
        /// </summary>
        public bool AllowPreserveOutputs => (ProcessOptions & Options.AllowPreserveOutputs) != 0;

        /// <summary>
        /// Indicates the process run for tool that has incremental build capability.
        /// </summary>
        public bool IncrementalTool => (ProcessOptions & Options.IncrementalTool) == Options.IncrementalTool;

        /// <summary>
        /// Whether this process consumes /unsafe_GlobalPassthroughEnvVars and /unsafe_GlobalUntrackedScopes passed from the command line
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool RequireGlobalDependencies => (ProcessOptions & Options.RequireGlobalDependencies) == Options.RequireGlobalDependencies;

        /// <summary>
        /// Indicates whether this is a light process.
        /// </summary>
        public bool IsLight => (ProcessOptions & Options.IsLight) != 0;

        /// <summary>
        /// Indicates whether this is a service process.
        /// </summary>
        public bool IsService => ServiceInfo != null && ServiceInfo.Kind == ServicePipKind.Service;

        /// <summary>
        /// <see cref="Options.AllowUndeclaredSourceReads"/>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool AllowUndeclaredSourceReads => (ProcessOptions & Options.AllowUndeclaredSourceReads) != 0;

        /// <summary>
        /// <see cref="Options.TrustStaticallyDeclaredAccesses"/>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool TrustStaticallyDeclaredAccesses => (ProcessOptions & Options.TrustStaticallyDeclaredAccesses) != 0;

        /// <summary>
        /// <see cref="Options.PreservePathSetCasing"/>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool PreservePathSetCasing => (ProcessOptions & Options.PreservePathSetCasing) != 0;

        /// <summary>
        /// <see cref="Options.WritingToStandardErrorFailsExecution"/>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool WritingToStandardErrorFailsExecution => (ProcessOptions & Options.WritingToStandardErrorFailsExecution) != 0;

        /// <summary>
        /// <see cref="Options.DisableFullReparsePointResolving"/>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool DisableFullReparsePointResolving => (ProcessOptions & Options.DisableFullReparsePointResolving) != 0;

        /// <summary>
        /// Shortcut; <see cref="ServiceInfo.ShutdownPipId"/>.
        /// </summary>
        public PipId ShutdownProcessPipId => ServiceInfo?.ShutdownPipId ?? PipId.Invalid;

        /// <summary>
        /// Shortcut; <see cref="ServiceInfo.ServicePipDependencies"/>.
        /// </summary>
        public ReadOnlyArray<PipId> ServicePipDependencies => ServiceInfo?.ServicePipDependencies ?? ReadOnlyArray<PipId>.Empty;

        /// <summary>
        /// Returns the name of the tool
        /// </summary>
        public PathAtom GetToolName(PathTable pathTable) => Executable.Path.GetName(pathTable);

        /// <summary>
        /// The process names, e.g. "mspdbsrv.exe", allowed to be cleaned up by a process pip sandbox job object
        /// without throwing a build error DX0041.
        /// </summary>
        public ReadOnlyArray<PathAtom> AllowedSurvivingChildProcessNames { get; }

        /// <summary>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<IInternalReclassificationRule> ReclassificationRules { get; }

        /// <summary>
        /// Process names that will break away from the sandbox when spawned by the main process
        /// </summary>
        /// <remarks>
        /// The accesses of processes that break away from them sandbox won't be observed.
        /// Processes that breakaway can survive the lifespan of the sandbox
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<IBreakawayChildProcess> ChildProcessesToBreakawayFromSandbox { get; }

        /// <summary>
        /// Directory cones that will be excluded from opaque directories
        /// </summary>
        /// <remarks>
        /// Any artifact produced under any of these directories won't be considered part of any opaque directory output
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public ReadOnlyArray<AbsolutePath> OutputDirectoryExclusions { get; }

        /// <summary>
        /// Maximum number of times BuildXL will retry the pip when it returns an exit code in <see cref="RetryExitCodes"/>
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public int? ProcessRetries { get; }

        /// <summary>
        /// The name of the environment variable BuildXL will use to communicate the pip the number of times the pip has been retried to far.
        /// </summary>
        /// <remarks>
        /// When defined, the first time the pip is executed the value of this environment variable will be 0. If a retry happens by virtue of 'retryExitCodes',
        /// the variable will have value 1, and so on for subsequent retries.
        /// This variable will automatically become a passthrough one and will have no effects on caching.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public StringId RetryAttemptEnvironmentVariable { get; }

        /// <summary>
        /// The configured value for <see cref="ProcessRetries"/> or if not specified, the default value defined in <see cref="IScheduleConfiguration.ProcessRetries"/>
        /// </summary>
        public int ProcessRetriesOrDefault(IScheduleConfiguration schedulerConfiguration) => ProcessRetries ?? schedulerConfiguration.ProcessRetries;

        /// <summary>
        /// Wall clock time limit to wait for nested processes to exit after main process has terminated.
        /// Default value is 30 seconds (SandboxedProcessInfo.DefaultNestedProcessTerminationTimeout).
        /// </summary>
        public TimeSpan? NestedProcessTerminationTimeout { get; }

        /// <summary>
        /// Indicates whether this pip is configured to always miss
        /// </summary>
        /// <remarks>
        /// We always disable cache lookup for processes that run outside of the sandbox
        /// </remarks>
        public bool DisableCacheLookup => DisableSandboxing || (ProcessOptions & Options.DisableCacheLookup) != 0;

        /// <summary>
        /// Indicates whether this pip is configured to run outside of the sandbox
        /// </summary>
        public bool DisableSandboxing => (ProcessOptions & Options.DisableSandboxing) != 0;

        /// <summary>
        /// Whether this process produces any shared output directories
        /// </summary>
        public bool HasSharedOpaqueDirectoryOutputs => DirectoryOutputs.Any(d => d.IsSharedOpaque);

        /// <inheritdoc/>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public override bool BypassFingerprintSalt => (ProcessOptions & Options.BypassFingerprintSalt) != 0;

        /// <summary>
        /// Whether this process must execute on the orchestrator node in a distributed build.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool MustRunOnOrchestrator => (ProcessOptions & Options.MustRunOnOrchestrator) != 0;

        /// <summary>
        /// Whether BuildXL should scan the standard output/error of this process for <c>##bxl</c> hint lines and inject
        /// the values they carry into the scheduler (e.g. <c>##bxl[runtimeSecs]=value</c> overrides the pip's running time).
        /// </summary>
        /// <remarks>
        /// For now this is a scheduling-only hint and is intentionally excluded from the fingerprint. If these hints ever become involved in
        /// the pip's fingerprint, this property should be revised.
        /// </remarks>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public bool EnableBuildXLHintScanning => (ProcessOptions & Options.EnableBuildXLHintScanning) != 0;

        /// <summary>
        /// Whether Azure DevOps test-result publishing commands are forwarded to the executing machine's console.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public bool EnableAzureDevOpsTestResultsPublishing => (ProcessOptions & Options.EnableAzureDevOpsTestResultsPublishing) != 0;

        /// <summary>
        /// The kinds of hints enabled for this process. Publishing test results requires its own explicit opt-in.
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.None)]
        public HintType EnabledHintTypes =>
            (EnableBuildXLHintScanning ? HintType.BuildXL : HintType.None) |
            (EnableAzureDevOpsTestResultsPublishing ? HintType.AzureDevOpsTestResults : HintType.None);

        /// <summary>
        /// What policy to apply when merging redirected outputs back
        /// </summary>
        [PipCaching(FingerprintingRole = FingerprintingRole.Semantic)]
        public RewritePolicy RewritePolicy { get; }

        internal void UnsafeUpdateDirectoryDependencies(ReadOnlyArray<DirectoryArtifact> newDirectoryDependencies)
        {
            RegularDirectoryDependencies = newDirectoryDependencies;
        }

        #region PipUniqueOutputHash

        /// <summary>
        /// Caches the unique output hash computed by <see cref="TryComputePipUniqueOutputHash(PathTable, out long, PathExpander)"/>.
        /// </summary>
        private long? m_cachedUniqueOutputHash;

        /// <summary>
        /// The delimiter for different inputs to the unique output hash computed by <see cref="TryComputePipUniqueOutputHash(PathTable, out long, PathExpander)"/>.
        /// </summary>
        private const char UniqueOutputHashDelimiter = ':';

        /// <summary>
        /// Attempts to create a unique string identifier for a pip based off the pip's declared outputs. 
        /// All outputs in BuildXL are unique to one pip (except for shared opaque directories),
        /// so the first output declared can be used to identify a pip across builds.
        /// </summary>
        /// <returns>
        /// True, if a hash can be computed based off a pip's declared outputs that would reliably and uniquely identify the pip across pips;
        /// otherwise, false.
        /// </returns>
        public bool TryComputePipUniqueOutputHash(PathTable pathTable, out long pipUniqueOutputHash, PathExpander pathExpander = null)
        {
            // All pips must have produce at least one output
            Contract.Assert(FileOutputs.Length + DirectoryOutputs.Length > 0);

            if (m_cachedUniqueOutputHash.HasValue)
            {
                pipUniqueOutputHash = m_cachedUniqueOutputHash.Value;
                return true;
            }

            pipUniqueOutputHash = -1;

            AbsolutePath outputPath;
            int rewriteCount = -1;  
            // Arbitrarily use file outputs before directory outputs
            if (FileOutputs.IsValid && FileOutputs.Length > 0)
            {
                var output = FileOutputs[0];
                outputPath = output.Path;
                rewriteCount = output.RewriteCount;
            }
            else
            {
                var output = DirectoryOutputs[0];

                // There can only be one pip producer for a directory output (opaque directory) with the exception of
                // shared opaque directories.
                // There is no good way to differentiate two pips whose only declared output is the same shared opaque directory,
                // so this function should conservatively bail out for shared opaques.
                if (output.IsSharedOpaque)
                {
                    return false;
                }

                outputPath = DirectoryOutputs[0].Path;
            }

            var pathString = pathExpander == null ? outputPath.ToString(pathTable) : pathExpander.ExpandPath(pathTable, outputPath);
            // A file can have more than one pip producer, so the rewrite count must also be included in the hash
            pipUniqueOutputHash = HashCodeHelper.GetOrdinalIgnoreCaseHashCode64(pathString + UniqueOutputHashDelimiter + rewriteCount.ToString());

            m_cachedUniqueOutputHash = pipUniqueOutputHash;
            return true;
        }
       
        #endregion PipUniqueOutputHash

        #region Serialization
        internal static Process InternalDeserialize(PipReader reader)
        {
            return new Process(
                executable: reader.ReadFileArtifact(),
                workingDirectory: reader.ReadAbsolutePath(),
                arguments: reader.ReadPipData(),
                responseFile: reader.ReadFileArtifact(),
                responseFileData: reader.ReadPipData(),
                environmentVariables: reader.ReadReadOnlyArray(reader1 => ((PipReader)reader1).ReadEnvironmentVariable()),
                standardInput: StandardInput.InternalDeserialize(reader),
                standardOutput: reader.ReadFileArtifact(),
                standardError: reader.ReadFileArtifact(),
                standardDirectory: reader.ReadAbsolutePath(),
                warningTimeout: reader.ReadNullableStruct(reader1 => reader1.ReadTimeSpan()),
                timeout: reader.ReadNullableStruct(reader1 => reader1.ReadTimeSpan()),
                dependencies: reader.ReadDeltaEncodedFileArtifactArray(),
                outputs: reader.ReadDeltaEncodedFileArtifactWithAttributesArray(),
                directoryDependencies: reader.ReadDeltaEncodedDirectoryArtifactArray(),
                directoryOutputs: reader.ReadDeltaEncodedDirectoryArtifactArray(),
                orderDependencies: reader.ReadReadOnlyArray(reader1 => ((PipReader)reader1).ReadPipId()),
                untrackedPaths: reader.ReadDeltaEncodedAbsolutePathArray(),
                untrackedScopes: reader.ReadDeltaEncodedAbsolutePathArray(),
                tags: reader.ReadReadOnlyArray(reader1 => reader1.ReadStringId()),
                successExitCodes: reader.ReadReadOnlyArray(reader1 => reader1.ReadInt32()),
                semaphores: reader.ReadReadOnlyArray(reader1 => ((PipReader)reader1).ReadProcessSemaphoreInfo()),
                provenance: reader.ReadPipProvenance(),
                toolDescription: reader.ReadStringId(),
                additionalTempDirectories: reader.ReadReadOnlyArray(reader1 => reader1.ReadAbsolutePath()),
                warningRegex: reader.ReadRegexDescriptor(),
                errorRegex: reader.ReadRegexDescriptor(),
                enableMultiLineErrorScanning: reader.ReadBoolean(),
                uniqueOutputDirectory: reader.ReadAbsolutePath(),
                tempDirectory: reader.ReadAbsolutePath(),
                options: (Options)reader.ReadInt32(),
                serviceInfo: reader.ReadNullable(reader1 => ServiceInfo.InternalDeserialize(reader1)),
                retryExitCodes: reader.ReadReadOnlyArray(r => r.ReadInt32()),
                allowedSurvivingChildProcessNames: reader.ReadReadOnlyArray(reader1 => reader1.ReadPathAtom()),
                nestedProcessTerminationTimeout: reader.ReadNullableStruct(reader1 => reader1.ReadTimeSpan()),
                absentPathProbeMode: (AbsentPathProbeInUndeclaredOpaquesMode)reader.ReadByte(),
                rewritePolicy: (RewritePolicy)reader.ReadByte(),
                weight: reader.ReadInt32Compact(),
                priority: reader.ReadInt32Compact(),
                preserveOutputAllowlist: reader.ReadReadOnlyArray(r => r.ReadAbsolutePath()),
                changeAffectedInputListWrittenFile: reader.ReadFileArtifact(),
                preserveOutputsTrustLevel: reader.ReadInt32(),
                childProcessesToBreakawayFromSandbox: reader.ReadReadOnlyArray(reader1 => reader1.ReadBreakawayChildProcess()),
                outputDirectoryExclusions: reader.ReadReadOnlyArray(reader1 => reader1.ReadAbsolutePath()),
                reclassificationRules: reader.ReadReadOnlyArray(reader1 => InternalReclassificationRuleSerialization.Deserialize(reader1)),
                processRetries: reader.ReadBoolean() ? (int?)reader.ReadInt32Compact() : null,
                retryAttemptEnvironmentVariable: reader.ReadStringId(),
                succeedFastExitCodes: reader.ReadReadOnlyArray(r => r.ReadInt32()),
                traceFile: reader.ReadFileArtifact(),
                allowedUndeclaredSourceReadScopes: reader.ReadReadOnlyArray(reader1 => reader1.ReadAbsolutePath()),
                allowedUndeclaredSourceReadPaths: reader.ReadReadOnlyArray(reader1 => reader1.ReadAbsolutePath()),
                allowedUndeclaredSourceReadRegexes: reader.ReadReadOnlyArray(reader1 => reader1.ReadRegexDescriptor()),
                uncacheableExitCodes: reader.ReadReadOnlyArray(r => r.ReadInt32()),
                hashOnlyFileDependencies: reader.ReadDeltaEncodedFileArtifactArray(),
                hashOnlyDirectoryDependencies: reader.ReadDeltaEncodedDirectoryArtifactArray());
        }

        /// <inheritdoc />
        internal override void InternalSerialize(PipWriter writer)
        {
            writer.Write(Executable);
            writer.Write(WorkingDirectory);
            writer.Write(Arguments);
            writer.Write(ResponseFile);
            writer.Write(ResponseFileData);
            writer.Write(EnvironmentVariables, (w, v) => ((PipWriter)w).Write(v));
            StandardInput.InternalSerialize(writer);
            writer.Write(StandardOutput);
            writer.Write(StandardError);
            writer.Write(StandardDirectory);
            writer.Write(WarningTimeout, (w, value) => w.Write(value));
            writer.Write(Timeout, (w, value) => w.Write(value));
            writer.WriteDeltaEncodedFileArtifactArray(RegularDependencies);
            writer.WriteDeltaEncodedFileArtifactWithAttributesArray(FileOutputs);
            writer.WriteDeltaEncodedDirectoryArtifactArray(RegularDirectoryDependencies);
            writer.WriteDeltaEncodedDirectoryArtifactArray(DirectoryOutputs);
            writer.Write(OrderDependencies, (w, v) => ((PipWriter)w).Write(v));
            writer.WriteDeltaEncodedAbsolutePathArray(UntrackedPaths);
            writer.WriteDeltaEncodedAbsolutePathArray(UntrackedScopes);
            writer.Write(Tags, (w, v) => w.Write(v));
            writer.Write(SuccessExitCodes, (w, v) => w.Write(v));
            writer.Write(Semaphores, (w, v) => ((PipWriter)w).Write(v));
            writer.Write(Provenance);
            writer.Write(ToolDescription);
            writer.Write(AdditionalTempDirectories, (w, v) => w.Write(v));
            writer.Write(WarningRegex);
            writer.Write(ErrorRegex);
            writer.Write(EnableMultiLineErrorScanning);
            writer.Write(UniqueOutputDirectory);
            writer.Write(TempDirectory);
            writer.Write((int)ProcessOptions);
            writer.Write(ServiceInfo, ServiceInfo.InternalSerialize);
            writer.Write(RetryExitCodes, (w, v) => w.Write(v));
            writer.Write(AllowedSurvivingChildProcessNames, (w, v) => w.Write(v));
            writer.Write(NestedProcessTerminationTimeout, (w, t) => w.Write(t));
            writer.Write((byte)ProcessAbsentPathProbeInUndeclaredOpaquesMode);
            writer.Write((byte)RewritePolicy);
            writer.WriteCompact(Weight);
            writer.WriteCompact(Priority);
            writer.Write(PreserveOutputAllowlist, (w, v) => w.Write(v));
            writer.Write(ChangeAffectedInputListWrittenFile);
            writer.Write(PreserveOutputsTrustLevel);
            writer.Write(ChildProcessesToBreakawayFromSandbox, (w, v) => w.Write(v));
            writer.Write(OutputDirectoryExclusions, (w, v) => w.Write(v));
            writer.Write(ReclassificationRules, (w, v) => InternalReclassificationRuleSerialization.Serialize(w, v));
            writer.Write(ProcessRetries.HasValue);
            if (ProcessRetries.HasValue)
            {
                writer.WriteCompact(ProcessRetries.Value);
            }
            writer.Write(RetryAttemptEnvironmentVariable);
            writer.Write(SucceedFastExitCodes, (w, v) => w.Write(v));
            writer.Write(TraceFile);
            writer.Write(AllowedUndeclaredSourceReadScopes, (w, v) => w.Write(v));
            writer.Write(AllowedUndeclaredSourceReadPaths, (w, v) => w.Write(v));
            writer.Write(AllowedUndeclaredSourceReadRegexes, (w, v) => w.Write(v));
            writer.Write(UncacheableExitCodes, (w, v) => w.Write(v));
            writer.WriteDeltaEncodedFileArtifactArray(HashOnlyFileDependencies);
            writer.WriteDeltaEncodedDirectoryArtifactArray(HashOnlyDirectoryDependencies);
        }
        #endregion
    }
}
