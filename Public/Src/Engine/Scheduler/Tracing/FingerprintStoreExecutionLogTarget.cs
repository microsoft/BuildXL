// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Cache.ContentStore.Hashing;
using BuildXL.Engine.Cache;
using BuildXL.Engine.Cache.Fingerprints;
using BuildXL.Native.IO;
using BuildXL.Pips;
using BuildXL.Pips.Builders;
using BuildXL.Pips.DirectedGraph;
using BuildXL.Pips.Graph;
using BuildXL.Pips.Operations;
using BuildXL.Scheduler.Artifacts;
using BuildXL.Scheduler.Fingerprints;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Core.Tracing;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Instrumentation.Common;
using BuildXL.Utilities.ParallelAlgorithms;
using BuildXL.Utilities.Tracing;
using static BuildXL.Scheduler.Tracing.FingerprintStore;
using KVP = System.Collections.Generic.KeyValuePair<string, string>;
using PipKVP = System.Collections.Generic.KeyValuePair<string, BuildXL.Scheduler.Tracing.FingerprintStore.PipFingerprintKeys>;

namespace BuildXL.Scheduler.Tracing
{
    /// <summary>
    /// Logging target for sending inputs to fingerprint computation to <see cref="FingerprintStore"/> instances.
    /// Encapsulates the logic for serializing entries for <see cref="FingerprintStore"/> instances.
    /// </summary>
    public sealed class FingerprintStoreExecutionLogTarget : ExecutionLogTargetBase
    {
        /// <summary>
        /// Pip execution context
        /// </summary>
        private readonly PipExecutionContext m_context;

        /// <summary>
        /// Used to hydrate pips from <see cref="PipId"/>s.
        /// </summary>
        private readonly IPipTable m_pipTable;

        /// <summary>
        /// Used to collect the inputs used during weak fingerprint computation.
        /// </summary>
        internal readonly PipContentFingerprinter PipContentFingerprinter;

        /// <summary>
        /// Key-value store for storing fingerprint computation data computed at:
        /// 1. Pip execution time
        /// 2. Cache lookup time if there is a cache hit (data from cache hits should be representative of the data that would have come from executing the pip)
        /// </summary>
        internal readonly FingerprintStore ExecutionFingerprintStore;

        /// <summary>
        /// Key-value store for storing fingerprint computation data computed at:
        /// 1. Cache lookup time if there is a strong fingerprint mismatch
        /// 
        /// To prevent storing redudant data, only strong fingerprint mismatches are stored. The weak fingerprint of a pip composed entirely of static information
        /// and will not change throughout the build, so the weak fingerprint stored in the <see cref="ExecutionFingerprintStore"/> at pip execution time is sufficient.
        /// </summary>
        internal readonly FingerprintStore CacheLookupFingerprintStore;

        /// <summary>
        /// Maintains the order of cache misses seen in a build.
        /// </summary>
        private readonly ConcurrentQueue<PipCacheMissInfo> m_pipCacheMissesQueue;

        /// <summary>
        /// Whether the <see cref="Tracing.FingerprintStore"/> should be garbage collected during dispose.
        /// </summary>
        private bool m_fingerprintComputedForExecution = false;

        /// <summary>
        /// Store fingerprint inputs from workers in distributed builds.
        /// </summary>
        public override bool CanHandleWorkerEvents => true;

        private IConfiguration m_configuration { get; }

        /// <summary>
        /// Counters, shared with <see cref="Tracing.FingerprintStore"/>.
        /// </summary>
        public CounterCollection<FingerprintStoreCounters> Counters { get; }

        /// <summary>
        /// Context for logging methods.
        /// </summary>
        public LoggingContext LoggingContext { get; }

        private readonly Task m_runtimeCacheMissAnalyzerTask;

        private bool m_runtimeCacheMissAnalyzerInitialized;
        /// <summary>
        /// Backing field for <see cref="RuntimeCacheMissAnalyzer"/>. Do not interact with this except for during initialization.
        /// </summary>
        private RuntimeCacheMissAnalyzer m_runtimeCacheMissAnalyzer;
        private readonly object m_setRuntimeCacheMissAnalyzerAndStartProcessingLock = new object();

        private void SetRuntimeCacheMissAnalyzerAndStartProcessing(RuntimeCacheMissAnalyzer analyzer)
        {
            lock(m_setRuntimeCacheMissAnalyzerAndStartProcessingLock)
            {
                // If the analyzer has already been initialized (potentially with null), abandon the results of this initialization
                if (!m_runtimeCacheMissAnalyzerInitialized)
                {
                    m_runtimeCacheMissAnalyzer = analyzer;
                    m_runtimeCacheMissAnalyzerInitialized = true;

                    // The first one to initialize also needs to start the processor, regardless of whether it is initialized to null or not
                    m_fingerprintStoreEventProcessor.StartProcessing();
                }
            }
        }

        /// <summary>
        /// Accessor for RuntimeCacheMissAnalyzer
        /// </summary>
        private RuntimeCacheMissAnalyzer RuntimeCacheMissAnalyzer
        {
            get
            {
                Contract.Assert(m_runtimeCacheMissAnalyzerInitialized, "RuntimeCacheMissAnalyzer should not be interacted with before its initialization task has finished.");
                return m_runtimeCacheMissAnalyzer;
            }
        }

        private bool CacheMissAnalysisEnabled => RuntimeCacheMissAnalyzer != null;

        private bool CacheLookupStoreEnabled => CacheLookupFingerprintStore != null && !CacheLookupFingerprintStore.Disabled;

        private readonly FingerprintStoreEventProcessor m_fingerprintStoreEventProcessor;

        /// <summary>
        /// Cache for weak fingerprint serialization.
        /// </summary>
        /// <remarks>
        /// Weak fingerprint serialization can be very expensive when pip specification is huge. When pip has a cache miss, one can
        /// possibly compute the weak fingerprint twice, one of cache look-up event (if cache look-up store is enabled), and the other
        /// for execution event. This cache is a transient cache as its entry is short lived, i.e., we only cache the weak fingerprint serialization
        /// for cache look-up event, and remove it, if any, when the execution event is processed.
        /// 
        /// We do not cache strong fingerprint computations because, when cache miss, the cache look-up one and the execution one are different.
        /// </remarks>
        private readonly ConcurrentDictionary<PipId, string> m_weakFingerprintSerializationTransientCache;

