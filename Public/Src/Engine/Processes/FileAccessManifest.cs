// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.ContractsLight;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BuildXL.Native.IO;
using BuildXL.Native.Processes;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Instrumentation.Common;

#nullable enable

namespace BuildXL.Processes
{
    /// <summary>
    /// Describes the set of files that a process may access, and the kind of operations that are permitted
    /// for each file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A newly constructed manifest accumulates path/scope rules, then seals them into the native tree format.
    /// Compact indexed records are written directly into the final buffer on all target frameworks.
    /// </para>
    /// <para>
    /// Construction and sealing must finish before concurrent report processing starts. Sealing
    /// releases mutable construction storage and lookups read the owned serialized buffer, optionally using a
    /// lazily created path index. Deserialized manifests start with a sealed buffer and need no compact builder.
    /// </para>
    /// </remarks>
    public sealed partial class FileAccessManifest
    {
        private const uint ManifestHashTableLoadFactorNumerator = 7;
        private const uint ManifestHashTableLoadFactorDenominator = 10;

        // Promote on the first post-seal lookup. The stress benchmark measures an approximately 9,600 lookup
        // single-thread break-even for a 1.3 MiB index, which would argue for a much larger threshold, but that
        // bound is calibrated against manifest sizes we have observed rather than ones we have not. Promoting at 1
        // keeps the win that motivated this change, which is skipping index construction entirely for the manifests
        // that are never queried after sealing, while never being worse than the previous unconditional eager build
        // for the manifests that are.
        internal const int SealedPathIndexPromotionLookupThreshold = 1;

        private const int SealedPathIndexCreationNotStarted = 0;
        private const int SealedPathIndexCreationInProgress = 1;
        private const int SealedPathIndexCreationCompleted = 2;

        // CODESYNC: DataTypes.h
        [Flags]
        private enum FileAccessBucketOffsetFlag : uint
        {
            ChainStart = 0x01,
            ChainContinuation = 0x02,
            ChainMask = ChainStart | ChainContinuation,
        }

        private Dictionary<StringId, NormalizedPathString>? m_normalizedFragments;
        private CompactManifestBuilder? m_compactBuilder;
        private int m_mutableManifestNodeCount;
        private int m_mutableManifestSerializedSize;

        /// <summary>
        /// File access manifest flags.
        /// </summary>
        private FileAccessManifestFlag m_fileAccessManifestFlag;

        /// <summary>
        /// Extra file access manifest flags.
        /// </summary>
        private FileAccessManifestExtraFlag m_fileAccessManifestExtraFlag;

        /// <summary>
        /// Name of semaphore for counting successfully sent messages.
        /// </summary>
        private string? m_messageSentCountSemaphoreName;

        /// <summary>
        /// Name of semaphore for counting messages sent and received.
        /// </summary>
        private string? m_messageCountSemaphoreName;

        /// <summary>
        /// Owned buffer containing the sealed tree, optionally preceded by the native startup payload header.
        /// </summary>
        private byte[]? m_sealedManifestTreeBlock;

        // Initialized before publishing the buffer and never changed afterward. Tree offsets remain relative to this origin.
        private int m_sealedManifestTreeOffset;
        private int[]? m_sealedPathIndex;
        private int m_sealedPathCount = -1;
        private int m_sealedPathIndexCreationState;
        private int m_sealedPathLookupCount;

        /// <summary>
        /// Whether the path ids embedded in <see cref="m_sealedManifestTreeBlock"/> were produced by <see cref="PathTable"/>.
        /// </summary>
        /// <remarks>
        /// <see cref="Deserialize"/> pairs the serialized tree with a brand new path table, so the embedded path ids
        /// belong to the path table of the process that serialized the manifest and are meaningless here. Lookups
        /// still work in that case because <see cref="TryFindManifestPathForSealedTreeByFragment"/> matches normalized
        /// path fragments rather than path ids, but <see cref="TryFindManifestPathForSealedTree"/> cannot be used
        /// because it is keyed on path ids.
        /// </remarks>
        private bool m_sealedTreePathIdsMatchPathTable = true;

        /// <summary>
        /// Creates an empty instance.
        /// </summary>
        public FileAccessManifest(
            PathTable pathTable,
            DirectoryTranslator? translateDirectories = null,
            IReadOnlyCollection<BreakawayChildProcess>? childProcessesToBreakawayFromSandbox = null)
        {
            PathTable = pathTable;
            m_mutableManifestNodeCount = 1;
            m_mutableManifestSerializedSize = GetSerializedNodeSize(default);
            DirectoryTranslator = translateDirectories;
            ChildProcessesToBreakawayFromSandbox = childProcessesToBreakawayFromSandbox;

            // We are pedantic by default. It's otherwise easy to silently do nothing in e.g. tests.
            FailUnexpectedFileAccesses = true;
            ReportUnexpectedFileAccesses = true;
            ReportFileAccesses = false;
            MonitorChildProcesses = true;
            MonitorNtCreateFile = true;
            MonitorZwCreateOpenQueryFile = true;
            ReportProcessArgs = false;
            ForceReadOnlyForRequestedReadWrite = false;
            IgnoreReparsePoints = false;
            IgnoreFullReparsePointResolving = true; // TODO: Change this when customers onboard the feature.
            IgnoreUntrackedPathsInFullReparsePointResolving = false;
            IgnorePreloadedDlls = false;
            DisableDetours = false;
            IgnoreZwRenameFileInformation = false;
            IgnoreZwOtherFileInformation = false;
            IgnoreNonCreateFileReparsePoints = false;
            IgnoreSetFileInformationByHandle = false;
            NormalizeReadTimestamps = true;
            UseLargeNtClosePreallocatedList = false;
            UseExtraThreadToDrainNtClose = true;
            LogProcessData = false;
            LogProcessDetouringStatus = false;
            HardExitOnErrorInDetours = false;
            CheckDetoursMessageCount = false;
            InternalDetoursErrorNotificationFile = string.Empty;
            UseLargeEnumerationBuffer = false;
            PipId = 0L;
            EnforceAccessPoliciesOnDirectoryCreation = false;
            IgnoreCreateProcessReport = false;
            ProbeDirectorySymlinkAsDirectory = false;
            ExplicitlyReportDirectoryProbes = false;
            PreserveFileSharingBehaviour = false;
            EnableLinuxPTraceSandbox = false;
            EnableLinuxSandboxLogging = false;
            AlwaysRemoteInjectDetoursFrom32BitProcess = false;
            UnconditionallyEnableLinuxPTraceSandbox = false;
            IgnoreDeviceIoControlGetReparsePoint = true;
            IgnoreGetFinalPathNameByHandle = true;
            MonitorCreateProcessAsUser = false;
            // This is an unsafe flag with an unsafe default, so that we don't accidentally break customers who rely on the old behavior. 
            // We will eventually flip the default and/or remove the flag.
            SecurityInodeGetattrIsProbe = true;
        }

        private bool GetFlag(FileAccessManifestFlag flag) => (m_fileAccessManifestFlag & flag) != 0;

        private bool GetExtraFlag(FileAccessManifestExtraFlag flag) => (m_fileAccessManifestExtraFlag & flag) != 0;

        /// <summary>
        /// Gets file access manifest flag.
        /// </summary>
        internal FileAccessManifestFlag Flag => m_fileAccessManifestFlag;

        internal FileAccessManifestExtraFlag ExtraFlag => m_fileAccessManifestExtraFlag;

        private void SetFlag(FileAccessManifestFlag flag, bool value)
        {
            if (value)
            {
                m_fileAccessManifestFlag |= flag;
            }
            else
            {
                m_fileAccessManifestFlag &= ~flag;
            }
        }

        private void SetExtraFlag(FileAccessManifestExtraFlag flag, bool value)
        {
            if (value)
            {
                m_fileAccessManifestExtraFlag |= flag;
            }
            else
            {
                m_fileAccessManifestExtraFlag &= ~flag;
            }
        }

        /// <summary>
        /// Flag indicating if the manifest tree has been frozen into its compact serialized representation.
        /// </summary>
        public bool IsManifestTreeBlockSealed => Volatile.Read(ref m_sealedManifestTreeBlock) is not null;

        /// <summary>
        /// Flag indicating if the manifest tree is available
        /// </summary>
        /// <remarks>
        /// Serialization and deserialization normally leave only the compact byte representation of the node tree.
        /// </remarks>
        public bool IsManifestTreeHydrated => !IsManifestTreeBlockSealed;

        /// <summary>
        /// If true, then the detoured file access functions will write diagnostic messages
        /// to stderr when access to files is prevented.
        /// </summary>
        public bool EnableDiagnosticMessages
        {
            get => GetFlag(FileAccessManifestFlag.DiagnosticMessagesEnabled);
            set => SetFlag(FileAccessManifestFlag.DiagnosticMessagesEnabled, value);
        }

        /// <summary>
        /// If true, then detoured file access functions will treat invalid file access as an
        /// error, and will return an error code to the caller.
        /// If false, then detoured file access functions will treat invalid file access as a
        /// warning, but will still allow the file access to occur.
        /// </summary>
        public bool FailUnexpectedFileAccesses
        {
            get => GetFlag(FileAccessManifestFlag.FailUnexpectedFileAccesses);
            set => SetFlag(FileAccessManifestFlag.FailUnexpectedFileAccesses, value);
        }

        /// <summary>
        /// If true, the detoured process won't be downgrading CreateDirectory call to read-only probe
        /// in cases when the directory already exists.
        /// </summary>
        public bool EnforceAccessPoliciesOnDirectoryCreation
        {
            get => GetFlag(FileAccessManifestFlag.EnforceAccessPoliciesOnDirectoryCreation);
            set => SetFlag(FileAccessManifestFlag.EnforceAccessPoliciesOnDirectoryCreation, value);
        }

        /// <summary>
        /// If true, then the detoured process will execute the Win32 DebugBreak() function
        /// when the process attempts to access a file that is outside of its permitted scope.
        /// </summary>
        public bool BreakOnUnexpectedAccess
        {
            get => GetFlag(FileAccessManifestFlag.BreakOnAccessDenied);
            set => SetFlag(FileAccessManifestFlag.BreakOnAccessDenied, value);
        }

        /// <summary>
        /// If true, then all file accesses will be recorded
        /// </summary>
        public bool ReportFileAccesses
        {
            get => GetFlag(FileAccessManifestFlag.ReportFileAccesses);
            set => SetFlag(FileAccessManifestFlag.ReportFileAccesses, value);
        }

        /// <summary>
        /// If true, then all unexpected file accesses will be recorded
        /// </summary>
        public bool ReportUnexpectedFileAccesses
        {
            get => GetFlag(FileAccessManifestFlag.ReportUnexpectedFileAccesses);
            set => SetFlag(FileAccessManifestFlag.ReportUnexpectedFileAccesses, value);
        }

        /// <summary>
        /// If true, then nested processes will be monitored just like the main process
        /// </summary>
        public bool MonitorChildProcesses
        {
            get => GetFlag(FileAccessManifestFlag.MonitorChildProcesses);
            set => SetFlag(FileAccessManifestFlag.MonitorChildProcesses, value);
        }

        /// <summary>
        /// Monitor files opened for read by NtCreateFile.
        /// </summary>
        /// <remarks>
        /// Monitoring is always enabled by default. This knob remains but is not exposed through BuildXL command line config.
        /// </remarks>
        public bool MonitorNtCreateFile
        {
            get => GetFlag(FileAccessManifestFlag.MonitorNtCreateFile);
            set => SetFlag(FileAccessManifestFlag.MonitorNtCreateFile, value);
        }

