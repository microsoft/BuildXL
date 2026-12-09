// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.ContractsLight;
using System.Linq;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <nodoc />
    public sealed class EngineConfiguration : IEngineConfiguration
    {
        /// <nodoc />
        public EngineConfiguration()
        {
            RootMap = new Dictionary<string, AbsolutePath>();
            UseHardlinks = true;
            ScanChangeJournal = true;
            ScanChangeJournalTimeLimitInSec = 30;
            DisableConHostSharing = false;
            Phase = EnginePhases.Execute;
            MaxRelativeOutputDirectoryLength = 64;
            CleanTempDirectories = true;
            DefaultFilter = null;
            ReuseEngineState = true;
            BuildLockPollingIntervalSec = 5;
            BuildLockWaitTimeoutMins = 0;
            DirectoriesToTranslate = new List<TranslateDirectoryData>();
            ScrubDirectories = new List<AbsolutePath>();
            CompressGraphFiles = false;
            MemoryMappedPipTable = true;
            DirectedGraphMode = BuildXL.Utilities.Configuration.DirectedGraphMode.Legacy;
            CompressExecutionLog = true;
            FileChangeTrackerInitializationMode = FileChangeTrackerInitializationMode.ResumeExisting;
            LogStatistics = true;
            TrackBuildsInUserFolder = true;
            TrackGvfsProjections = false;
            UseFileContentTable = default;
            AllowDuplicateTemporaryDirectory = false;
            UnsafeEnableDynamicGraph = false;
            VerifyFileContentOnBuildManifestHashComputation = false;
            VerifyJournalForEngineVolumes = true;
            PipSpecificPropertyAndValues = new List<PipSpecificPropertyAndValue>();
            VerifyJunctionsDoNotConflictWithDirectoryTranslations = false;
            LinuxEngineOomProtection = true;
        }

        /// <nodoc />
        public EngineConfiguration(IEngineConfiguration template, PathRemapper pathRemapper)
        {
            Contract.Assume(template != null);
            Contract.Assume(pathRemapper != null);

            DefaultFilter = template.DefaultFilter;
            RootMap = new Dictionary<string, AbsolutePath>();
            foreach (var kv in template.RootMap)
            {
                RootMap.Add(kv.Key, pathRemapper.Remap(kv.Value));
            }

            UseHardlinks = template.UseHardlinks;
            ScanChangeJournal = template.ScanChangeJournal;
            ScanChangeJournalTimeLimitInSec = template.ScanChangeJournalTimeLimitInSec;
            DisableConHostSharing = template.DisableConHostSharing;
            Phase = template.Phase;
            CleanOnly = template.CleanOnly;
            Scrub = template.Scrub;
            AssumeCleanOutputs = template.AssumeCleanOutputs;
            SkipScrubbingOnCleanMachine = template.SkipScrubbingOnCleanMachine;
            ExitOnNewGraph = template.ExitOnNewGraph;
            MaxRelativeOutputDirectoryLength = template.MaxRelativeOutputDirectoryLength;
            CleanTempDirectories = template.CleanTempDirectories;
            ReuseEngineState = template.ReuseEngineState;
            BuildLockPollingIntervalSec = template.BuildLockPollingIntervalSec;
            BuildLockWaitTimeoutMins = template.BuildLockWaitTimeoutMins;
            Converge = template.Converge;
            DirectoriesToTranslate =
                template.DirectoriesToTranslate.Select(
                    d => new TranslateDirectoryData(d.RawUserOption, pathRemapper.Remap(d.FromPath), pathRemapper.Remap(d.ToPath))).ToList();
            ScrubDirectories = pathRemapper.Remap(template.ScrubDirectories);
            CompressGraphFiles = template.CompressGraphFiles;
            MemoryMappedPipTable = template.MemoryMappedPipTable;
            DirectedGraphMode = template.DirectedGraphMode;
            CompressExecutionLog = template.CompressExecutionLog;
            FileChangeTrackerInitializationMode = template.FileChangeTrackerInitializationMode;
            LogStatistics = template.LogStatistics;
            TrackBuildsInUserFolder = template.TrackBuildsInUserFolder;
            TrackGvfsProjections = template.TrackGvfsProjections;
            UseFileContentTable = template.UseFileContentTable;
            AllowDuplicateTemporaryDirectory = template.AllowDuplicateTemporaryDirectory;
            UnsafeAllowOutOfMountWrites = template.UnsafeAllowOutOfMountWrites;
            UnsafeEnableDynamicGraph = template.UnsafeEnableDynamicGraph;
            VerifyFileContentOnBuildManifestHashComputation = template.VerifyFileContentOnBuildManifestHashComputation;
            VerifyJournalForEngineVolumes = template.VerifyJournalForEngineVolumes;
            PipSpecificPropertyAndValues = template.PipSpecificPropertyAndValues.Select(
                                               p => new PipSpecificPropertyAndValue(p.PropertyName, p.PipSemiStableHash, p.PropertyValue)).ToList();
            VerifyJunctionsDoNotConflictWithDirectoryTranslations = template.VerifyJunctionsDoNotConflictWithDirectoryTranslations;
            BuildTimeoutMins = template.BuildTimeoutMins;
            LinuxEngineOomProtection = template.LinuxEngineOomProtection;
            PostExecOptimizeThreshold = template.PostExecOptimizeThreshold;
        }

        /// <inheritdoc />
        public string DefaultFilter { get; set; }

        /// <nodoc />
        [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        public Dictionary<string, AbsolutePath> RootMap { get; set; }

        /// <inheritdoc />
        IReadOnlyDictionary<string, AbsolutePath> IEngineConfiguration.RootMap => RootMap;

        /// <inheritdoc />
        public bool UseHardlinks { get; set; }

        /// <inheritdoc />
        public bool DisableConHostSharing { get; set; }

        /// <inheritdoc />
        public bool ScanChangeJournal { get; set; }

        /// <inheritdoc />
        public int ScanChangeJournalTimeLimitInSec { get; set; }

        /// <inheritdoc />
        public EnginePhases Phase { get; set; }

        /// <inheritdoc />
        public bool CleanOnly { get; set; }

        /// <inheritdoc />
        public bool Scrub { get; set; }

        /// <inheritdoc />
        public bool? AssumeCleanOutputs { get; set; }

        /// <inheritdoc />
        public bool SkipScrubbingOnCleanMachine { get; set; }

        /// <inheritdoc />
        public bool ExitOnNewGraph { get; set; }

        /// <nodoc />
        [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        public List<AbsolutePath> ScrubDirectories { get; set; }

        /// <inheritdoc />
        IReadOnlyList<AbsolutePath> IEngineConfiguration.ScrubDirectories => ScrubDirectories;

        /// <inheritdoc />
        public int MaxRelativeOutputDirectoryLength { get; set; }

        /// <inheritdoc />
        public bool CleanTempDirectories { get; set; }

        /// <inheritdoc />
        public bool ReuseEngineState { get; set; }

        /// <inheritdoc />
        public bool? AllowDuplicateTemporaryDirectory { get; set; }

        /// <inheritdoc />
        public bool? UnsafeAllowOutOfMountWrites { get; set; }

        /// <inheritdoc />
        public bool UnsafeEnableDynamicGraph { get; set; }

        /// <inheritdoc />
        public int BuildLockPollingIntervalSec { get; set; }

        /// <inheritdoc />
        public int BuildLockWaitTimeoutMins { get; set; }

        /// <inheritdoc />
        public bool Converge { get; set; }

        /// <nodoc />
        [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        public List<TranslateDirectoryData> DirectoriesToTranslate { get; set; }

        /// <inheritdoc />
        IReadOnlyList<TranslateDirectoryData> IEngineConfiguration.DirectoriesToTranslate => DirectoriesToTranslate;

        /// <inheritdoc />
        public bool CompressGraphFiles { get; set; }

        /// <inheritdoc />
        public bool MemoryMappedPipTable { get; set; }

        /// <inheritdoc />
        public DirectedGraphMode DirectedGraphMode { get; set; }

        /// <inheritdoc />
        public bool CompressExecutionLog { get; set; }        

        /// <inheritdoc />
        public FileChangeTrackerInitializationMode FileChangeTrackerInitializationMode { get; set; }

        /// <inheritdoc />
        public bool LogStatistics { get; set; }

        /// <inheritdoc />
        public bool TrackBuildsInUserFolder { get; set; }

        /// <inheritdoc />
        public bool TrackGvfsProjections { get; set; }

        /// <inheritdoc />
        public bool? UseFileContentTable { get; set; }

        /// <inheritdoc />
        public bool VerifyFileContentOnBuildManifestHashComputation { get; set; }

        /// <inheritdoc />
        public bool VerifyJournalForEngineVolumes { get; set; }

        /// <nodoc />
        [SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        public List<PipSpecificPropertyAndValue> PipSpecificPropertyAndValues { get; set; }

        /// <inheritdoc />
        IReadOnlyList<PipSpecificPropertyAndValue> IEngineConfiguration.PipSpecificPropertyAndValues => PipSpecificPropertyAndValues;

        /// <inheritdoc />
        public bool VerifyJunctionsDoNotConflictWithDirectoryTranslations { get; set; }

        /// <inheritdoc/>
        public int? BuildTimeoutMins { get; set; }

        /// <inheritdoc/>
        public bool LinuxEngineOomProtection { get; set; }

        /// <inheritdoc/>
        public TimeSpan? PostExecOptimizeThreshold { get; set; }
    }
}