        /// <summary>
        /// Maximum number of pips whose events can be held back at once while their credential scan is pending.
        /// </summary>
        /// <remarks>
        /// Bounds the memory retained by held events, which is dominated by their observed path sets and inputs.
        /// A pip only produces a handful of events, so the number of events per pip is not bounded.
        /// A strong fingerprint computation with N observations retains about 80 * N bytes (16 bytes per path entry and
        /// about 64 bytes per observed input), and a pip holds two or three events. That is about 250-500 KB for a
        /// typical pip (1-2K observations) and 2.5-5 MB for a large one (10-20K observations), so this bound keeps the
        /// backlog around a few hundred MB for a typical mix, and a few GB in the worst case of only large pips.
        /// Pips are held only while the scanner lags behind cache lookups, which should be brief since scans are shared
        /// across equal variables, so the bound mainly protects against a scanner falling far behind.
        /// </remarks>
        internal const int MaxPipsAwaitingCredentialScan = 1024;

        /// <summary>
        /// For each pip with a pending credential scan, its events held back, in arrival order, until the scan completes.
        /// </summary>
        /// <remarks>
        /// Read without the lock only to detect that a pip has no held events; mutated under <see cref="m_eventsAwaitingCredentialScanLock"/>.
        /// </remarks>
        private readonly ConcurrentDictionary<PipId, (List<Action> Events, TaskCompletionSource<bool> Released)> m_eventsAwaitingCredentialScan
            = new ConcurrentDictionary<PipId, (List<Action> Events, TaskCompletionSource<bool> Released)>();

        /// <summary>
        /// Pool of the event lists held for pips awaiting their credential scan.
        /// </summary>
        private static readonly ObjectPool<List<Action>> s_eventsAwaitingCredentialScanPool = Pools.CreateListPool<Action>();

        /// <summary>
        /// Guards held events: admission, release and shutdown. Once closed, held events are dropped instead of queued.
        /// </summary>
        private readonly Lock m_eventsAwaitingCredentialScanLock = new Lock();
        private readonly int m_maxPipsAwaitingCredentialScan;
        private int m_eventsDroppedAwaitingCredentialScan;
        private bool m_eventsAwaitingCredentialScanClosed;

        private readonly FileContentManager m_fileContentManager;

        /// <summary>
        /// Mappings from augmented weak fingerprints to original weak fingerprints.
        /// </summary>
        /// <remarks>
        /// Fingerprint store will only stores pip's original weak fingerprints. Thus, we need a mapping from the augmented ones to the original ones.
        /// </remarks>
        private readonly ConcurrentDictionary<(PipId, WeakContentFingerprint), WeakContentFingerprint> m_augmentedWeakFingerprintsToOriginalWeakFingeprints;

        private bool m_disposed = false;

        private readonly FingerprintStoreTestHooks m_testHooks;