        /// <summary>
        /// Monitor files opened for read by ZwCreateOpenQueryFile
        /// </summary>
        public bool MonitorZwCreateOpenQueryFile
        {
            get => GetFlag(FileAccessManifestFlag.MonitorZwCreateOpenQueryFile);
            set => SetFlag(FileAccessManifestFlag.MonitorZwCreateOpenQueryFile, value);
        }

        /// <summary>
        /// If true, force read only for requested read-write access so long as the tool is allowed to read.
        /// </summary>
        public bool ForceReadOnlyForRequestedReadWrite
        {
            get => GetFlag(FileAccessManifestFlag.ForceReadOnlyForRequestedReadWrite);
            set => SetFlag(FileAccessManifestFlag.ForceReadOnlyForRequestedReadWrite, value);
        }

        /// <summary>
        /// If true, allows detouring the ZwRenameFileInformation API.
        /// </summary>
        public bool IgnoreZwRenameFileInformation
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreZwRenameFileInformation);
            set => SetFlag(FileAccessManifestFlag.IgnoreZwRenameFileInformation, value);
        }

        /// <summary>
        /// If true, allows detouring the ZwOtherFileInformation API.
        /// </summary>
        public bool IgnoreZwOtherFileInformation
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreZwOtherFileInformation);
            set => SetFlag(FileAccessManifestFlag.IgnoreZwOtherFileInformation, value);
        }

        /// <summary>
        /// If true, allows following symlinks for Non CreateFile APIs.
        /// </summary>
        public bool IgnoreNonCreateFileReparsePoints
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreNonCreateFileReparsePoints);
            set => SetFlag(FileAccessManifestFlag.IgnoreNonCreateFileReparsePoints, value);
        }

        /// <summary>
        /// If true, ignore report from CreateProcess.
        /// </summary>
        public bool IgnoreCreateProcessReport
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreCreateProcessReport);
            set => SetFlag(FileAccessManifestFlag.IgnoreCreateProcessReport, value);
        }

        /// <summary>
        /// If true, probe directory symlink (or junction) as directory.
        /// </summary>
        public bool ProbeDirectorySymlinkAsDirectory
        {
            get => GetFlag(FileAccessManifestFlag.ProbeDirectorySymlinkAsDirectory);
            set => SetFlag(FileAccessManifestFlag.ProbeDirectorySymlinkAsDirectory, value);
        }

        /// <summary>
        /// If true, allows detouring the SetFileInformationByHandle API.
        /// </summary>
        public bool IgnoreSetFileInformationByHandle
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreSetFileInformationByHandle);
            set => SetFlag(FileAccessManifestFlag.IgnoreSetFileInformationByHandle, value);
        }

        /// <summary>
        /// If true, allows following reparse points without enforcing any file access rules for their embedded targets.
        /// </summary>
        public bool IgnoreReparsePoints
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreReparsePoints);
            set => SetFlag(FileAccessManifestFlag.IgnoreReparsePoints, value);
        }
        
        /// <summary>
        /// Initially BuildXL did not fully resolve file access paths which contained reparse points - especially paths with multiple embedded 
        /// junctions and/or directory symbolic links were not handled correctly, nor were the semantics for symbolic link reporting on Windows 
        /// on par with our Unix implementations. This behavior was mostly incomplete due to performance concerns, but with a resolver cache in
        /// the Detours layer we can slowly migrate partners to using full reparse point resolving. If no resolving at all should happen at all, 
        /// users can still pass 'IgnoreReparsePoints'.
        /// <remarks>If true, paths with reparse points are not fully resolved nor reported and the legacy behavior is honored.</remarks>
        /// </summary>
        public bool IgnoreFullReparsePointResolving
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreFullReparsePointResolving);
            set => SetFlag(FileAccessManifestFlag.IgnoreFullReparsePointResolving, value);
        }

        /// <summary>
        /// If true, untracked paths, when symlinks, are not fully resolved nor reported.
        /// </summary>
        public bool IgnoreUntrackedPathsInFullReparsePointResolving
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.IgnoreUntrackedPathsInFullReparsePointResolving);
            set => SetExtraFlag(FileAccessManifestExtraFlag.IgnoreUntrackedPathsInFullReparsePointResolving, value);
        }

        /// <summary>
        /// If true, allows enforcing file access rules for preloaded (statically) loaded Dlls.
        /// </summary>
        public bool IgnorePreloadedDlls
        {
            get => GetFlag(FileAccessManifestFlag.IgnorePreloadedDlls);
            set => SetFlag(FileAccessManifestFlag.IgnorePreloadedDlls, value);
        }

        /// <summary>
        /// If true, disables detouring any file access APIs, which will lead to incorrect builds.
        /// </summary>
        public bool DisableDetours
        {
            get => GetFlag(FileAccessManifestFlag.DisableDetours);
            set => SetFlag(FileAccessManifestFlag.DisableDetours, value);
        }

        /// <summary>
        /// If true, ignore certain files that are accessed as a side-effect of code coverage collection
        /// </summary>
        public bool IgnoreCodeCoverage
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreCodeCoverage);
            set => SetFlag(FileAccessManifestFlag.IgnoreCodeCoverage, value);
        }

        /// <summary>
        /// If true, the command line arguments of all processes (including child processes) launched by the pip will be reported
        /// </summary>
        public bool ReportProcessArgs
        {
            get => GetFlag(FileAccessManifestFlag.ReportProcessArgs);
            set => SetFlag(FileAccessManifestFlag.ReportProcessArgs, value);
        }

        /// <summary>
        /// If true, all file reads will get a consistent timestamp. When false, actual timestamps will be allowed to flow
        /// through, as long as they are newer than the static <see cref="WellKnownTimestamps.NewInputTimestamp"/> used for enforcing rewrite order.
        /// </summary>
        public bool NormalizeReadTimestamps
        {
            get => GetFlag(FileAccessManifestFlag.NormalizeReadTimestamps);
            set => SetFlag(FileAccessManifestFlag.NormalizeReadTimestamps, value);
        }

        /// <summary>
        /// Whether BuildXL will use larger NtClose preallocated list.
        /// </summary>
        public bool UseLargeNtClosePreallocatedList
        {
            get => GetFlag(FileAccessManifestFlag.UseLargeNtClosePreallocatedList);
            set => SetFlag(FileAccessManifestFlag.UseLargeNtClosePreallocatedList, value);
        }

        /// <summary>
        /// Whether BuildXL will use extra thread to drain NtClose handle List or clean the cache directly.
        /// </summary>
        public bool UseExtraThreadToDrainNtClose
        {
            get => GetFlag(FileAccessManifestFlag.UseExtraThreadToDrainNtClose);
            set => SetFlag(FileAccessManifestFlag.UseExtraThreadToDrainNtClose, value);
        }

        /// <summary>
        /// Determines whether BuildXL will collect proccess execution data, kernel/user mode time and IO counts.
        /// </summary>
        public bool LogProcessData
        {
            get => GetFlag(FileAccessManifestFlag.LogProcessData);
            set => SetFlag(FileAccessManifestFlag.LogProcessData, value);
        }

        /// <summary>
        /// If true, don't detour the GetFinalPathNameByHandle API.
        /// </summary>
        public bool IgnoreGetFinalPathNameByHandle
        {
            get => GetFlag(FileAccessManifestFlag.IgnoreGetFinalPathNameByHandle);
            set => SetFlag(FileAccessManifestFlag.IgnoreGetFinalPathNameByHandle, value);
        }

        /// <summary>
        /// If true it enables logging of Detouring status.
        /// </summary>
        public bool LogProcessDetouringStatus
        {
            get => GetFlag(FileAccessManifestFlag.LogProcessDetouringStatus);
            set => SetFlag(FileAccessManifestFlag.LogProcessDetouringStatus, value);
        }

        /// <summary>
        /// If true it enables hard exiting on error with special exit code.
        /// </summary>
        public bool HardExitOnErrorInDetours
        {
            get => GetFlag(FileAccessManifestFlag.HardExitOnErrorInDetours);
            set => SetFlag(FileAccessManifestFlag.HardExitOnErrorInDetours, value);
        }

        /// <summary>
        /// If true it enables logging of Detouring status.
        /// </summary>
        public bool CheckDetoursMessageCount
        {
            get => GetFlag(FileAccessManifestFlag.CheckDetoursMessageCount);
            set => SetFlag(FileAccessManifestFlag.CheckDetoursMessageCount, value);
        }

        /// <summary>
        /// Previously used to provide some specific handling for QuickBuild builds when QuickBuild started to use BuildXL sandbox.
        /// </summary>
        [Obsolete("Deprecated")]
        public bool QBuildIntegrated
        {
            get;
            set;
        }

        /// <summary>
        /// Use large buffer for directory enumeration using NtQueryDirectoryFile or FindFirstFileEx.
        /// </summary>
        /// <remarks>
        /// Due to bug in ProjFs, directory enumerations by NtQueryDirectoryFile and FindFirstFileEx requires a large
        /// buffer for filling in enumeration results; otherwise directory enumerations can be incomplete.
        /// 
        /// BUG: https://microsoft.visualstudio.com/OS/_workitems/edit/38539442
        /// TODO: Deprecate this flag once the bug is resolved.
        /// </remarks>
        public bool UseLargeEnumerationBuffer
        {
            get => GetFlag(FileAccessManifestFlag.UseLargeEnumerationBuffer);
            set => SetFlag(FileAccessManifestFlag.UseLargeEnumerationBuffer, value);
        }

        /// <summary>
        /// When enabled, directory accesses will be explcitily reported by detours.
        /// </summary>
        public bool ExplicitlyReportDirectoryProbes
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.ExplicitlyReportDirectoryProbes);
            set => SetExtraFlag(FileAccessManifestExtraFlag.ExplicitlyReportDirectoryProbes, value);
        }

        /// <summary>
        /// When enabled, FILE_SHARE_DELETE will not be set automatically for CreateFile/NtCreateFile calls in Detours
        /// </summary>
        public bool PreserveFileSharingBehaviour
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.PreserveFileSharingBehaviour);
            set => SetExtraFlag(FileAccessManifestExtraFlag.PreserveFileSharingBehaviour, value);
        }

        /// <summary>
        /// When enabled, the Linux sandbox will use PTrace for binaries that are statically linked
        /// </summary>
        public bool EnableLinuxPTraceSandbox
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.EnableLinuxPTraceSandbox);
            set => SetExtraFlag(FileAccessManifestExtraFlag.EnableLinuxPTraceSandbox, value);
        }

        /// <summary>
        /// When enabled, the Linux sandbox will emit debug messages as access reports
        /// </summary>
        public bool EnableLinuxSandboxLogging
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.EnableLinuxSandboxLogging);
            set => SetExtraFlag(FileAccessManifestExtraFlag.EnableLinuxSandboxLogging, value);
        }

        /// <summary>
        /// When true, always use remote detours injection when launching processes from a 32-bit process.
        /// </summary>
        public bool AlwaysRemoteInjectDetoursFrom32BitProcess
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.AlwaysRemoteInjectDetoursFrom32BitProcess);
            set => SetExtraFlag(FileAccessManifestExtraFlag.AlwaysRemoteInjectDetoursFrom32BitProcess, value);
        }

        /// <summary>
        /// When enabled, the Linux sandbox will use PTrace for all binaries (regardless whether they are statically linked)
        /// </summary>
        /// <remarks>
        /// For testing purposes.
        /// Enabling this option implies enabling <see cref="EnableLinuxPTraceSandbox"/>
        /// </remarks>
        public bool UnconditionallyEnableLinuxPTraceSandbox
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.UnconditionallyEnableLinuxPTraceSandbox);
            set
            {
                SetExtraFlag(FileAccessManifestExtraFlag.UnconditionallyEnableLinuxPTraceSandbox, value);
                if (value)
                {
                    SetExtraFlag(FileAccessManifestExtraFlag.EnableLinuxPTraceSandbox, value);
                }
            }
        }

        /// <summary>
        /// When enabled, DeviceIoControl (case FSCTL_GET_REPARSE_POINT) is detoured 
        /// </summary>
        public bool IgnoreDeviceIoControlGetReparsePoint
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.IgnoreDeviceIoControlGetReparsePoint);
            set => SetExtraFlag(FileAccessManifestExtraFlag.IgnoreDeviceIoControlGetReparsePoint, value);
        }

        /// <summary>
        /// When enabled, monitor CreateProcessAsUser calls in Detours.
        /// </summary>
        /// <remarks>
        /// Only applicable on Windows
        /// </remarks>
        public bool MonitorCreateProcessAsUser
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.MonitorCreateProcessAsUser);
            set => SetExtraFlag(FileAccessManifestExtraFlag.MonitorCreateProcessAsUser, value);
        }

        /// <summary>
        /// When enabled, the Linux sandbox will treat SecurityInodeGetattr operations as a probe.
        /// </summary>
        /// <remarks>
        /// Only applicable on Linux.
        /// Otherwise, security_inode_getattr is treated as a regular file read
        /// </remarks>
        public bool SecurityInodeGetattrIsProbe
        {
            get => GetExtraFlag(FileAccessManifestExtraFlag.SecurityInodeGetAttrIsProbe);
            set => SetExtraFlag(FileAccessManifestExtraFlag.SecurityInodeGetAttrIsProbe, value);
        }

        /// <summary>
        /// A location for a file where Detours to log failure messages.
        /// </summary>
        public string? InternalDetoursErrorNotificationFile { get; set; }

        /// <summary>
        /// The semaphore that keeps count the successful sent messages.
        /// </summary>
        public INamedSemaphore? MessageSentCountSemaphore { get; private set; }

        /// <summary>
        /// The semaphore that keeps count to the sent and received messages.
        /// </summary>
        public INamedSemaphore? MessageCountSemaphore { get; private set; }

        /// <summary>
        /// Directory translator.
        /// </summary>
        public DirectoryTranslator? DirectoryTranslator { get; set; }

        /// <summary>
        /// The pip's unique id.
        /// Right now it is the Pip.SemiStableHash.
        /// </summary>
        public long PipId { get; set; }

        /// <summary>
        /// List of child processes that will break away from the sandbox
        /// </summary>
        public IReadOnlyCollection<BreakawayChildProcess>? ChildProcessesToBreakawayFromSandbox { get; set; }

        /// <summary>
        /// Whether there is any configured child process that can breakaway from the sandbox
        /// </summary>
        public bool ProcessesCanBreakaway => ChildProcessesToBreakawayFromSandbox?.Any() == true;

        /// <summary>
        /// Sets message count semaphore.
        /// </summary>
        public bool SetMessageCountSemaphore(string semaphoreName, out string? errorMessage)
        {
            Contract.Requires(semaphoreName.Length > 0);

            UnsetMessageCountSemaphore();

            string messageCountSemaphoreName = OperatingSystemHelper.IsWindowsOS ? semaphoreName + "_1" : semaphoreName;
            var maybeSemaphore = SemaphoreFactory.CreateNew(messageCountSemaphoreName, 0, int.MaxValue);

            if (!maybeSemaphore.Succeeded)
            {
                errorMessage = maybeSemaphore.Failure?.DescribeIncludingInnerFailures();
                return false;
            }

            MessageCountSemaphore = maybeSemaphore.Result;
            m_messageCountSemaphoreName = messageCountSemaphoreName;

            if (OperatingSystemHelper.IsWindowsOS)
            {
                string messageSentCountSemaphoreName = semaphoreName + "_2";
                var maybeMessageSentSemaphore = SemaphoreFactory.CreateNew(messageSentCountSemaphoreName, 0, int.MaxValue);
                if (!maybeMessageSentSemaphore.Succeeded)
                {
                    errorMessage = maybeSemaphore.Failure?.DescribeIncludingInnerFailures();
                    return false; 
                }

                MessageSentCountSemaphore = maybeMessageSentSemaphore.Result;
                m_messageSentCountSemaphoreName = messageSentCountSemaphoreName;
            }
            errorMessage = null;
            return true;
        }

        /// <summary>
        /// Unset message count semaphore.
        /// </summary>
        public void UnsetMessageCountSemaphore()
        {
            if (MessageCountSemaphore is not null)
            {
                Contract.Assert(m_messageCountSemaphoreName is not null);
                MessageCountSemaphore.Dispose();
                MessageCountSemaphore = null;
                m_messageCountSemaphoreName = null;
            }

            if (MessageSentCountSemaphore is not null)
            {
                Contract.Assert(m_messageSentCountSemaphoreName is not null);
                MessageSentCountSemaphore.Dispose();
                MessageSentCountSemaphore = null;
                m_messageSentCountSemaphoreName = null;
            }
        }

        /// <summary>
        /// Optional child substitute shim execution information.
        /// </summary>
        /// <remarks>
        /// Internal since this is set as a side effect of initializing a FileAccessManifest
        /// in <see cref="SandboxedProcessInfo"/>.
        /// </remarks>
        public SubstituteProcessExecutionInfo? SubstituteProcessExecutionInfo { get; set; }

        /// <nodoc/>
        public PathTable PathTable { get; }

        /// <summary>
        /// Adds a policy to an entire scope
        /// </summary>
        public void AddScope(AbsolutePath path, FileAccessPolicy mask, FileAccessPolicy values)
        {
            Contract.Requires(!IsManifestTreeBlockSealed);

            Builder.AddScope(path, new FileAccessScope(mask, values));
        }

        /// <summary>
        /// Adds a policy to an individual path (without implying any policy to the scope the path may define)
        /// </summary>
        public void AddPath(AbsolutePath path, FileAccessPolicy mask, FileAccessPolicy values, Usn? expectedUsn = null)
        {
            Contract.Requires(!IsManifestTreeBlockSealed);
            Contract.Requires(path != AbsolutePath.Invalid);

            Builder.AddPath(path, new FileAccessScope(mask, values), expectedUsn ?? ReportedFileAccess.NoUsn);
        }

        /// <summary>
        /// Adds the same policy to multiple individual paths.
        /// </summary>
        /// <remarks>
        /// This is more efficient than repeated <see cref="AddPath"/> calls for paths with common ancestors because
        /// parent nodes located or created by this operation are reused for subsequent paths.
        /// </remarks>
        public void AddPaths(IReadOnlyList<AbsolutePath> paths, FileAccessPolicy mask, FileAccessPolicy values)
        {
            Contract.Requires(!IsManifestTreeBlockSealed);
            Contract.RequiresNotNull(paths);

            if (paths.Count == 0)
            {
                return;
            }

            Builder.AddPaths(paths, new FileAccessScope(mask, values));
        }

        private CompactManifestBuilder Builder => m_compactBuilder ??= new CompactManifestBuilder(this);

        /// <summary> 
        /// Looking up a policy for a path is not allowed before this property becomes true
        /// (which happens once the FAM is serialized)
        /// </summary>
        public bool IsFinalized { get; private set; }

        /// <summary>
        /// Finds the manifest path (the 'closest' configured path policy) for a given path. 
        /// </summary>
        /// <remarks>
        /// When no manifest path is found, the returned manifest path is <see cref="AbsolutePath.Invalid"/>. 
        /// The node policy is always set (and will contain the policy of the root node if no explicit 
        /// manifest path is found)
        /// 
        /// Supply a query from this manifest's <see cref="PathTable"/>. After deserialization, matching uses
        /// normalized fragments because the returned manifest path ID belongs to the original path table.
        /// </remarks>
        public bool TryFindManifestPathFor(AbsolutePath path, out AbsolutePath manifestPath, out FileAccessPolicy nodePolicy)
        {
            Contract.Requires(path.IsValid);

            byte[]? sealedTree = Volatile.Read(ref m_sealedManifestTreeBlock);
            if (sealedTree is not null)
            {
                ReadOnlySpan<byte> tree = sealedTree.AsSpan(m_sealedManifestTreeOffset);
                int sealedPathLookupCount = Interlocked.Increment(ref m_sealedPathLookupCount);
                RecordSealedPathLookupMilestone(sealedPathLookupCount);

                int[]? sealedPathIndex = Volatile.Read(ref m_sealedPathIndex);
                if (sealedPathIndex is not null)
                {
                    return TryFindManifestPathForSealedTree(tree, sealedPathIndex, path, out manifestPath, out nodePolicy);
                }

                bool indexCreationWasInProgress =
                    Volatile.Read(ref m_sealedPathIndexCreationState) == SealedPathIndexCreationInProgress;
                if (m_sealedTreePathIdsMatchPathTable && sealedPathLookupCount >= SealedPathIndexPromotionLookupThreshold)
                {
                    TryCreateSealedPathIndex(tree);
                    sealedPathIndex = Volatile.Read(ref m_sealedPathIndex);
                    if (sealedPathIndex is not null)
                    {
                        return TryFindManifestPathForSealedTree(tree, sealedPathIndex, path, out manifestPath, out nodePolicy);
                    }

                    if (indexCreationWasInProgress
                        || Volatile.Read(ref m_sealedPathIndexCreationState) == SealedPathIndexCreationInProgress)
                    {
                        SandboxedProcessFactory.Counters.IncrementCounter(
                            SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexFallbackDuringConstructionCount);
                    }
                }

                SandboxedProcessFactory.Counters.IncrementCounter(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexFallbackLookupCount);
                return TryFindManifestPathForSealedTreeByFragment(tree, path, out manifestPath, out nodePolicy);
            }

            Contract.Assert(IsFinalized);
            if (m_compactBuilder is null)
            {
                manifestPath = AbsolutePath.Invalid;
                nodePolicy = FileAccessPolicy.Deny;
                return false;
            }

            return m_compactBuilder.TryFindManifestPathFor(path, out manifestPath, out nodePolicy);
        }

        private bool TryFindManifestPathForSealedTree(
            ReadOnlySpan<byte> tree,
            int[] pathIndex,
            AbsolutePath path,
            out AbsolutePath manifestPath,
            out FileAccessPolicy nodePolicy)
        {
            for (AbsolutePath current = path; current.IsValid; current = current.GetParent(PathTable))
            {
                int nodeOffset = FindSealedNode(pathIndex, tree, current);
                if (nodeOffset >= 0)
                {
                    ReadSealedNode(tree, nodeOffset, out nodePolicy, out manifestPath, out _, out _);
                    Contract.Assert(manifestPath.IsValid);
                    return true;
                }
            }

            ReadSealedNode(tree, 0, out nodePolicy, out _, out _, out _);
            manifestPath = AbsolutePath.Invalid;
            return false;
        }

        private bool TryFindManifestPathForSealedTreeByFragment(
            ReadOnlySpan<byte> tree,
            AbsolutePath path,
            out AbsolutePath manifestPath,
            out FileAccessPolicy nodePolicy)
        {
            int nodeOffset = 0;
            ReadSealedNode(tree, nodeOffset, out nodePolicy, out manifestPath, out uint bucketCount, out int bucketsOffset);

            int pathComponentCount = 0;
#if NETCOREAPP
            int maximumFragmentLength = 0;
#endif
            for (AbsolutePath current = path; current.IsValid; current = current.GetParent(PathTable))
            {
                pathComponentCount++;
#if NETCOREAPP
                maximumFragmentLength = Math.Max(
                    maximumFragmentLength,
                    PathTable.StringTable.GetLength(current.GetName(PathTable).StringId));
#endif
            }

            const int maximumStackBufferSize = 1024;
#if NETCOREAPP
            AbsolutePath[]? rentedPathBuffer = null;
            byte[]? rentedBuffer = null;
            char[]? rentedCharBuffer = null;
            int maximumNormalizedFragmentLength = checked((maximumFragmentLength * 4) + 2);

            try
            {
                Span<byte> normalizationBuffer = maximumNormalizedFragmentLength <= maximumStackBufferSize
                    ? stackalloc byte[maximumNormalizedFragmentLength]
                    : (rentedBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(maximumNormalizedFragmentLength));
                Span<char> fragmentBuffer = maximumFragmentLength + 1 <= maximumStackBufferSize
                    ? stackalloc char[maximumFragmentLength + 1]
                    : (rentedCharBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(maximumFragmentLength + 1));
#endif
                Span<AbsolutePath> pathComponents = pathComponentCount <= maximumStackBufferSize
                    ? stackalloc AbsolutePath[pathComponentCount]
#if NETCOREAPP
                    : (rentedPathBuffer = System.Buffers.ArrayPool<AbsolutePath>.Shared.Rent(pathComponentCount));
#else
                    : new AbsolutePath[pathComponentCount];
#endif

                int pathComponentIndex = pathComponentCount;
                for (AbsolutePath current = path; current.IsValid; current = current.GetParent(PathTable))
                {
                    pathComponents[--pathComponentIndex] = current;
                }

                for (int i = 0; i < pathComponentCount && bucketCount != 0; i++)
                {
                    AbsolutePath current = pathComponents[i];
                    StringId fragment = current.GetName(PathTable).StringId;
#if NETCOREAPP
                    BinaryStringSegment source = PathTable.StringTable.GetBinaryString(fragment);
                    StringTable.CopyString(source, fragmentBuffer);
                    int fragmentLength = source.Length;
                    fragmentBuffer[fragmentLength] = '\0';
                    int normalizedLength = ProcessUtilities.GetNormalizedPathByteCount(fragmentBuffer, fragmentLength);
                    Span<byte> normalizedFragment = normalizationBuffer.Slice(0, normalizedLength);
                    int normalizedHash = ProcessUtilities.NormalizeAndHashPath(
                        fragmentBuffer,
                        fragmentLength,
                        normalizedFragment);
#else
                    int normalizedHash = ProcessUtilities.NormalizeAndHashPath(PathTable.StringTable.GetString(fragment), out byte[] normalizedFragment);
#endif
                    if (!TryFindSealedChild(tree, nodeOffset, bucketsOffset, bucketCount, normalizedHash, normalizedFragment, out int childOffset))
                    {
                        break;
                    }

                    nodeOffset = childOffset;
                    ReadSealedNode(tree, nodeOffset, out nodePolicy, out manifestPath, out bucketCount, out bucketsOffset);
                }
#if NETCOREAPP
            }
            finally
            {
                if (rentedBuffer is not null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rentedBuffer);
                }

                if (rentedCharBuffer is not null)
                {
                    System.Buffers.ArrayPool<char>.Shared.Return(rentedCharBuffer);
                }
                if (rentedPathBuffer is not null)
                {
                    System.Buffers.ArrayPool<AbsolutePath>.Shared.Return(rentedPathBuffer);
                }
            }
#endif

            if (!manifestPath.IsValid)
            {
                manifestPath = AbsolutePath.Invalid;
                return false;
            }
            return true;
        }

        private static int FindSealedNode(int[] pathIndex, ReadOnlySpan<byte> tree, AbsolutePath path)
        {
            int pathId = path.Value.Value;
            int bucket = GetSealedPathIndexBucket(pathId, pathIndex.Length);

            for (int probe = 0; probe < pathIndex.Length; probe++)
            {
                int nodeOffset = pathIndex[bucket];
                if (nodeOffset == 0)
                {
                    return -1;
                }

                if (ReadSealedNodePathId(tree, nodeOffset) == pathId)
                {
                    return nodeOffset;
                }

                bucket++;
                if (bucket == pathIndex.Length)
                {
                    bucket = 0;
                }
            }

            return -1;
        }

        private static int GetSealedPathIndexBucket(int pathId, int bucketCount)
        {
            uint hash = unchecked((uint)pathId * 2654435761U);
            return (int)(hash % (uint)bucketCount);
        }

        private static int ReadSealedNodePathId(ReadOnlySpan<byte> tree, int nodeOffset)
        {
            int pathIdOffset = nodeOffset;
#if DEBUG
            Contract.Assert(BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(pathIdOffset)) == 0xF00DCAFE);
            pathIdOffset += sizeof(uint);