        /// <summary>
        /// Creates a <see cref="FingerprintStoreExecutionLogTarget"/>.
        /// </summary>
        /// <returns>
        /// If successful, a <see cref="FingerprintStoreExecutionLogTarget"/> that logs to
        /// a <see cref="Tracing.FingerprintStore"/> at the provided directory;
        /// otherwise, null.
        /// </returns>
        public static FingerprintStoreExecutionLogTarget Create(
            PipExecutionContext context,
            IPipTable pipTable,
            PipContentFingerprinter pipContentFingerprinter,
            LoggingContext loggingContext,
            IConfiguration configuration,
            EngineCache cache,
            IReadonlyDirectedGraph graph,
            CounterCollection<FingerprintStoreCounters> counters,
            IDictionary<PipId, RunnablePipPerformanceInfo> runnablePipPerformance,
            FileContentManager fileContentManager,
            FingerprintStoreTestHooks testHooks)
        {
            var fingerprintStorePathString = configuration.Layout.FingerprintStoreDirectory.ToString(context.PathTable);
            var cacheLookupFingerprintStorePathString = configuration.Logging.CacheLookupFingerprintStoreLogDirectory.ToString(context.PathTable);

            var maxEntryAge = new TimeSpan(hours: 0, minutes: configuration.Logging.FingerprintStoreMaxEntryAgeMinutes, seconds: 0);

            // Most operations performed on the execution fingerprint store are writes.
            // Speed up writes by opening the fingerprint store with bulk load; see https://github.com/facebook/rocksdb/wiki/RocksDB-FAQ
            var possibleExecutionStore = FingerprintStore.Open(
                fingerprintStorePathString,
                bulkLoad: configuration.Logging.FingerprintStoreBulkLoad,
                maxEntryAge: maxEntryAge,
                mode: configuration.Logging.FingerprintStoreMode,
                loggingContext: loggingContext,
                counters: counters,
                testHooks: testHooks);

            Possible<FingerprintStore> possibleCacheLookupStore = (FingerprintStore)null;

            if (configuration.Logging.FingerprintStoreMode != FingerprintStoreMode.ExecutionFingerprintsOnly
                && configuration.Logging.SaveFingerprintStoreToLogs == true)
            {
                // Cache lookup fingerprint store is only use for offline fingerprint analysis. If the store is not saved, then there's no need
                // to open/create the store in the first place.

                // Most operations performed on the cache lookup fingerprint store are writes.
                // Speed up writes by opening the fingerprint store with bulk load; see https://github.com/facebook/rocksdb/wiki/RocksDB-FAQ
                possibleCacheLookupStore = FingerprintStore.Open(
                    cacheLookupFingerprintStorePathString,
                    bulkLoad: configuration.Logging.FingerprintStoreBulkLoad,
                    maxEntryAge: maxEntryAge,
                    mode: configuration.Logging.FingerprintStoreMode,
                    loggingContext: loggingContext,
                    counters: counters,
                    testHooks: testHooks);
            }

            if (possibleExecutionStore.Succeeded
                && (possibleCacheLookupStore.Succeeded || configuration.Logging.FingerprintStoreMode == FingerprintStoreMode.ExecutionFingerprintsOnly))
            {
                return new FingerprintStoreExecutionLogTarget(
                    loggingContext,
                    context,
                    pipTable,
                    pipContentFingerprinter,
                    possibleExecutionStore.Result,
                    possibleCacheLookupStore.Succeeded ? possibleCacheLookupStore.Result : null,
                    configuration,
                    cache,
                    graph,
                    counters,
                    runnablePipPerformance,
                    fileContentManager,
                    testHooks: testHooks);
            }
            else
            {
                if (!possibleExecutionStore.Succeeded)
                {
                    Logger.Log.FingerprintStoreUnableToOpen(loggingContext, possibleExecutionStore.Failure.DescribeIncludingInnerFailures());
                }
                else
                {
                    // Need to dispose possibleExecutionStore because it was opened successfully.
                    possibleExecutionStore.Result.Dispose();
                }

                if (!possibleCacheLookupStore.Succeeded)
                {
                    Logger.Log.FingerprintStoreUnableToOpen(loggingContext, possibleCacheLookupStore.Failure.DescribeIncludingInnerFailures());
                }
                else
                {
                    // Need to dispose possibleCacheLookupStore because it was opened successfully.
                    possibleCacheLookupStore.Result.Dispose();
                }
            }

            return null;
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        private FingerprintStoreExecutionLogTarget(
            LoggingContext loggingContext,
            PipExecutionContext context,
            IPipTable pipTable,
            PipContentFingerprinter pipContentFingerprinter,
            FingerprintStore fingerprintStore,
            FingerprintStore cacheLookupFingerprintStore,
            IConfiguration configuration,
            EngineCache cache,
            IReadonlyDirectedGraph graph,
            CounterCollection<FingerprintStoreCounters> counters,
            IDictionary<PipId, RunnablePipPerformanceInfo> runnablePipPerformance,
            FileContentManager fileContentManager,
            FingerprintStoreTestHooks testHooks = null)
        {
            m_context = context;
            m_pipTable = pipTable;
            LoggingContext = loggingContext;
            PipContentFingerprinter = pipContentFingerprinter;
            ExecutionFingerprintStore = fingerprintStore;
            CacheLookupFingerprintStore = cacheLookupFingerprintStore;
            // Cache lookup store is per-build state and doesn't need to be garbage collected (vs. execution fignerprint store which is persisted build-over-build)
            CacheLookupFingerprintStore?.GarbageCollectCancellationToken.Cancel();
            m_pipCacheMissesQueue = new ConcurrentQueue<PipCacheMissInfo>();
            Counters = counters;
            m_configuration = configuration;
            m_testHooks = testHooks;
            m_maxPipsAwaitingCredentialScan = testHooks?.MaxPipsAwaitingCredentialScan ?? MaxPipsAwaitingCredentialScan;
            m_fingerprintStoreEventProcessor = new FingerprintStoreEventProcessor(Environment.ProcessorCount);
            m_runtimeCacheMissAnalyzerTask = RuntimeCacheMissAnalyzer.TryCreateAsync(
                  this,
                  loggingContext,
                  context,
                  configuration,
                  cache,
                  graph,
                  runnablePipPerformance,
                  testHooks: testHooks)
                .ContinueWith((tryCreateResult) => SetRuntimeCacheMissAnalyzerAndStartProcessing(tryCreateResult.GetAwaiter().GetResult()));

            if (m_testHooks != null)
            {
                // For unit tests, synchronously wait for loading runtimeCacheMissAnalyzer.
                m_runtimeCacheMissAnalyzerTask.GetAwaiter().GetResult();
            }

            m_fileContentManager = fileContentManager;
            m_weakFingerprintSerializationTransientCache = new ConcurrentDictionary<PipId, string>();
            m_augmentedWeakFingerprintsToOriginalWeakFingeprints = new ConcurrentDictionary<(PipId, WeakContentFingerprint), WeakContentFingerprint>();
        }

        /// <summary>
        /// For now the fingerprint store doesn't care about workerId,
        /// so just use the same object instead of making a new object with the same
        /// underlying store.
        /// </summary>
        public override IExecutionLogTarget CreateWorkerTarget(uint workerId) => this;

        /// <summary>
        /// Adds an entry to the fingerprint store for { directory fingerprint : directory fingerprint inputs }.
        /// </summary>
        public override void DirectoryMembershipHashed(DirectoryMembershipHashedEventData data)
        {
            if (ExecutionFingerprintStore.Disabled)
            {
                return;
            }

            using (Counters.StartStopwatch(FingerprintStoreCounters.FingerprintStoreLoggingTime))
            {
                Counters.IncrementCounter(FingerprintStoreCounters.NumDirectoryMembershipEvents);

                var stringContentHash = ContentHashToString(data.DirectoryFingerprint.Hash);
                if (!ExecutionFingerprintStore.ContainsContentHash(stringContentHash))
                {
                    Counters.IncrementCounter(FingerprintStoreCounters.NumDirectoryMembershipEntriesPut);
                    ExecutionFingerprintStore.PutContentHash(stringContentHash, JsonSerialize(data));
                }
            }
        }

        /// <summary>
        /// Selects the most relevant strong fingerprint computation event to use.
        /// </summary>
        private ProcessStrongFingerprintComputationData? SelectStrongFingerprintComputationData(ProcessFingerprintComputationEventData data)
        {
            var numStrongFingerprints = data.StrongFingerprintComputations.Count;

            if (numStrongFingerprints == 0)
            {
                return null;
            }

            // There are two cases when fingerprints are put into the store:
            //
            // Case 1: If processing a strong fingerprint computed for cache lookup (cache hit, cache misses are ignored until execution), 
            // cache lookup automatically stops on the strong fingerprint match, so the last strong fingerprint is the fingerprint used
            //
            // Case 2: If processing a strong fingerprint computed for execution (cache miss), 
            // there should only be one strong fingerprint, so the last strong fingerprint is the fingerprint used
            //
            // Find the last strong fingerprint data that has no augmented weak fingerprint. Those that have augmented weak fingerprints
            // are either part of publishing the augmented weak fingerprints (not used for cache look-up), or have marker as their strong fingeprints.
            int chosenStrongFingerprintDataIndex = numStrongFingerprints - 1;
            for (; chosenStrongFingerprintDataIndex >= 0; --chosenStrongFingerprintDataIndex)
            {
                if (!data.StrongFingerprintComputations[chosenStrongFingerprintDataIndex].AugmentedWeakFingerprint.HasValue)
                {
                    break;
                }
            }

            if (chosenStrongFingerprintDataIndex < 0)
            {
                return null;
            }

            return data.StrongFingerprintComputations[chosenStrongFingerprintDataIndex];
        }

        /// <summary>
        /// Maps pip's augmented weak fingerprints to its original weak fingerprint.
        /// </summary>
        private void MapAugmentedWeakFingerprints(ProcessFingerprintComputationEventData data)
        {
            foreach (var sFpComputation in data.StrongFingerprintComputations)
            {
                if (sFpComputation.AugmentedWeakFingerprint.HasValue)
                {
                    // If the fingerprint computation is part of the publish augmented weak fingerprint, then the computed strong fingerprint is indeed the augmented weak fingerprint.
                    Contract.Assert(
                        !sFpComputation.IsNewlyPublishedAugmentedWeakFingerprint 
                        || sFpComputation.AugmentedWeakFingerprint.Value == new WeakContentFingerprint(sFpComputation.ComputedStrongFingerprint.Hash));

                    m_augmentedWeakFingerprintsToOriginalWeakFingeprints.TryAdd(
                        (data.PipId, sFpComputation.AugmentedWeakFingerprint.Value),
                        data.WeakFingerprint);
                }
            }
        }

        /// <summary>
        /// Helper functions for putting entries into the fingerprint store for sub-components.
        /// { pip formatted semi stable hash : weak fingerprint, strong fingerprint, path set hash }
        /// { weak fingerprint hash : weak fingerprint inputs }
        /// { strong fingerprint hash : strong fingerprint inputs }
        /// { path set hash : path set inputs }
        /// </summary>
        private FingerprintStoreEntry CreateAndStoreFingerprintStoreEntry(
            FingerprintStore fingerprintStore,
            Process pip,
            PipFingerprintKeys pipFingerprintKeys,
            WeakContentFingerprint weakFingerprint,
            ProcessStrongFingerprintComputationData strongFingerprintData,
            bool cacheWeakFingerprintSerialization = false)
        {
            // If we got this far, a new pip is being put in the store
            Counters.IncrementCounter(FingerprintStoreCounters.NumPipFingerprintEntriesPut);

            UpdateOrStorePipUniqueOutputHashEntry(fingerprintStore, pip);

            // A content hash-keyed entry will have the same value as long as the key is the same, so overwriting it is unnecessary
            var mustStorePathEntry = !fingerprintStore.ContainsContentHash(pipFingerprintKeys.FormattedPathSetHash) || CacheMissAnalysisEnabled;

            var entry = CreateFingerprintStoreEntry(
                pip,
                pipFingerprintKeys,
                weakFingerprint,
                strongFingerprintData,
                mustStorePathEntry: mustStorePathEntry,
                cacheWeakFingerprintSerialization: cacheWeakFingerprintSerialization);

            fingerprintStore.PutFingerprintStoreEntry(entry, storePathSet: mustStorePathEntry);
            return entry;
        }

        internal FingerprintStoreEntry CreateFingerprintStoreEntry(
            Process pip,
            PipFingerprintKeys pipFingerprintKeys,
            WeakContentFingerprint weakFingerprint,
            ProcessStrongFingerprintComputationData strongFingerprintData,
            bool mustStorePathEntry = true,
            bool cacheWeakFingerprintSerialization = false)
        {
            Counters.IncrementCounter(FingerprintStoreCounters.CreateFingerprintStoreEntryCount);

            using (Counters.StartStopwatch(FingerprintStoreCounters.CreateFingerprintStoreEntryTime))
            {
                string pipSerializedWeakFingerprint = null;

                if (cacheWeakFingerprintSerialization)
                {
                    pipSerializedWeakFingerprint = m_weakFingerprintSerializationTransientCache.GetOrAdd(
                        pip.PipId,
                        (pipId, p) =>
                        {
                            Counters.IncrementCounter(FingerprintStoreCounters.JsonSerializationWeakFingerprintCount);
                            return JsonSerialize(p);
                        },
                        pip);
                }
                else
                {
                    if (!m_weakFingerprintSerializationTransientCache.TryRemove(pip.PipId, out pipSerializedWeakFingerprint))
                    {
                        Counters.IncrementCounter(FingerprintStoreCounters.JsonSerializationWeakFingerprintCount);
                        pipSerializedWeakFingerprint = JsonSerialize(pip);
                    }
                }

                return new FingerprintStoreEntry
                {
                    // { pip formatted semi stable hash : weak fingerprint, strong fingerprint, path set hash }
                    PipToFingerprintKeys = new PipKVP(pip.FormattedSemiStableHash, pipFingerprintKeys),
                    // { weak fingerprint hash : weak fingerprint inputs }
                    WeakFingerprintToInputs = new KVP(pipFingerprintKeys.WeakFingerprint, pipSerializedWeakFingerprint),
                    StrongFingerprintEntry = new StrongFingerprintEntry
                    {
                        // { strong fingerprint hash: strong fingerprint inputs }
                        StrongFingerprintToInputs = new KVP(pipFingerprintKeys.StrongFingerprint, JsonSerialize(weakFingerprint, strongFingerprintData.PathSetHash, strongFingerprintData.ObservedInputs)),
                        // { path set hash : path set inputs }
                        // If fingerprint comparison is enabled, the entry should contain the pathset json.
                        PathSetHashToInputs = mustStorePathEntry ? new KVP(pipFingerprintKeys.FormattedPathSetHash, JsonSerialize(strongFingerprintData)) : default,
                    }
                };
            }
        }

        /// <summary>
        /// Puts <see cref="FingerprintStoreEntry"/> to the <see cref="ExecutionFingerprintStore"/> if the same entry does not exist.
        /// </summary>
        /// <returns>
        /// True, if the entry was added; false if the entry already exists.
        /// </returns>
        private bool TryPutExecutionFingerprintStoreEntry(Process pip, WeakContentFingerprint weakFingerprint, ProcessStrongFingerprintComputationData strongFingerprintData, string sessionId, string relatedSessionId)
        {
            var strongFingerprint = strongFingerprintData.ComputedStrongFingerprint;

            // Use the session id and related session id of this build to create pipFingerprintKeys, so when we need to CreateAndStoreFingerprintStoreEntry, they will be in the new entry.
            // The SameValueEntryExists function below doesn't check sessionId and relatedSessionId, so the value of them do not affect the result of SameValueEntryExists()
            var pipFingerprintKeys = new PipFingerprintKeys(weakFingerprint, strongFingerprint, ContentHashToString(strongFingerprintData.PathSetHash), sessionId, relatedSessionId);

            // Skip overwriting the same value on cache hits
            if (SameValueEntryExists(ExecutionFingerprintStore, pip, pipFingerprintKeys))
            {
                // No fingerprint entry needs to be stored for this pip, but it's unique output hash entry might need to be updated
                UpdateOrStorePipUniqueOutputHashEntry(ExecutionFingerprintStore, pip);
                Counters.IncrementCounter(FingerprintStoreCounters.NumFingerprintComputationSkippedSameValueEntryExists);
                return false;
            }
            else
            {
                CreateAndStoreFingerprintStoreEntry(ExecutionFingerprintStore, pip, pipFingerprintKeys, weakFingerprint, strongFingerprintData);
                Counters.IncrementCounter(FingerprintStoreCounters.NumHitEntriesPut);
                return true;
            }
        }

        /// <summary>
        /// Processes a fingerprint computed for cache lookup.
        /// This will put or overwrite an entry in the <see cref="ExecutionFingerprintStore"/>
        /// if two conditions are met:
        /// 1. The fingerprint computed has a strong fingerprint match from the cache.
        /// 2. The fingerprint computed does not already exist with the same value in the fingerprint store.
        /// 
        /// This will put an entry in the <see cref="CacheLookupFingerprintStore"/> for every strong fingerprint cache miss.
        /// </summary>
        private void ProcessFingerprintComputedForCacheLookup(ProcessFingerprintComputationEventData data)
        {
            var maybeStrongFingerprintData = SelectStrongFingerprintComputationData(data);

            if (maybeStrongFingerprintData == null)
            {
                // Weak fingerprint miss, relevant fingerprint information will be recorded at execution time
                Counters.IncrementCounter(FingerprintStoreCounters.NumCacheLookupFingerprintComputationSkipped);
                return;
            }
            
            var strongFingerprintData = maybeStrongFingerprintData.Value;
            if (!strongFingerprintData.Succeeded)
            {
                // Something went wrong when computing the strong fingerprint
                // Don't bother attempting to store or analyze data since the data may be partial and cause failures
                Counters.IncrementCounter(FingerprintStoreCounters.NumCacheLookupFingerprintComputationSkipped);
                return;
            }

            // Maps augmented weak fingerprints, if any, to the original one.
            MapAugmentedWeakFingerprints(data);

            var pip = GetProcess(data.PipId);
            var weakFingerprint = GetOriginalWeakFingerprint(data);

            // Cache hit, update execution fingerprint store entry, if necessary, to match what would have been executed
            if (strongFingerprintData.IsStrongFingerprintHit)
            {
                TryPutExecutionFingerprintStoreEntry(pip, weakFingerprint, maybeStrongFingerprintData.Value, data.SessionId, data.RelatedSessionId);
            }
            // Strong fingerprint cache miss, store the most relevant fingerprint to the cache lookup fingerprint store
            else if (CacheLookupStoreEnabled || CacheMissAnalysisEnabled)
            {
                bool shouldAnalyzeMiss = false;
                
                if (tryGetMoreRelevantStrongFingerprintData(out var relevantStrongFingerprintData))
                {
                    strongFingerprintData = relevantStrongFingerprintData;

                    // Only perform analysis if there is a relevant strong fingerprint data.
                    // Otherwise fall back to the analysis after execution.
                    shouldAnalyzeMiss = true;
                }

                var strongFingerprint = strongFingerprintData.ComputedStrongFingerprint;
                var pipFingerprintKeys = new PipFingerprintKeys(
                    weakFingerprint,
                    strongFingerprint,
                    ContentHashToString(strongFingerprintData.PathSetHash),
                    LoggingContext.Session.Id,
                    LoggingContext.Session.RelatedId);

                FingerprintStoreEntry newEntry = null;

                if (CacheLookupStoreEnabled)
                {
                    // All directory membership fingerprint entries are stored in the ExecutionFingerprintStore as they are computed during the build
                    // Copy any necessary directory membership fingerprint entries to the CacheLookupStore on a need-to-have basis
                    foreach (var input in strongFingerprintData.ObservedInputs)
                    {
                        if (input.PathEntry.DirectoryEnumeration)
                        {
                            var hashKey = ContentHashToString(input.Hash);
                            if (ExecutionFingerprintStore.TryGetContentHashValue(hashKey, out var directoryMembership))
                            {
                                CacheLookupFingerprintStore.PutContentHash(hashKey, directoryMembership);
                            }
                        }
                    }

                    Counters.IncrementCounter(FingerprintStoreCounters.NumCacheLookupFingerprintComputationStored);
                    newEntry = CreateAndStoreFingerprintStoreEntry(CacheLookupFingerprintStore, pip, pipFingerprintKeys, weakFingerprint, strongFingerprintData, cacheWeakFingerprintSerialization: true);
                }

                if (shouldAnalyzeMiss)
                {
                    newEntry ??= CreateFingerprintStoreEntry(pip, pipFingerprintKeys, weakFingerprint, strongFingerprintData, cacheWeakFingerprintSerialization: true);

                    // Strong fingerprint misses need to be analyzed during cache-lookup to get a precise reason.
                    RuntimeCacheMissAnalyzer?.AnalyzeForCacheLookup(newEntry, pip);
                }
            }

            // Try to get more relevant strong fingerprint data based on previous fingerprint store.
            // The fingerprint is relevant if it has the same weak fingerprint and path set hash.
            // Find the strong fingerprint from the cache that matches the path set stored in the previous fingerprint store.
            bool tryGetMoreRelevantStrongFingerprintData(out ProcessStrongFingerprintComputationData sFpData)
            {
                sFpData = default;

                if (!CacheMissAnalysisEnabled)
                {
                    // If cache miss analysis is not enabled, then there is no previous fingerprint store.
                    return false;
                }

                // Look up the previous fingerprint store, and consider relevant strong fingerprint data if it comes from the same weak fingerprint.
                if (RuntimeCacheMissAnalyzer.PreviousFingerprintStore.TryGetPipFingerprintKeys(pip.FormattedSemiStableHash, out var fpKeys)
                    && fpKeys.WeakFingerprint == weakFingerprint.ToString())
                {
                    foreach (var sFpComputation in data.StrongFingerprintComputations)
                    {
                        // During cache look-up, we analyze path set, but never say that the cache miss is due to path set mismatched.
                        // Thus, for more relevant strong fingeprint data, we find the one that has a matching path set.
                        // Ignore the ones with augmented weak fingerprint because either they are part of publishing the augmented weak fingeprints (not used during cache look-up)
                        // or theiry associated strong fingerprint is just a marker.
                        if (sFpComputation.Succeeded
                            && !sFpComputation.AugmentedWeakFingerprint.HasValue
                            && fpKeys.FormattedPathSetHash == ContentHashToString(sFpComputation.PathSetHash))
                        {
                            sFpData = sFpComputation;
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Processes a fingerprint computed for execution. This will always put or overwrite an entry in the 
        /// fingerprint store.
        /// </summary>
        private void ProcessFingerprintComputedForExecution(ProcessFingerprintComputationEventData data)
        {
            m_fingerprintComputedForExecution = true;

            var maybeStrongFingerprintData = SelectStrongFingerprintComputationData(data);
            FingerprintStoreEntry newEntry = null;
            Process pip = GetProcess(data.PipId);

            if (data.Kind == FingerprintComputationKind.ExecutionNotCacheable || maybeStrongFingerprintData == null)
            {
                // If an executed pip doesn't have a fingerprint computation or is a non cacheable pip, don't put it in the fingerprint store
                Counters.IncrementCounter(FingerprintStoreCounters.NumFingerprintComputationSkippedNonCacheablePip);
            }
            else
            {
                var strongFingerprintData = maybeStrongFingerprintData.Value;
                var weakFingerprint = GetOriginalWeakFingerprint(data);
                var strongFingerprint = strongFingerprintData.ComputedStrongFingerprint;
                var pipFingerprintKeys = new PipFingerprintKeys(weakFingerprint, strongFingerprint, ContentHashToString(strongFingerprintData.PathSetHash), LoggingContext.Session.Id, LoggingContext.Session.RelatedId);
                newEntry = CreateAndStoreFingerprintStoreEntry(ExecutionFingerprintStore, pip, pipFingerprintKeys, weakFingerprint, strongFingerprintData);
            }

            RuntimeCacheMissAnalyzer?.AnalyzeForExecution(newEntry, pip);
        }

        /// <summary>
        /// Stores fingerprint computation information once per pip:
        /// If cache hit, store info for the fingerprint match calculated during cache lookup.
        /// If cache miss, store info for the fingerprint calculated at execution time.
        /// 
        /// Adds entries to the fingerprint store for:
        /// { pip semistable hash : weak and strong fingerprint hashes }
        /// { weak fingerprint hash : weak fingerprint inputs }
        /// { strong fingerprint hash : strong fingerprint inputs }
        /// { path set hash : path set inputs }
        /// </summary>
        public override void ProcessFingerprintComputed(ProcessFingerprintComputationEventData data)
        {
            if (ExecutionFingerprintStore.Disabled)
            {
                return;
            }

            if (data.Kind == FingerprintComputationKind.ExecutionFailed)
            {
                return;
            }

            EnqueueAfterCredentialScan(data.PipId, () => ProcessFingerprintComputationData(data));
        }

        /// <summary>
        /// Aggregate a list of the pip cache misses to write to the store at the end of the build.
        /// </summary>
        public override void PipCacheMiss(PipCacheMissEventData data)
        {
            if (ExecutionFingerprintStore.Disabled)
            {
                return;
            }

            EnqueueAfterCredentialScan(data.PipId, () => ProcessCacheMissData(data));
        }

        /// <summary>
        /// Enqueues a pip's event once the credential scan of its environment approves it, and drops it otherwise.
        /// </summary>
        /// <remarks>
        /// Pips do not wait for their scan, so an event can arrive while the scan is pending. Such events are held back
        /// in a per-pip queue, in arrival order, and the whole queue is released when the scan completes; only pips with
        /// a pending scan are tracked. The backlog is bounded by <see cref="MaxPipsAwaitingCredentialScan"/>: events of
        /// pips beyond that bound are dropped and counted.
        /// Events of the same pip are expected to arrive sequentially.
        /// </remarks>
        private void EnqueueAfterCredentialScan(PipId pipId, Action action)
        {
            var scan = GetProcess(pipId).CredentialScanCompletion;

            // Without held events for the pip, all its earlier events were already queued, so a completed scan needs no lock.
            if (scan.IsCompleted && !m_eventsAwaitingCredentialScan.ContainsKey(pipId))
            {
                if (IsApproved(scan))
                {
                    m_fingerprintStoreEventProcessor.Enqueue(pipId, action);
                }

                return;
            }

            lock (m_eventsAwaitingCredentialScanLock)
            {
                if (m_eventsAwaitingCredentialScanClosed)
                {
                    m_eventsDroppedAwaitingCredentialScan++;
                    return;
                }

                if (m_eventsAwaitingCredentialScan.TryGetValue(pipId, out var pending))
                {
                    // The scan may have completed, but the release has not run yet: keep the event behind the held ones.
                    pending.Events.Add(action);
                    return;
                }

                // The held events were released after the check above.
                if (scan.IsCompleted)
                {
                    if (IsApproved(scan))
                    {
                        m_fingerprintStoreEventProcessor.Enqueue(pipId, action);
                    }

                    return;
                }

                if (m_eventsAwaitingCredentialScan.Count >= m_maxPipsAwaitingCredentialScan)
                {
                    m_eventsDroppedAwaitingCredentialScan++;
                    return;
                }

                pending = (s_eventsAwaitingCredentialScanPool.GetInstance().Instance, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                pending.Events.Add(action);
                m_eventsAwaitingCredentialScan[pipId] = pending;
            }

            // Registered outside the lock: if the scan completed meanwhile, the release runs inline.
            scan.ContinueWith(
                _ => ReleaseEventsAwaitingCredentialScan(pipId, scan),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Queues all the held events of a pip whose scan approved it, or discards them otherwise, and returns the list to the pool.
        /// </summary>
        private void ReleaseEventsAwaitingCredentialScan(PipId pipId, Task<CredentialScanOutcome> scan)
        {
            (List<Action> Events, TaskCompletionSource<bool> Released) pending;
            lock (m_eventsAwaitingCredentialScanLock)
            {
                m_eventsAwaitingCredentialScan.TryRemove(pipId, out pending);

                // After shutdown stops waiting, the held events were already counted as dropped and the processor may be completed.
                if (!m_eventsAwaitingCredentialScanClosed && IsApproved(scan))
                {
                    foreach (var action in pending.Events)
                    {
                        m_fingerprintStoreEventProcessor.Enqueue(pipId, action);
                    }
                }
            }

            s_eventsAwaitingCredentialScanPool.PutInstance(pending.Events);
            pending.Released.SetResult(true);
        }

        /// <summary>
        /// Only a successful scan allows a pip's events to be stored.
        /// </summary>
        private static bool IsApproved(Task<CredentialScanOutcome> credentialScan) =>
            credentialScan.Status == TaskStatus.RanToCompletion && credentialScan.Result == CredentialScanOutcome.Succeeded;

        private void ProcessFingerprintComputationData(ProcessFingerprintComputationEventData data)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.FingerprintStoreLoggingTime))
            {
                Counters.IncrementCounter(FingerprintStoreCounters.NumFingerprintComputationEvents);
                if (data.Kind == FingerprintComputationKind.CacheCheck)
                {
                    ProcessFingerprintComputedForCacheLookup(data);
                }
                else
                {
                    ProcessFingerprintComputedForExecution(data);
                }
            }
        }

        private void ProcessCacheMissData(PipCacheMissEventData data)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.FingerprintStoreLoggingTime))
            {
                var cacheMissInfo = new PipCacheMissInfo
                {
                    PipId = data.PipId,
                    CacheMissType = data.CacheMissType,
                    MissedOutputs = data.MissedOutputs,
                };

                m_pipCacheMissesQueue.Enqueue(cacheMissInfo);
                RuntimeCacheMissAnalyzer?.AddCacheMiss(cacheMissInfo);
            }
        }

        /// <summary>
        /// Checks if an entry for the pip with the same fingerprints already exists in the store.
        /// </summary>
        private bool SameValueEntryExists(FingerprintStore fingerprintStore, Process pip, PipFingerprintKeys newKeys)
        {
            var keyFound = fingerprintStore.TryGetPipFingerprintKeys(pip.FormattedSemiStableHash, out PipFingerprintKeys oldKeys);
            return keyFound 
                && oldKeys.WeakFingerprint == newKeys.WeakFingerprint
                && oldKeys.StrongFingerprint == newKeys.StrongFingerprint;
        }

        /// <summary>
        /// Updates the pip unique output hash entry in the fingerprint store to match the pip in the current build.
        /// 
        /// The pip unique output hash is more stable that the pip formatted semi stable hash. If it can be computed
        /// and does not already exist, store an entry to act as the primary lookup key.
        /// </summary>
        private void UpdateOrStorePipUniqueOutputHashEntry(FingerprintStore fingerprintStore, Process pip)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.UpdateOrStorePipUniqueOutputHashEntryTime))
            {
                Counters.IncrementCounter(FingerprintStoreCounters.ComputePipUniqueOutputHashCount);
                bool outputHashComputed;
                long outputHash;
                using (Counters.StartStopwatch(FingerprintStoreCounters.ComputePipUniqueOutputHashTime))
                {
                    outputHashComputed = pip.TryComputePipUniqueOutputHash(m_context.PathTable, out outputHash, PipContentFingerprinter.PathExpander);
                }

                if (outputHashComputed)
                {
                    var entryExists = fingerprintStore.TryGetPipUniqueOutputHashValue(outputHash.ToString(), out var oldSemiStableHash);
                    if (!entryExists // missing
                        || (entryExists && oldSemiStableHash != pip.FormattedSemiStableHash)) // out-of-date
                    {
                        Counters.IncrementCounter(FingerprintStoreCounters.NumPipUniqueOutputHashEntriesPut);
                        fingerprintStore.PutPipUniqueOutputHash(outputHash, pip.FormattedSemiStableHash);
                    }
                }
                else
                {
                    Counters.IncrementCounter(FingerprintStoreCounters.NumPipUniqueOutputHashesUnavailable);
                }
            }
        }