#endif
            pathIdOffset += 3 * sizeof(uint);
            return BinaryPrimitives.ReadInt32LittleEndian(tree.Slice(pathIdOffset));
        }

        private static bool TryFindSealedChild(
            ReadOnlySpan<byte> tree,
            int parentOffset,
            int bucketsOffset,
            uint bucketCount,
            int normalizedHash,
            ReadOnlySpan<byte> normalizedFragment,
            out int childOffset)
        {
            // CODESYNC: DataTypes.h and PolicySearch.cpp::ManifestRecord::FindChild.
            uint index = unchecked((uint)normalizedHash) % bucketCount;
            uint childEntry = BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(checked(bucketsOffset + ((int)index * sizeof(uint)))));
            if (childEntry == 0)
            {
                childOffset = 0;
                return false;
            }

            childOffset = checked(parentOffset + (int)(childEntry & ~(uint)FileAccessBucketOffsetFlag.ChainMask));
            if (SealedNodeFragmentMatches(
                tree,
                childOffset,
                normalizedHash,
                normalizedFragment))
            {
                return true;
            }

            if ((childEntry & (uint)FileAccessBucketOffsetFlag.ChainStart) == 0)
            {
                childOffset = 0;
                return false;
            }

            do
            {
                index = (index + 1) % bucketCount;
                childEntry = BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(checked(bucketsOffset + ((int)index * sizeof(uint)))));
                Contract.Assert(childEntry != 0);
                childOffset = checked(parentOffset + (int)(childEntry & ~(uint)FileAccessBucketOffsetFlag.ChainMask));
                if (SealedNodeFragmentMatches(
                    tree,
                    childOffset,
                    normalizedHash,
                    normalizedFragment))
                {
                    return true;
                }
            }
            while ((childEntry & (uint)FileAccessBucketOffsetFlag.ChainContinuation) != 0);

            childOffset = 0;
            return false;
        }

        private static bool SealedNodeFragmentMatches(
            ReadOnlySpan<byte> tree,
            int nodeOffset,
            int normalizedHash,
            ReadOnlySpan<byte> normalizedFragment)
        {
            int offset = nodeOffset;
#if DEBUG
            offset += sizeof(uint);
#endif
            int hashCode = BinaryPrimitives.ReadInt32LittleEndian(tree.Slice(offset));
            if (hashCode != normalizedHash)
            {
                return false;
            }

            offset += (4 * sizeof(uint)) + sizeof(ulong);
            uint bucketCount = BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(offset));
            offset += sizeof(uint) + checked((int)bucketCount * sizeof(uint));

            if (offset + normalizedFragment.Length > tree.Length)
            {
                return false;
            }
            return tree.Slice(offset, normalizedFragment.Length).SequenceEqual(normalizedFragment);
        }

        private static void ReadSealedNode(
            ReadOnlySpan<byte> tree,
            int nodeOffset,
            out FileAccessPolicy nodePolicy,
            out AbsolutePath path,
            out uint bucketCount,
            out int bucketsOffset)
        {
            int offset = nodeOffset;
#if DEBUG
            Contract.Assert(BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(offset)) == 0xF00DCAFE);
            offset += sizeof(uint);
#endif
            offset += 2 * sizeof(uint); // Hash and cone policy.
            nodePolicy = (FileAccessPolicy)BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(offset));
            offset += sizeof(uint);
            path = new AbsolutePath(BinaryPrimitives.ReadInt32LittleEndian(tree.Slice(offset)));
            offset += sizeof(uint) + sizeof(ulong);
            bucketCount = BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(offset));
            bucketsOffset = offset + sizeof(uint);
        }

        // See unmanaged decoder at DetoursHelpers.cpp :: CreateStringFromWriteChars()
        private static void WriteChars(BinaryWriter writer, string? str)
        {
            var strLen = (uint)(string.IsNullOrEmpty(str) ? 0 : str!.Length);
            writer.Write(strLen);
            for (var i = 0; i < strLen; i++)
            {
                writer.Write(str![i]);
            }
        }

        private void WritePath(BinaryWriter writer, AbsolutePath path) => WriteChars(writer, path.IsValid ? path.ToString(PathTable) : null);

        private void WritePathAtom(BinaryWriter writer, PathAtom pathAtom) => WriteChars(writer, pathAtom.IsValid ? pathAtom.ToString(PathTable.StringTable) : null);

        private static string? ReadChars(BinaryReader reader)
        {
            uint length = reader.ReadUInt32();
            if (length == 0)
            {
                // TODO: Make ReadChars and WriteChars symmetric.
                // Note that there's asymmetry between WriteChars and ReadChars.
                // WriteChars has existed for long time and is used to serialize string to Detours.
                // ReadChars is introduced as a way to reuse WriteChars when BuildXL has to serialize/deserialize
                // manifest to files. We can make WriteChars and ReadChars symmetric, as well as, optimize the encoding.
                // However, such changes entails changing Detours code.
                return null;
            }

            char[] chars = new char[length];

            for (int i = 0; i < chars.Length; ++i)
            {
                chars[i] = reader.ReadChar();
            }

            return new string(chars);
        }

        private static void WriteInjectionTimeoutBlock(BinaryWriter writer, uint timeoutInMins)
        {
            writer.Write(timeoutInMins);
        }

        private static class CheckedCode
        {
            // CODESYNC: DataTypes.h.
            public const uint TranslationPathString         = 0xABCDEF02;
            public const uint ErrorDumpLocation             = 0xABCDEF03;
            public const uint SubstituteProcessShim         = 0xABCDEF04;
            public const uint ChildProcessesBreakAwayString = 0xABCDEF05;
            public const uint Flags                         = 0xF1A6B10C;
            public const uint PipId                         = 0xF1A6B10E;
            public const uint DebugOn                       = 0xDB600001;
            public const uint DebugOff                      = 0xDB600000;
            public const uint ExtraFlags                    = 0xF1A6B10D;
            public const uint ReportBlock                   = 0xFEEDF00D; // feed food.
            public const uint DllBlock                      = 0xD11B10CC;

            public static void EnsureRead(BinaryReader reader, uint checkCode)
            {
                uint code = reader.ReadUInt32();
                Contract.Assert(code == checkCode);
            }
        }

        [SuppressMessage("Microsoft.Globalization", "CA1308:NormalizeStringsToUppercase", Justification = "Architecture strings are USASCII")]
        private static void WriteErrorDumpLocation(BinaryWriter writer, string? internalDetoursErrorNotificationFile)
        {
#if DEBUG
            writer.Write(CheckedCode.ErrorDumpLocation);
#endif
            WriteChars(writer, internalDetoursErrorNotificationFile);
        }

        private static string? ReadErrorDumpLocation(BinaryReader reader)
        {
#if DEBUG
            CheckedCode.EnsureRead(reader, CheckedCode.ErrorDumpLocation);
#endif
            return ReadChars(reader);
        }

        [SuppressMessage("Microsoft.Globalization", "CA1308:NormalizeStringsToUppercase", Justification = "Architecture strings are USASCII")]
        private static void WriteTranslationPathStrings(BinaryWriter writer, DirectoryTranslator? translatePaths)
        {
#if DEBUG
            writer.Write(CheckedCode.TranslationPathString);
#endif

            // Write the number of translation paths.
            uint translatePathLen = (uint)(translatePaths?.Count ?? 0);
            writer.Write(translatePathLen);

            if (translatePathLen > 0)
            {
                foreach (DirectoryTranslator.Translation translation in translatePaths!.Translations)
                {
                    WriteChars(writer, translation.SourcePath);
                    WriteChars(writer, translation.TargetPath);
                }
            }
        }

        private static DirectoryTranslator? ReadTranslationPathStrings(BinaryReader reader)
        {
#if DEBUG
            CheckedCode.EnsureRead(reader, CheckedCode.TranslationPathString);
#endif

            uint length = reader.ReadUInt32();
            if (length == 0)
            {
                return null;
            }

            var directoryTranslator = new DirectoryTranslator();

            for (int i = 0; i < length; ++i)
            {
                string? source = ReadChars(reader);
                string? target = ReadChars(reader);
                directoryTranslator.AddTranslation(source, target);
            }

            directoryTranslator.Seal();

            return directoryTranslator;
        }

        // CODESYNC: FileAccessManifestParser.cpp :: init
        // CODESYNC: Public/Src/Sandbox/Common/FileAccessManifest.cc FileAccessManifest::ParseFileAccessManifest
        private static void WriteChildProcessesToBreakAwayFromSandbox(
            BinaryWriter writer,
            IReadOnlyCollection<BreakawayChildProcess>? breakawayChildProcesses)
        {
#if DEBUG
            writer.Write(CheckedCode.ChildProcessesBreakAwayString);
#endif

            // Write the number of breakaway child processes.
            uint numBreakawayChildProcesses = (uint)(breakawayChildProcesses?.Count ?? 0);
            writer.Write(numBreakawayChildProcesses);

            if (numBreakawayChildProcesses > 0)
            {
                foreach (BreakawayChildProcess breakawayChildProcess in breakawayChildProcesses!)
                {
                    (string processName, string? requiredCommandLineArgsSubstring, bool commandLineArgsSubstringContainmentIgnoreCase) = breakawayChildProcess;
                    WriteChars(writer, processName);
                    WriteChars(writer, requiredCommandLineArgsSubstring);
                    writer.Write(commandLineArgsSubstringContainmentIgnoreCase);
                }
            }
        }

        private static IReadOnlyCollection<BreakawayChildProcess>? ReadChildProcessesToBreakAwayFromSandbox(BinaryReader reader)
        {
#if DEBUG
            CheckedCode.EnsureRead(reader, CheckedCode.ChildProcessesBreakAwayString);
#endif

            uint numBreakawayChildProcesses = reader.ReadUInt32();
            if (numBreakawayChildProcesses == 0)
            {
                return null;
            }

            var breakawayChildProcesses = new HashSet<BreakawayChildProcess>((int)numBreakawayChildProcesses);
            for (int i = 0; i < numBreakawayChildProcesses; ++i)
            {
                breakawayChildProcesses.Add(new BreakawayChildProcess(ReadChars(reader)!, ReadChars(reader), reader.ReadBoolean()));
            }

            return breakawayChildProcesses;
        }

        [SuppressMessage("Microsoft.Naming", "CA2204:LiteralsShouldBeSpelledCorrectly")]
        private static void WriteDebugFlagBlock(BinaryWriter writer, ref bool debugFlagsMatch)
        {
            debugFlagsMatch = true;
#if DEBUG
            // "debug 1 (on)"
            writer.Write(CheckedCode.DebugOn);
            if (!ProcessUtilities.IsNativeInDebugConfiguration())
            {
                debugFlagsMatch = false;
            }
#else
            // "debug 0 (off)"
            writer.Write(CheckedCode.DebugOff);
            if (ProcessUtilities.IsNativeInDebugConfiguration())
            {
                debugFlagsMatch = false;
            }
#endif
        }

        private static void WriteFlagsBlock(BinaryWriter writer, FileAccessManifestFlag flags)
        {
#if DEBUG
            writer.Write(CheckedCode.Flags);
#endif

            writer.Write((uint)flags);
        }

        private static FileAccessManifestFlag ReadFlagsBlock(BinaryReader reader)
        {
#if DEBUG
            CheckedCode.EnsureRead(reader, CheckedCode.Flags);
#endif

            return (FileAccessManifestFlag)reader.ReadUInt32();
        }

        // Allow for future expansions with 64 more flags (in case they become needed))
        private static void WriteExtraFlagsBlock(BinaryWriter writer, FileAccessManifestExtraFlag extraFlags)
        {
#if DEBUG
            writer.Write(CheckedCode.ExtraFlags);
#endif
            writer.Write((uint)extraFlags);
        }

        private static FileAccessManifestExtraFlag ReadExtraFlagsBlock(BinaryReader reader)
        {
#if DEBUG
            CheckedCode.EnsureRead(reader, CheckedCode.ExtraFlags);
#endif

            return (FileAccessManifestExtraFlag)reader.ReadUInt32();
        }


        private static void WritePipId(BinaryWriter writer, long pipId)
        {
#if DEBUG
            writer.Write(CheckedCode.PipId);
            writer.Write(0); // Padding. Needed to keep the data properly aligned for the C/C++ compiler.
#endif
            // The PipId is needed for reporting purposes on non Windows OSs. Write it here.
            writer.Write(pipId);
        }

        private static long ReadPipId(BinaryReader reader)
        {
#if DEBUG
            CheckedCode.EnsureRead(reader, CheckedCode.PipId);

            int zero = reader.ReadInt32();
            Contract.Assert(0 == zero);
#endif
            return reader.ReadInt64();
        }

        private static void WriteReportBlock(BinaryWriter writer, FileAccessSetup setup)
        {
#if DEBUG
            writer.Write(CheckedCode.ReportBlock);
#endif
            // since the number of bytes in this block is always going to be even, use the bottom bit
            // to indicate whether it is a handle number (1) or a path (0)
            if (!string.IsNullOrEmpty(setup.ReportPath))
            {
                if (setup.ReportPath[0] == '#')
                {
                    uint size = sizeof(int); // there will be a 4 byte handle value following

                    string handleString = setup.ReportPath.Substring(1);

                    int handleValue32bit;
                    bool parseSuccess = int.TryParse(handleString, NumberStyles.Integer, CultureInfo.InvariantCulture, out handleValue32bit);
                    if (!parseSuccess)
                    {
                        throw Contract.AssertFailure(
                            "Win64 file handles are supposed to be signed 32-bit integers; if they were not, we'd have a problem monitoring 32-bit processes from 64-bit.");
                    }

                    size |= 0x01; // set bottom bit to indicate that the value is an integer

                    writer.Write(size);
                    writer.Write(handleValue32bit);
                }
                else
                {
                    var encoding = OperatingSystemHelper.IsUnixOS ? Encoding.UTF8 : Encoding.Unicode;
                    var report = new PaddedByteString(encoding, setup.ReportPath);
                    var length = report.Length;
                    Contract.Assume(length >= 0);
                    Contract.Assume((length & 0x01) == 0);
                    writer.Write((uint)length);
                    report.Serialize(writer);
                }
            }
            else
            {
                // if there was no report line, we still have the report block, so write 0 for the size
                writer.Write(0U);
            }
        }

        private static void WriteDllBlock(BinaryWriter writer, FileAccessSetup setup)
        {
#if DEBUG
            writer.Write(CheckedCode.DllBlock);
#endif

            // CODESYNC: This order must match ManifestDllBlock::Dll*Index in Public/Src/Sandbox/Windows/DetoursServices/DataTypes.h.
            // $Note(bxl-team): These dll strings MUST be ASCII because IMAGE_EXPORT_DIRECTORY used by Detours only supports ASCII.
            PaddedByteString[] dlls =
            {
                new PaddedByteString(Encoding.ASCII, setup.DllNameX86),
                new PaddedByteString(Encoding.ASCII, setup.DllNameX64),
                new PaddedByteString(Encoding.ASCII, setup.DllNameArm64),
            };

            uint totalSize = 0;
            foreach (PaddedByteString dll in dlls)
            {
                totalSize = checked(totalSize + (uint)dll.Length);
            }

            writer.Write(totalSize);
            uint dllCount = (uint)dlls.Length;
            writer.Write(dllCount);

            uint offset = 0;
            foreach (PaddedByteString dll in dlls)
            {
                writer.Write(offset);
                offset = checked(offset + (uint)dll.Length);
            }

            foreach (PaddedByteString dll in dlls)
            {
                dll.Serialize(writer);
            }
        }

        private void WriteSubstituteProcessShimBlock(BinaryWriter writer)
        {
#if DEBUG
            writer.Write(CheckedCode.SubstituteProcessShim);
#endif

            if (SubstituteProcessExecutionInfo is null)
            {
                writer.Write(0U);  // ShimAllProcesses false value.

                // Emit a zero-length substituteProcessExecShimPath when substitution is turned off.
                WriteChars(writer, null);
                return;
            }

            writer.Write(SubstituteProcessExecutionInfo.ShimAllProcesses ? 1U : 0U);
            WritePath(writer, SubstituteProcessExecutionInfo.SubstituteProcessExecutionShimPath);
            WritePath(writer, SubstituteProcessExecutionInfo.SubstituteProcessExecutionPluginDll32Path);
            WritePath(writer, SubstituteProcessExecutionInfo.SubstituteProcessExecutionPluginDll64Path);

            writer.Write((uint)SubstituteProcessExecutionInfo.ShimProcessMatches.Count);

            if (SubstituteProcessExecutionInfo.ShimProcessMatches.Count > 0)
            {
                foreach (ShimProcessMatch match in SubstituteProcessExecutionInfo.ShimProcessMatches)
                {
                    WritePathAtom(writer, match.ProcessName);
                    WritePathAtom(writer, match.ArgumentMatch);
                }
            }
        }

        private void WriteManifestTreeBlock(BinaryWriter writer)
        {
            byte[]? sealedTree = Volatile.Read(ref m_sealedManifestTreeBlock);
            Contract.Assert(sealedTree is not null);
            writer.Write(sealedTree, m_sealedManifestTreeOffset, sealedTree.Length - m_sealedManifestTreeOffset);
        }

        /// <summary>
        /// Creates, as an Unicode encoded byte array, an expanded textual representation of the manifest, as consumed by the
        /// native detour implementation
        /// </summary>
        /// <remarks>
        /// Keep the stream leased until the payload is consumed. The returned bytes may share the manifest's owned
        /// tree buffer and must not be modified.
        /// </remarks>
        [SuppressMessage("Microsoft.Usage", "CA2202:Do not dispose objects multiple times")]
        public ArraySegment<byte> GetPayloadBytes(LoggingContext loggingContext, FileAccessSetup setup, MemoryStream stream, uint timeoutMins, ref bool debugFlagsMatch)
        {
            stream.Position = 0;
            using (var writer = new BinaryWriter(stream, Encoding.Unicode, true))
            {
                WriteDebugFlagBlock(writer, ref debugFlagsMatch);
                if (!debugFlagsMatch)
                {
#if DEBUG
                    Tracing.Logger.Log.PipInvalidDetoursDebugFlag1(loggingContext);
#else
                    Tracing.Logger.Log.PipInvalidDetoursDebugFlag2(loggingContext);
#endif
                }
                WriteInjectionTimeoutBlock(writer, timeoutMins);
                WriteChildProcessesToBreakAwayFromSandbox(writer, ChildProcessesToBreakawayFromSandbox);
                WriteTranslationPathStrings(writer, DirectoryTranslator);
                WriteErrorDumpLocation(writer, InternalDetoursErrorNotificationFile);
                WriteFlagsBlock(writer, m_fileAccessManifestFlag);
                WriteExtraFlagsBlock(writer, m_fileAccessManifestExtraFlag);
                WritePipId(writer, PipId);
                WriteReportBlock(writer, setup);
                WriteDllBlock(writer, setup);
                WriteSubstituteProcessShimBlock(writer);

                if (!IsManifestTreeBlockSealed)
                {
                    // Serialize directly behind the header in an owned buffer, rather than copying the sealed tree
                    // into the caller's pooled stream. Managed lookups use a bounded view of the tree.
                    SealManifestTree(new ArraySegment<byte>(stream.GetBuffer(), 0, checked((int)stream.Position)));
                    return new ArraySegment<byte>(m_sealedManifestTreeBlock!);
                }

                WriteManifestTreeBlock(writer);

                return new ArraySegment<byte>(stream.GetBuffer(), 0, (int)stream.Position);
            }
        }

        /// <summary>
        /// Materializes the immutable native tree in an owned buffer, optionally following a copied startup header.
        /// Then releases the mutable tree, ancestor cache, and normalized-fragment storage.
        /// </summary>
        /// <remarks>
        /// Node insertion maintains the exact serialized size, avoiding a separate sizing traversal here.
        /// Node-relative offsets exclude the payload header. This transition requires exclusive access.
        /// </remarks>
        private void SealManifestTree(ArraySegment<byte> payloadHeader = default)
        {
            if (Volatile.Read(ref m_sealedManifestTreeBlock) is not null)
            {
                return;
            }

            int serializedSize = m_mutableManifestSerializedSize;
            var sealedManifestTreeBlock = new byte[checked(payloadHeader.Count + serializedSize)];
            if (payloadHeader.Count > 0)
            {
                Array.Copy(payloadHeader.Array!, payloadHeader.Offset, sealedManifestTreeBlock, 0, payloadHeader.Count);
            }

            SerializeMutableTree(sealedManifestTreeBlock.AsSpan(payloadHeader.Count, serializedSize));

            // Process startup completes payload generation before report processing starts, so no managed tree
            // readers can overlap this transition.
            m_sealedPathCount = m_mutableManifestNodeCount - 1;

            m_sealedManifestTreeOffset = payloadHeader.Count;
            Volatile.Write(ref m_sealedManifestTreeBlock, sealedManifestTreeBlock);
            SandboxedProcessFactory.Counters.IncrementCounter(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedCount);
            // Cached slices retain earlier fragment blocks, while the builder retains the current block.
            // Release both owners after copying their contents into the sealed buffer.
            m_normalizedFragments = null;
            m_compactBuilder = null;
        }

        private static void RecordSealedPathLookupMilestone(int lookupCount)
        {
            SandboxedProcessFactory.SandboxedProcessCounters? counter = lookupCount switch
            {
                1 => SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached1Count,
                1 << 10 => SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached1024Count,
                1 << 12 => SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached4096Count,
                1 << 14 => SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached16384Count,
                1 << 16 => SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached65536Count,
                1 << 18 => SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached262144Count,
                _ => null,
            };

            if (counter.HasValue)
            {
                SandboxedProcessFactory.Counters.IncrementCounter(counter.Value);
            }
        }

        private void TryCreateSealedPathIndex(ReadOnlySpan<byte> tree)
        {
            if (!m_sealedTreePathIdsMatchPathTable)
            {
                return;
            }

            if (Interlocked.CompareExchange(
                ref m_sealedPathIndexCreationState,
                SealedPathIndexCreationInProgress,
                SealedPathIndexCreationNotStarted) != SealedPathIndexCreationNotStarted)
            {
                return;
            }

            SandboxedProcessFactory.Counters.IncrementCounter(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexPromotionCount);

            try
            {
                int[]? sealedPathIndex;
                int pathCount = Volatile.Read(ref m_sealedPathCount);
                using (SandboxedProcessFactory.Counters.StartStopwatch(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexConstructionDuration))
                {
                    if (pathCount < 0)
                    {
                        pathCount = CountSealedPaths(tree);
                        Volatile.Write(ref m_sealedPathCount, pathCount);
                    }

                    sealedPathIndex = CreateSealedPathIndex(tree, pathCount);
                }

                if (sealedPathIndex is null)
                {
                    SandboxedProcessFactory.Counters.IncrementCounter(
                        SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexConstructionFailureCount);
                }
                else
                {
                    Volatile.Write(ref m_sealedPathIndex, sealedPathIndex);
                    SandboxedProcessFactory.Counters.IncrementCounter(
                        SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexCreatedCount);
                    SandboxedProcessFactory.Counters.AddToCounter(
                        SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexBytes,
                        checked((long)sealedPathIndex.LongLength * sizeof(int)));
                    SandboxedProcessFactory.Counters.AddToCounter(
                        SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexPathCount,
                        pathCount);
                    SandboxedProcessFactory.Counters.AddToCounter(
                        SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSlotCount,
                        sealedPathIndex.LongLength);
                    SandboxedProcessFactory.Counters.IncrementCounter(GetPathIndexSizeCounter(pathCount));
                }
            }
            finally
            {
                Volatile.Write(ref m_sealedPathIndexCreationState, SealedPathIndexCreationCompleted);
            }
        }

        internal static SandboxedProcessFactory.SandboxedProcessCounters GetPathIndexSizeCounter(int pathCount)
        {
            if (pathCount <= 1 << 14)
            {
                return SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize16384OrLessCount;
            }

            if (pathCount <= 1 << 16)
            {
                return SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize16385To65536Count;
            }

            if (pathCount <= 1 << 18)
            {
                return SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize65537To262144Count;
            }

            return SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSizeGreaterThan262144Count;
        }

        private static int CountSealedPaths(ReadOnlySpan<byte> tree)
        {
            var pendingNodes = new Stack<int>();
            pendingNodes.Push(0);
            int pathCount = 0;

            while (pendingNodes.Count != 0)
            {
                int nodeOffset = pendingNodes.Pop();
                ReadSealedNode(tree, nodeOffset, out _, out AbsolutePath nodePath, out uint childBucketCount, out int childrenOffset);
                if (nodePath.IsValid)
                {
                    pathCount++;
                }

                for (int i = 0; i < childBucketCount; i++)
                {
                    uint childEntry = BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(checked(childrenOffset + (i * sizeof(uint)))));
                    if (childEntry != 0)
                    {
                        pendingNodes.Push(checked(nodeOffset + (int)(childEntry & ~(uint)FileAccessBucketOffsetFlag.ChainMask)));
                    }
                }
            }

            return pathCount;
        }

        private static int[]? CreateSealedPathIndex(ReadOnlySpan<byte> tree, int pathCount)
        {
            Contract.Requires(pathCount >= 0);

            // Keep the index at or below a 70% load factor. Adding numerator - 1 implements ceiling division,
            // so every path has enough room even when pathCount is not a multiple of the numerator.
            int bucketCount = Math.Max(
                1,
                checked((int)(((long)pathCount * ManifestHashTableLoadFactorDenominator + ManifestHashTableLoadFactorNumerator - 1) / ManifestHashTableLoadFactorNumerator)));
            var pathIndex = new int[bucketCount];
            var pendingNodes = new Stack<int>();
            pendingNodes.Push(0);
            int indexedPathCount = 0;

            while (pendingNodes.Count != 0)
            {
                int nodeOffset = pendingNodes.Pop();
                ReadSealedNode(tree, nodeOffset, out _, out AbsolutePath nodePath, out uint childBucketCount, out int childrenOffset);
                Contract.Assert(nodeOffset != 0 || !nodePath.IsValid);

                if (nodePath.IsValid)
                {
                    int bucket = GetSealedPathIndexBucket(nodePath.Value.Value, bucketCount);
                    bool inserted = false;
                    for (int probe = 0; probe < bucketCount; probe++)
                    {
                        if (pathIndex[bucket] == 0)
                        {
                            pathIndex[bucket] = nodeOffset;
                            indexedPathCount++;
                            inserted = true;
                            break;
                        }

                        bucket++;
                        if (bucket == bucketCount)
                        {
                            bucket = 0;
                        }
                    }

                    if (!inserted)
                    {
                        return null;
                    }
                }

                for (int i = 0; i < childBucketCount; i++)
                {
                    uint childEntry = BinaryPrimitives.ReadUInt32LittleEndian(tree.Slice(checked(childrenOffset + (i * sizeof(uint)))));
                    if (childEntry != 0)
                    {
                        pendingNodes.Push(checked(nodeOffset + (int)(childEntry & ~(uint)FileAccessBucketOffsetFlag.ChainMask)));
                    }
                }
            }

            return indexedPathCount == pathCount ? pathIndex : null;
        }

        /// <summary>
        /// Serializes this manifest and freezes its tree into a compact, immutable representation.
        /// </summary>
        public void Serialize(Stream stream)
        {
            SealManifestTree();
            using var writer = new BinaryWriter(stream, Encoding.Unicode, true);
            WriteChildProcessesToBreakAwayFromSandbox(writer, ChildProcessesToBreakawayFromSandbox);
            WriteTranslationPathStrings(writer, DirectoryTranslator);
            WriteErrorDumpLocation(writer, InternalDetoursErrorNotificationFile);
            WriteFlagsBlock(writer, m_fileAccessManifestFlag);
            WriteExtraFlagsBlock(writer, m_fileAccessManifestExtraFlag);
            WritePipId(writer, PipId);
            WriteChars(writer, m_messageCountSemaphoreName);

            if (OperatingSystemHelper.IsWindowsOS)
            {
                WriteChars(writer, m_messageSentCountSemaphoreName);
            }

            // The manifest tree block has to be serialized the last.
            WriteManifestTreeBlock(writer);

        }

        /// <summary>
        /// Deserialize an instance of <see cref="FileAccessManifest"/> from stream.
        /// </summary>
        /// <remarks>
        /// The tree stays in its native format; its path IDs belong to the original path table.
        /// </remarks>
        public static FileAccessManifest Deserialize(Stream stream)
        {
            using var reader = new BinaryReader(stream, Encoding.Unicode, true);
            IReadOnlyCollection<BreakawayChildProcess>? childProcessesToBreakAwayFromSandbox = ReadChildProcessesToBreakAwayFromSandbox(reader);
            DirectoryTranslator? directoryTranslator = ReadTranslationPathStrings(reader);
            string? internalDetoursErrorNotificationFile = ReadErrorDumpLocation(reader);
            FileAccessManifestFlag fileAccessManifestFlag = ReadFlagsBlock(reader);
            FileAccessManifestExtraFlag fileAccessManifestExtraFlag = ReadExtraFlagsBlock(reader);
            long pipId = ReadPipId(reader);
            string? messageCountSemaphoreName = ReadChars(reader);
            string? messageSentCountSemaphoreName = OperatingSystemHelper.IsWindowsOS ? ReadChars(reader) : null;

            byte[] sealedManifestTreeBlock;

            // TODO: Check perf. a) if this is a good buffer size, b) if the buffers should be pooled (now they are just allocated and thrown away)
            using (var ms = new MemoryStream(4096))
            {
                stream.CopyTo(ms);
                sealedManifestTreeBlock = ms.ToArray();
            }

            // The incoming bytes already contain the tree; allocating mutable compact storage would be wasted.
            var manifest = new FileAccessManifest(new PathTable(), directoryTranslator, childProcessesToBreakAwayFromSandbox)
            {
                InternalDetoursErrorNotificationFile = internalDetoursErrorNotificationFile,
                PipId = pipId,
                m_fileAccessManifestFlag = fileAccessManifestFlag,
                m_fileAccessManifestExtraFlag = fileAccessManifestExtraFlag,
                m_sealedManifestTreeBlock = sealedManifestTreeBlock,
                m_messageCountSemaphoreName = messageCountSemaphoreName,
                m_messageSentCountSemaphoreName = messageSentCountSemaphoreName,
            };

            // The serialized tree embeds path ids minted by the path table of the process that serialized it, and the
            // manifest above was given a brand new path table, so those ids cannot be compared against ids from this
            // process. Lookups fall back to matching normalized path fragments instead.
            manifest.m_sealedTreePathIdsMatchPathTable = false;
            SandboxedProcessFactory.Counters.IncrementCounter(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedCount);

            return manifest;
        }

        /// <summary>
        /// Return the raw byte array encoding of the tree-structured FileAccessManifest.
        /// </summary>
        /// <remarks>
        /// This method is only used for testing.
        /// </remarks>
        [SuppressMessage("Microsoft.Usage", "CA2202:Do not dispose objects multiple times")]
        public byte[] GetManifestTreeBytes()
        {
            if (IsManifestTreeBlockSealed)
            {
                Contract.Assert(m_sealedManifestTreeBlock is not null);
                return m_sealedManifestTreeOffset == 0
                    ? m_sealedManifestTreeBlock
                    : m_sealedManifestTreeBlock.AsSpan(m_sealedManifestTreeOffset).ToArray();
            }

            var bytes = new byte[m_mutableManifestSerializedSize];
            SerializeMutableTree(bytes);
            return bytes;
        }

        private void SerializeMutableTree(Span<byte> destination)
        {
            CompactManifestBuilder.Serialize(m_compactBuilder, destination);
            IsFinalized = true;
        }

        /// <summary>
        /// Returns the fragment in the encoding and case normalization expected by the native sandbox.
        /// </summary>
        private NormalizedPathString GetNormalizedFragment(StringId fragment)
        {
            var normalizedFragments = m_normalizedFragments ??= new();

            if (!normalizedFragments.TryGetValue(fragment, out var normalizedFragment))
            {
#if NETCOREAPP
                normalizedFragment = new NormalizedPathString(PathTable.StringTable, fragment, Builder);
#else
                // The framework native API returns an owned byte array; repacking would just copy it.
                normalizedFragment = new NormalizedPathString(PathTable.StringTable.GetString(fragment));
#endif
                normalizedFragments.Add(fragment, normalizedFragment);
            }

            return normalizedFragment;
        }

        internal int NormalizedFragmentCount => Volatile.Read(ref m_normalizedFragments)?.Count ?? 0;

        internal bool IsNormalizedFragmentCacheAllocated => Volatile.Read(ref m_normalizedFragments) is not null;

        internal int MutableManifestNodeCount => m_mutableManifestNodeCount;

        internal int MutableManifestSerializedSize => m_mutableManifestSerializedSize;

        internal bool IsSealedPathIndexAllocated => Volatile.Read(ref m_sealedPathIndex) is not null;

        // Account for both the new leaf and growth of its parent's bucket table.
        private void RecordNodeCreated(StringId fragment, uint previousParentBucketCount, uint currentParentBucketCount)
        {
            Contract.Assert(currentParentBucketCount >= previousParentBucketCount);

            m_mutableManifestNodeCount = checked(m_mutableManifestNodeCount + 1);
            int childSize = GetSerializedNodeSize(GetNormalizedFragment(fragment));
            int parentBucketGrowth = checked((int)(currentParentBucketCount - previousParentBucketCount) * sizeof(uint));
            m_mutableManifestSerializedSize = checked(m_mutableManifestSerializedSize + childSize + parentBucketGrowth);
        }

        private static int GetSerializedNodeSize(NormalizedPathString fragment)
        {
            // Header (hash, policies, path ID, USN, bucket count) followed by the four-byte-aligned fragment.
            // The parent's child buckets are accounted for separately in RecordNodeCreated.
            return checked(
#if DEBUG
                sizeof(uint) +
#endif
                5 * sizeof(uint) + sizeof(ulong) + (fragment.IsValid ? (fragment.Length + 3) & ~3 : sizeof(uint)));
        }

        internal int SealedPathLookupCount => Volatile.Read(ref m_sealedPathLookupCount);

        internal void CreateSealedPathIndexForTesting()
        {
            byte[]? sealedTree = Volatile.Read(ref m_sealedManifestTreeBlock);
            Contract.Assert(sealedTree is not null);
            TryCreateSealedPathIndex(sealedTree.AsSpan(m_sealedManifestTreeOffset));
        }

        internal bool TryFindManifestPathForSealedTreeByFragmentForTesting(
            AbsolutePath path,
            out AbsolutePath manifestPath,
            out FileAccessPolicy nodePolicy)
        {
            byte[]? sealedTree = Volatile.Read(ref m_sealedManifestTreeBlock);
            Contract.Assert(sealedTree is not null);
            return TryFindManifestPathForSealedTreeByFragment(sealedTree.AsSpan(m_sealedManifestTreeOffset), path, out manifestPath, out nodePolicy);
        }

        internal bool TryFindManifestPathForSealedTreeByIndexForTesting(
            AbsolutePath path,
            out AbsolutePath manifestPath,
            out FileAccessPolicy nodePolicy)
        {
            byte[]? sealedTree = Volatile.Read(ref m_sealedManifestTreeBlock);
            int[]? sealedPathIndex = Volatile.Read(ref m_sealedPathIndex);
            Contract.Assert(sealedTree is not null);
            Contract.Assert(sealedPathIndex is not null);
            return TryFindManifestPathForSealedTree(sealedTree.AsSpan(m_sealedManifestTreeOffset), sealedPathIndex, path, out manifestPath, out nodePolicy);
        }

        // CODESYNC: DataTypes.h
        [Flags]
        internal enum FileAccessManifestFlag
        {
            None = 0,
            BreakOnAccessDenied = 0x1,
            FailUnexpectedFileAccesses = 0x2,
            DiagnosticMessagesEnabled = 0x4,
            ReportFileAccesses = 0x8,
            ReportUnexpectedFileAccesses = 0x10,
            MonitorNtCreateFile = 0x20,
            MonitorChildProcesses = 0x40,
            IgnoreCodeCoverage = 0x80,
            ReportProcessArgs = 0x100,
            ForceReadOnlyForRequestedReadWrite = 0x200,
            IgnoreReparsePoints = 0x400,
            NormalizeReadTimestamps = 0x800,
            IgnoreZwRenameFileInformation = 0x1000,
            IgnoreSetFileInformationByHandle = 0x2000,
            UseLargeNtClosePreallocatedList = 0x4000,
            UseExtraThreadToDrainNtClose = 0x8000,
            DisableDetours = 0x10000,
            LogProcessData = 0x20000,
            IgnoreGetFinalPathNameByHandle = 0x40000,
            LogProcessDetouringStatus = 0x80000,
            HardExitOnErrorInDetours = 0x100000,
            CheckDetoursMessageCount = 0x200000,
            IgnoreZwOtherFileInformation = 0x400000,
            MonitorZwCreateOpenQueryFile = 0x800000,
            IgnoreNonCreateFileReparsePoints = 0x1000000,
            IgnoreCreateProcessReport = 0x2000000,
            UseLargeEnumerationBuffer = 0x4000000,
            IgnorePreloadedDlls = 0x8000000,
            EnforceAccessPoliciesOnDirectoryCreation = 0x10000000,
            ProbeDirectorySymlinkAsDirectory = 0x20000000,
            IgnoreFullReparsePointResolving = 0x40000000
        }

        // CODESYNC: DataTypes.h
        [Flags]
        internal enum FileAccessManifestExtraFlag
        {
            NoneExtra = 0,
            ExplicitlyReportDirectoryProbes = 0x1,
            PreserveFileSharingBehaviour = 0x2,
            EnableLinuxPTraceSandbox = 0x4,
            EnableLinuxSandboxLogging = 0x8,
            AlwaysRemoteInjectDetoursFrom32BitProcess = 0x10,
            UnconditionallyEnableLinuxPTraceSandbox = 0x20,
            IgnoreDeviceIoControlGetReparsePoint = 0x40,
            IgnoreUntrackedPathsInFullReparsePointResolving = 0x80,
            MonitorCreateProcessAsUser = 0x100,
            SecurityInodeGetAttrIsProbe = 0x200,
        }

        private readonly struct FileAccessScope
        {
            public readonly FileAccessPolicy Mask;
            public readonly FileAccessPolicy Values;

            public FileAccessScope(FileAccessPolicy mask, FileAccessPolicy values)
            {
                Mask = mask;
                Values = values;
            }
        }

        /// <summary>
        /// A class to convert a string into a zero-terminated, padded encoded byte array.
        /// </summary>
        private readonly struct PaddedByteString
        {
            private readonly Encoding m_encoding;
            private readonly string m_value;
            public readonly int Length;

            public static readonly PaddedByteString Invalid = default;

            public bool IsValid => m_value is not null;

            public void Serialize(BinaryWriter writer)
            {
                Contract.Requires(IsValid);

                using (PooledObjectWrapper<byte[]> wrapper = Pools.GetByteArray(Length))
                {
                    byte[] bytes = wrapper.Instance;
                    m_encoding.GetBytes(m_value, 0, m_value.Length, bytes, 0);
                    writer.Write(bytes, 0, Length);
                }
            }

            public PaddedByteString(Encoding encoding, string str)
            {
                Length = checked(encoding.GetByteCount(str) + 4) & ~3;
                m_value = str;
                m_encoding = encoding;

                Contract.Assert(Length % 4 == 0); // make sure that the bytes are aligned at a 4-byte boundary
            }
        }

        /// <summary>
        /// Cached native-normalized fragment and hash. Storage is either a whole array or a slice of a compact
        /// builder's shared block; equality and serialization must use only that slice, not the backing array.
        /// </summary>
        private readonly struct NormalizedPathString : IEquatable<NormalizedPathString>
        {
            public readonly byte[] Bytes; // Native-encoded fragment storage, including a terminating null.
            public readonly int HashCode;
#if NETCOREAPP
            private const int SliceLengthBits = sizeof(ushort) * 8;
            // Blocks are at most 32 KiB, so offset and length fit in two 16-bit halves. The descriptor uses
            // otherwise unused struct padding on 64-bit runtimes. Zero denotes a whole array, including oversized
            // fragments whose lengths need not fit in 16 bits; callers must not decode zero as an empty slice.
            private readonly uint m_slice;
            public int Offset => (int)(m_slice >> SliceLengthBits);
            public int Length => m_slice == 0 ? Bytes.Length : (int)(m_slice & ushort.MaxValue);
#else
            public int Offset => 0;
            public int Length => Bytes.Length;
#endif
            public ReadOnlySpan<byte> Span => Bytes.AsSpan(Offset, Length);

#if !NETCOREAPP
            public NormalizedPathString(string path)
            {
                HashCode = ProcessUtilities.NormalizeAndHashPath(path, out Bytes);
            }
#else
            public NormalizedPathString(StringTable stringTable, StringId fragment, CompactManifestBuilder builder)
            {
                BinaryStringSegment source = stringTable.GetBinaryString(fragment);
                int bufferLength = checked(source.Length + 1);
                const int maximumStackBufferSize = 1024;
                char[]? rentedBuffer = null;
                try
                {
                    Span<char> fragmentBuffer = bufferLength <= maximumStackBufferSize
                        ? stackalloc char[bufferLength]
                        : (rentedBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(bufferLength));
                    StringTable.CopyString(source, fragmentBuffer);
                    fragmentBuffer[source.Length] = '\0';
                    int length = ProcessUtilities.GetNormalizedPathByteCount(fragmentBuffer, source.Length);
                    ArraySegment<byte> storage = builder.AllocateFragment(length);
                    Bytes = storage.Array!;
                    m_slice = storage.Offset == 0 && storage.Count == Bytes.Length
                        ? 0
                        : ((uint)checked((ushort)storage.Offset) << SliceLengthBits) | checked((ushort)storage.Count);
                    HashCode = ProcessUtilities.NormalizeAndHashPath(fragmentBuffer, source.Length, storage.AsSpan());
                }
                finally
                {
                    if (rentedBuffer is not null)
                    {
                        System.Buffers.ArrayPool<char>.Shared.Return(rentedBuffer);
                    }
                }
            }
#endif

            public bool IsValid => Bytes is not null;

            public override int GetHashCode()
            {
                return HashCode;
            }

            public bool Equals(NormalizedPathString other)
            {
                return
                    HashCode == other.HashCode &&
#if NETCOREAPP
                    Span.SequenceEqual(other.Span);
#else
                    ProcessUtilities.AreBuffersEqual(Bytes, other.Bytes);
#endif
            }

            public override bool Equals(object? obj)
            {
                return obj is NormalizedPathString && Equals((NormalizedPathString)obj);
            }

            public static bool operator ==(NormalizedPathString left, NormalizedPathString right)
            {
                return left.Equals(right);
            }

            public static bool operator !=(NormalizedPathString left, NormalizedPathString right)
            {
                return !(left == right);
            }
        }

        private static string ReadNativeFragment(BinaryReader reader, List<byte> buffer)
        {
            buffer.Clear();
            if (OperatingSystemHelper.IsUnixOS)
            {
                byte next;
                while ((next = reader.ReadByte()) != 0)
                {
                    buffer.Add(next);
                }

                return Encoding.UTF8.GetString(buffer.ToArray());
            }

            while (true)
            {
                var b1 = reader.ReadByte();
                var b2 = reader.ReadByte();
                if ((b1 | b2) == 0)
                {
                    return Encoding.Unicode.GetString(buffer.ToArray());
                }

                buffer.Add(b1);
                buffer.Add(b2);
            }
        }

        private static Stack<T> CreateStack<T>(T initialValue)
        {
            var q = new Stack<T>();
            q.Push(initialValue);
            return q;
        }

        /// <summary>
        /// Describes the manifest in pre-order, reading the sealed bytes or taking a snapshot without sealing.
        /// </summary>
        [SuppressMessage("Microsoft.Usage", "CA2202:Do not dispose objects multiple times")]
        public IEnumerable<string> Describe()
        {
            byte[]? sealedTree = Volatile.Read(ref m_sealedManifestTreeBlock);
            using (var stream = sealedTree is not null
                ? new MemoryStream(sealedTree, m_sealedManifestTreeOffset, sealedTree.Length - m_sealedManifestTreeOffset, writable: false)
                : new MemoryStream(GetManifestTreeBytes(), writable: false))
            {
                using (var reader = new BinaryReader(stream, Encoding.Unicode, true))
                {
                    var stack = CreateStack(new { Start = 0L, Level = 0, Path = string.Empty });
                    var buffer = new List<byte>();
                    using var wrapper = Pools.GetStringBuilder();
                    var str = wrapper.Instance;
                    while (stack.Count > 0)
                    {
                        var item = stack.Pop();
                        reader.BaseStream.Seek(item.Start, SeekOrigin.Begin);

                        str.Clear();
                        for (int i = 0; i < item.Level; i++)
                        {
                            str.Append("  ");
                        }

#if DEBUG
                        var tag = unchecked((uint)reader.ReadInt32());
                        Contract.Assume(tag == 0xF00DCAFE);
#endif

                        var hash = reader.ReadUInt32();
                        var conePolicy = (short)reader.ReadUInt32();
                        var nodePolicy = (short)reader.ReadUInt32();

                        var pathId = reader.ReadUInt32();
                        var expectedUsn = new Usn(reader.ReadUInt64());

                        int hashtableCount = reader.ReadInt32();
                        var absoluteChildStarts = new List<long>();
                        for (int i = 0; i < hashtableCount; i++)
                        {
                            uint childOffset = reader.ReadUInt32();
                            if (childOffset != 0)
                            {
                                absoluteChildStarts.Add(item.Start + (childOffset & ~0x3));
                            }
                        }

                        string partialPath = ReadNativeFragment(reader, buffer);
                        string fullPath = Path.Combine(item.Path, partialPath);

                        if (hashtableCount != 0)
                        {
                            // this is a directory
                            fullPath += Path.DirectorySeparatorChar;
                        }

                        str.Append('[').Append(partialPath).Append(']');

                        if (pathId != 0)
                        {
                            if (hashtableCount != 0)
                            {
                                str.Append(" <Scope>");
                            }
                            else if (!partialPath.Contains('.'))
                            {
                                str.Append(" <Scope>");
                            }
                            else
                            {
                                str.Append(" <Path>");
                            }

                            str.Append(" PathID:").AppendFormat(CultureInfo.InvariantCulture, "0x{0:X8}", pathId);
                        }

                        str.Append(" Cone Policy:").Append(conePolicy);
                        str.Append(" (");
                        FileAccessPolicyFormatter.Append(str, conePolicy);
                        str.Append(')');

                        str.Append(" Node Policy:").Append(nodePolicy);
                        str.Append(" (");
                        FileAccessPolicyFormatter.Append(str, nodePolicy);
                        str.Append(')');

                        if (expectedUsn != ReportedFileAccess.NoUsn)
                        {
                            str.AppendFormat(" ExpectedUsn:{0}", expectedUsn);
                        }

                        if (partialPath.Length > 0)
                        {
                            str.Append(" {Root Scope}");
                        }
                        else
                        {
                            str.Append(" '").Append(fullPath).Append('\'');
                        }

                        yield return str.ToString();

                        for (int i = absoluteChildStarts.Count - 1; i >= 0; i--)
                        {
                            stack.Push(new { Start = absoluteChildStarts[i], Level = item.Level + 1, Path = fullPath });
                        }
                    }
                }
            }
        }

        // CODESYNC: DetoursServices.h :: BreakawayChildProcess struct
        /// <summary>
        /// A container for a breakaway child process.
        /// </summary>
        /// <param name="ProcessName">The breakaway child process name.</param>
        /// <param name="RequiredCommandLineArgsSubstring">Optionally, the substring that the command line arguments to <paramref name="ProcessName"/> must contain for it to breakaway.</param>
        /// <param name="CommandLineArgsSubstringContainmentIgnoreCase">Whether to ignore case when checking if the command line arguments
        /// to <paramref name="ProcessName"/> contain <paramref name="RequiredCommandLineArgsSubstring"/> (if <paramref name="RequiredCommandLineArgsSubstring"/> is not <see langword="null"/>).
        /// Defaults to <see langword="false"/>.</param>
        /// <remarks>
        /// This record is conceptually equivalent to IBreakawayChildProcess defined in the Configuration dll. The reason for defining it here again is that this Process dll cannot have 
        /// extra dependencies (see BuildXL.Processes.dsc for details).
        /// </remarks>
        public record BreakawayChildProcess(string ProcessName, string? RequiredCommandLineArgsSubstring = null, bool CommandLineArgsSubstringContainmentIgnoreCase = false);

        /// <summary>
        /// Formatter for FileAccessPolicy flags in a compact way for more readable output messages.
        /// </summary>
        /// <remarks>
        /// Unfortunately the automatic formatter does not do a good job at this because the enum
        /// contains duplicate names for the same values and has explicit named value for zero, which
        /// ends up getting appended to every section of the string separated by '|'.
        /// Perhaps moving the mask flags out of the enum would help with this.
        /// This was adapted from BuildXL.Processes.ReportedFileAccess.UInt32EnumFormatter.
        /// </remarks>
        private static class FileAccessPolicyFormatter
        {
            private static readonly List<Tuple<short, string>> s_names = GetNames();

            private static List<Tuple<short, string>> GetNames()
            {
                var names = new List<Tuple<short, string>>
                {
                    Tuple.Create((short)FileAccessPolicy.Deny, "Deny"),
                    Tuple.Create((short)FileAccessPolicy.AllowRead, "Read"),
                    Tuple.Create((short)FileAccessPolicy.AllowWrite, "Write"),
                    Tuple.Create((short)FileAccessPolicy.AllowReadIfNonexistent, "ReadIfNonexistent"),
                    Tuple.Create((short)FileAccessPolicy.AllowCreateDirectory, "CreateDirectory"),
                    Tuple.Create((short)FileAccessPolicy.AllowSymlinkCreation, "CreateSymlink"),
                    Tuple.Create((short)FileAccessPolicy.AllowRealInputTimestamps, "RealInputTimestamps"),
                    Tuple.Create((short)FileAccessPolicy.OverrideAllowWriteForExistingFiles, "OverrideAllowWriteForExistingFiles"),
                    Tuple.Create((short)FileAccessPolicy.TreatDirectorySymlinkAsDirectory, "DirectorySymlinkAsDirectory"),
                    Tuple.Create((short)FileAccessPolicy.EnableFullReparsePointParsing, "EnableFullReparsePointParsing"),
                    Tuple.Create((short)FileAccessPolicy.ReportAccess, "ReportAccess"),
                    // Note that composite values must appear before their parts.
                    Tuple.Create((short)FileAccessPolicy.ReportAccessIfExistent, "ReportAccessIfExistent"),
                    Tuple.Create(
                        (short)FileAccessPolicy.ReportAccessIfNonexistent,
                        "ReportAccessIfNonExistent"),
                    Tuple.Create(
                        (short)FileAccessPolicy.ReportDirectoryEnumerationAccess,
                        "ReportDirectoryEnumerationAccess")
                };

                return names;
            }

            public static void Append(StringBuilder sb, short value)
            {
                short i = value;

                if (value == 0)
                {
                    sb.Append(s_names[value]);
                    return;
                }

                bool first = true;
                foreach (Tuple<short, string> pair in s_names)
                {
                    if (pair.Item1 != 0 && (i & pair.Item1) == pair.Item1
                        || pair.Item1 == 0 && i == 0)
                    {
                        if (first)
                        {
                            first = false;
                        }
                        else
                        {
                            sb.Append('|');
                        }

                        sb.Append(pair.Item2);

                        i = (short)(i & ~pair.Item1);
                    }
                }

                if (first)
                {
                    sb.Append(0);
                }
            }
        }
    }
}