        /// <summary>
        /// Serializes the value to JSON for { weak fingerprint hash : weak fingerprint inputs }.
        /// </summary>
        private string JsonSerialize(Process pip)
        {
            try
            {
                using (Counters.StartStopwatch(FingerprintStoreCounters.JsonSerializationWeakFingerprintTime))
                {
                    return JsonSerializeHelper((writer) =>
                    {
                        // Use same logic as fingerprint computation
                        PipContentFingerprinter.AddWeakFingerprint(writer, pip);
                    },
                    pathExpander: PipContentFingerprinter.PathExpander);
                }
            }
            catch (OutOfMemoryException)
            {
                // In extreme cases, a pip's definition has been so large it could not be serialized. Log a warning and
                // allow the build to continue
                Logger.Log.FingerprintStoreWarning(LoggingContext, $"Failed to serialize FingerprintStore entry for pip {pip.FormattedSemiStableHash}. Ran out of memory");
                return string.Empty;
            }
        }

        /// <summary>
        /// Serializes the value to JSON for { strong fingerprint hash : strong fingerprint inputs }.
        /// </summary>
        private string JsonSerialize(WeakContentFingerprint weakFingerprint, ContentHash pathSetHash, ReadOnlyArray<ObservedInput> observedInputs)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.JsonSerializationStrongFingerprintContentTime))
            {
                return JsonSerializeHelper((writer) =>
                {
                    // Use same logic as fingerprint computation
                    ObservedInputProcessingResult.AddStrongFingerprintContent(writer, weakFingerprint, pathSetHash, observedInputs);
                });
            }
        }

        /// <summary>
        /// Serializes <see cref="ProcessStrongFingerprintComputationData"/> to JSON, including the path set.
        /// </summary>
        private string JsonSerialize(ProcessStrongFingerprintComputationData data)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.JsonSerializationStrongFingerprintInputTime))
            {
                return JsonSerializeHelper((writer) =>
                {
                    data.WriteFingerprintInputs(writer);
                },
                pathExpander: PipContentFingerprinter.PathExpander);
            }
        }

        /// <summary>
        /// Serializes <see cref="IFingerprintInputCollection"/> to JSON.
        /// </summary>
        private string JsonSerialize(IFingerprintInputCollection data)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.JsonSerializationInputCollectionTime))
            {
                return JsonSerializeHelper((writer) =>
                {
                    data.WriteFingerprintInputs(writer);
                });
            }
        }

        /// <summary>
        /// Hydrates a pip from <see cref="PipId"/>. The pip will still be in-memory at call time.
        /// </summary>
        internal Process GetProcess(PipId pipId) => (Process)m_pipTable.HydratePip(pipId, PipQueryContext.FingerprintStore);

        /// <summary>
        /// Convenience wrapper converting JSON fingerprinting ops to string.
        /// </summary>
        private string JsonSerializeHelper(Action<JsonFingerprinter> fingerprintOps, PathExpander pathExpander = null)
        {
            using (Counters.StartStopwatch(FingerprintStoreCounters.JsonSerializationTime))
            {
                return JsonFingerprinter.CreateJsonString(fingerprintOps, pathTable: m_context.PathTable, pathExpander: pathExpander);
            }
        }

        /// <summary>
        /// Converts a hash to a string. This should be kept in-sync with <see cref="JsonFingerprinter"/> to allow <see cref="FingerprintStore"/> look-ups
        /// using content hashes parsed from JSON.
        /// </summary>
        internal static string ContentHashToString(ContentHash hash) => JsonFingerprinter.ContentHashToString(hash);

        private WeakContentFingerprint GetOriginalWeakFingerprint(ProcessFingerprintComputationEventData data) => 
            m_augmentedWeakFingerprintsToOriginalWeakFingeprints.TryGetValue((data.PipId, data.WeakFingerprint), out var originalWeakFingerprint) 
            ? originalWeakFingerprint
            : data.WeakFingerprint;

        /// <inheritdoc />
        public override void Dispose()
        {
            if (m_disposed)
            {
                return;
            }

            using (Counters.StartStopwatch(FingerprintStoreCounters.FingerprintStoreLoggingTime))
            {
                if (m_runtimeCacheMissAnalyzerTask.Status != TaskStatus.RanToCompletion)
                {
                    Logger.Log.GettingFingerprintStoreTrace(LoggingContext, "FingerprintStore loading took very long, so the build will continue without cache miss results.");

                    // Runtime cache miss anlalysis and adding fingerprint data for the current build are fairly intertwined.
                    // Even if we weren't able to perform runtime cache miss analysis we still want to release the
                    // FingerprintStore processing queue so those events can be written.
                    SetRuntimeCacheMissAnalyzerAndStartProcessing(null);
                }

                // Complete and drain all work from the processing queue
                var drainStopwatch = StopwatchSlim.Start();
                int droppedEvents;
                using (Counters.StartStopwatch(FingerprintStoreCounters.FingerprintStoreAwaitingEventProcessorTime))
                {
                    // Events held back for a pending credential scan are queued (or dropped) once their scan completes.
                    // Held events that are not released in time are dropped, like unprocessed queued events, and both
                    // waits share the drain timeout.
                    Task awaitingCredentialScan;
                    lock (m_eventsAwaitingCredentialScanLock)
                    {
                        awaitingCredentialScan = Task.WhenAll(m_eventsAwaitingCredentialScan.Values.Select(pending => pending.Released.Task));
                    }

                    var drainTimeout = m_configuration.Logging.FingerprintStoreDrainTimeout;
                    if (drainTimeout.HasValue)
                    {
                        awaitingCredentialScan.Wait(drainTimeout.Value);
                    }
                    else
                    {
                        awaitingCredentialScan.Wait();
                    }

                    lock (m_eventsAwaitingCredentialScanLock)
                    {
                        // No held event can be queued after this, so completing the processor below cannot race with one.
                        m_eventsAwaitingCredentialScanClosed = true;
                        droppedEvents = m_eventsDroppedAwaitingCredentialScan + m_eventsAwaitingCredentialScan.Values.Sum(pending => pending.Events.Count);
                    }

                    var remainingTimeout = drainTimeout.HasValue
                        ? TimeSpan.FromTicks(Math.Max(0, (drainTimeout.Value - drainStopwatch.Elapsed).Ticks))
                        : (TimeSpan?)null;
                    droppedEvents += m_fingerprintStoreEventProcessor.Complete(remainingTimeout);
                }

                Counters.AddToCounter(FingerprintStoreCounters.NumFingerprintStoreEventsDropped, droppedEvents);

                Logger.Log.GettingFingerprintStoreTrace(
                    LoggingContext,
                    $"Fingerprint store queue drain completed in {drainStopwatch.Elapsed.TotalMilliseconds:F0} ms. Dropped {droppedEvents} pending events.");

                // Store the ordered pip cache miss list as one blob, after draining so it includes misses of events held for a credential scan.
                ExecutionFingerprintStore.PutCacheMissList(m_pipCacheMissesQueue.ToList());

                // We should first dispose the fingerprintStore in the RunCacheMissAnalyzer
                // because that might be the snapshot version of FingerprintStore
                // in case cache miss analysis is in the local-mode.
                m_runtimeCacheMissAnalyzer?.Dispose();

                // For performance, cancel garbage collect for builds with no cache misses
                if (!m_fingerprintComputedForExecution)
                {
                    ExecutionFingerprintStore.GarbageCollectCancellationToken.Cancel();
                }

                ExecutionFingerprintStore.Dispose();
                CacheLookupFingerprintStore?.Dispose();

                if (!m_configuration.Logging.SaveFingerprintStoreToLogs.GetValueOrDefault())
                {
                    string dirPath = m_configuration.Logging.FingerprintsLogDirectory.ToString(m_context.PathTable);

                    try
                    {
                        FileUtilities.DeleteDirectoryContents(dirPath, true);
                    }
                    catch (BuildXLException ex)
                    {
                        Logger.Log.FingerprintStoreDirectoryDeletionFailed(
                            LoggingContext,
                            dirPath,
                            ex.LogEventMessage);
                    }
                }
            }

            base.Dispose();

            m_disposed = true;
        }

        private class FingerprintStoreEventProcessor
        {
            private readonly ActionBlockSlim<Action>[] m_actionBlocks;

            private bool m_completed = false;
            private bool m_hasStarted = false;

            public FingerprintStoreEventProcessor(int degreeOfParallelism)
            {
                Contract.Requires(degreeOfParallelism > 0);

                // To ensure that events coming from the same pips are processed according to the order when they came,
                // we use N action blocks, all with degree of parallelism 1. Thus, we potentially get parallelism across
                // different pips, but maintain sequential processing within a single pip.
                // This is necessary in particular when the runtime cache miss analyzer is enabled because 
                // we use cachelookup fingerprints to perform cache miss analyzer for strongfingerprint misses.
                m_actionBlocks = new ActionBlockSlim<Action>[degreeOfParallelism];
                for (int i = 0; i < degreeOfParallelism; ++i)
                {
                    // Initially we start each action block with a parallelism of 0 so they are in a paused state.
                    // Processing is started once the RuntimeCacheMissAnalyzer is available via its initialization task completing.
                    m_actionBlocks[i] = ActionBlockSlim.Create<Action>(0, a => a());
                }
            }

            public void StartProcessing()
            {
                lock (m_actionBlocks)
                {
                    if (!m_completed && !m_hasStarted)
                    {
                        foreach (var actionBlock in m_actionBlocks)
                        {
                            actionBlock.IncreaseConcurrencyTo(maxDegreeOfParallelism: 1);
                        }
                        
                        m_hasStarted = true;
                    }
                }
            }

            public void Enqueue(PipId pipId, Action action)
            {
                m_actionBlocks[Math.Abs(pipId.Value % m_actionBlocks.Length)].Post(action);
            }

            public int Complete(TimeSpan? timeout)
            {
                lock (m_actionBlocks)
                {
                    m_completed = true;
                    for (int i = 0; i < m_actionBlocks.Length; ++i)
                    {
                        m_actionBlocks[i].Complete();
                    }

                    var completion = Task.WhenAll(m_actionBlocks.Select(actionBlock => actionBlock.Completion));
                    if (timeout.HasValue && !completion.Wait(timeout.Value))
                    {
                        foreach (var actionBlock in m_actionBlocks)
                        {
                            actionBlock.Complete(cancelPending: true);
                        }
                    }

                    completion.Wait();

                    // Count after active callbacks finish to exclude events dequeued concurrently with cancellation.
                    return m_actionBlocks.Sum(actionBlock => actionBlock.PendingWorkItems);
                }
            }
        }
    }
}
