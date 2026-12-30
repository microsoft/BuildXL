// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Core;

namespace BuildXL.Pips.Graph
{
    public sealed partial class PipGraph
    {
        /// <summary>
        /// Dynamic scheduler view over the mutable pip graph.
        /// </summary>
        public partial class Builder : IDynamicGraph
        {
            private readonly object m_dynamicLifetimeLock = new object();
            private readonly TaskCompletionSource<bool> m_dynamicGraphCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private bool m_frontendEvaluationComplete;
            private int m_pendingDynamicAdmissions;
            private int m_dynamicPipCreators;

            private readonly Lazy<Channel<PipId>> m_pipAdmissions = new Lazy<Channel<PipId>>(
                () => Channel.CreateUnbounded<PipId>(
                    new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = false,
                        AllowSynchronousContinuations = false,
                    }));

            // Reserves an output directory in the assertion map until its producer is recorded as sealed.
            // Assertion registration rejects this marker; the shared set must never be mutated.
            private static readonly HashSet<FileArtifact> s_dynamicOutputAssertionMarker = new HashSet<FileArtifact>();

            // Pips selected by the filter (including dependencies) and validated to have no output existence assertions.
            // Further existence assertions on these pips are rejected.
            private readonly ConcurrentBigSet<PipId> m_dynamicPipsWithSealedOutputs = new ConcurrentBigSet<PipId>();

            /// <inheritdoc />
            public bool TrySealPipForDynamicScheduling(PipId pipId, out string unsupportedFeature)
            {
                if (m_dynamicPipsWithSealedOutputs.Contains(pipId))
                {
                    unsupportedFeature = null;
                    return true;
                }

                // Do not check assertions here, we are going to do it (thread-safely) in the next step.
                unsupportedFeature = GetUnsupportedDynamicPipFeature(this, pipId, checkExistenceAssertions: false);
                if (unsupportedFeature != null)
                {
                    return false;
                }

                // Assertions can arrive concurrently at any time before a pip is scheduled. Adding a marker for each
                // output directory atomically checks that no assertions exist and blocks new ones until we publish
                // the sealed state. An empty set serves as the marker because legitimate assertion entries are nonempty.
                // This relies on output DirectoryArtifacts being unique per pip and on never sealing the same pip concurrently.
                using var pooledReservedDirectories = Pools.GetDirectoryArtifactList();
                var reservedDirectories = pooledReservedDirectories.Instance;
                try
                {
                    if (GetPipFromPipId(pipId) is Process process)
                    {
                        foreach (var directory in process.DirectoryOutputs)
                        {
                            // An empty set reserves this directory against assertion registration.
                            if (!OutputsUnderOpaqueExistenceAssertions.TryAdd(directory, s_dynamicOutputAssertionMarker))
                            {
                                unsupportedFeature = "output-directory existence assertions";
                                return false;
                            }

                            reservedDirectories.Add(directory);
                        }
                    }

                    m_dynamicPipsWithSealedOutputs.Add(pipId);
                    return true;
                }
                finally
                {
                    // Publish the sealed state before releasing reservations; also unwind partial failures.
                    foreach (var directory in reservedDirectories)
                    {
                        OutputsUnderOpaqueExistenceAssertions.CompareRemove(directory, s_dynamicOutputAssertionMarker);
                    }
                }
            }

            /// <inheritdoc />
            IPipTable IDynamicGraph.PipTable => PipTable;

            /// <inheritdoc />
            SemanticPathExpander IDynamicGraph.SemanticPathExpander => SemanticPathExpander;

            /// <inheritdoc />
            StringId IDynamicGraph.ApiServerMoniker =>
                m_lazyApiServerMoniker.IsValueCreated
                    ? StringId.Create(Context.StringTable, m_lazyApiServerMoniker.Value.Id)
                    : StringId.Invalid;

            /// <inheritdoc />
            public async IAsyncEnumerable<PipId> ReadPipAdmissionsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                Contract.Assert(
                    m_configuration.Engine.UnsafeEnableDynamicGraph,
                    "Pip admissions can only be read when dynamic graph mode is enabled.");

                using var registration = cancellationToken.Register(
                    () => CompletePipAdmissions(new OperationCanceledException(cancellationToken)));
                try
                {
                    await foreach (var pipId in m_pipAdmissions.Value.Reader.ReadAllAsync(cancellationToken))
                    {
                        yield return pipId;
                    }
                }
                finally
                {
                    // Early termination (for example unsupported features) must also release Build's finalization wait.
                    if (!m_dynamicGraphCompletion.Task.IsCompleted)
                    {
                        CompletePipAdmissions(new InvalidOperationException("Dynamic pip admission stopped before graph completion."));
                    }
                }
            }

            /// <inheritdoc />
            public void NotifyPipAdmissionProcessed()
            {
                lock (m_dynamicLifetimeLock)
                {
                    Contract.Assert(m_pendingDynamicAdmissions > 0);
                    m_pendingDynamicAdmissions--;
                    TryCompleteDynamicGraph();
                }
            }

            /// <inheritdoc />
            public void NotifyPipCreatorScheduled()
            {
                lock (m_dynamicLifetimeLock)
                {
                    Contract.Assert(!m_dynamicGraphCompletion.Task.IsCompleted || !m_dynamicGraphCompletion.Task.Result);
                    m_dynamicPipCreators++;
                }
            }

            /// <inheritdoc />
            public void NotifyPipCreatorCompleted()
            {
                lock (m_dynamicLifetimeLock)
                {
                    Contract.Assert(m_dynamicPipCreators > 0);
                    m_dynamicPipCreators--;
                    TryCompleteDynamicGraph();
                }
            }

            /// <inheritdoc />
            public Task<bool> CompleteEvaluationAsync()
            {
                if (!m_configuration.Engine.UnsafeEnableDynamicGraph)
                {
                    return Task.FromResult(true);
                }

                lock (m_dynamicLifetimeLock)
                {
                    m_frontendEvaluationComplete = true;
                    TryCompleteDynamicGraph();
                }

                return m_dynamicGraphCompletion.Task;
            }

            /// <summary>
            /// Completes evaluation and acknowledges queued pip admissions for tests without a running scheduler.
            /// Call before <see cref="Build"/> when constructing a finalized graph for such tests.
            /// Must not be used with a live admission consumer or execution-time pip creators.
            /// </summary>
            public void CompletePipAdmissionsWithoutSchedulerForTests()
            {
                if (!m_configuration.Engine.UnsafeEnableDynamicGraph)
                {
                    return;
                }

                foreach (var pipId in PipTable.StableKeys)
                {
                    if (GetPipFromPipId(pipId) is Process { MayCreatePips: true })
                    {
                        throw new InvalidOperationException("Cannot complete admissions without a scheduler for execution-time pip creators; they require a live mutable graph.");
                    }
                }

                var completion = CompleteEvaluationAsync();
                while (m_pipAdmissions.Value.Reader.TryRead(out _))
                {
                    NotifyPipAdmissionProcessed();
                }

                completion.GetAwaiter().GetResult();
            }

            private void TryCompleteDynamicGraph()
            {
                if (m_frontendEvaluationComplete && m_pendingDynamicAdmissions == 0 && m_dynamicPipCreators == 0)
                {
                    CompletePipAdmissions();
                }
            }

            private void PublishPipAdmission(Pip pip)
            {
                Contract.Requires(pip != null);
                PublishPipAdmission(pip.PipId);
            }

            private void PublishPipAdmission(PipId pipId)
            {
                Contract.Requires(pipId.IsValid);

                if (m_configuration.Engine.UnsafeEnableDynamicGraph &&
                    m_configuration.Engine.Phase.HasFlag(EnginePhases.Execute))
                {
                    lock (m_dynamicLifetimeLock)
                    {
                        if (m_dynamicGraphCompletion.Task.IsCompleted && !m_dynamicGraphCompletion.Task.Result)
                        {
                            throw new OperationCanceledException("Dynamic pip admission was aborted.");
                        }

                        Contract.Assert(!m_dynamicGraphCompletion.Task.IsCompleted, "Cannot publish a pip after graph completion.");
                        m_pendingDynamicAdmissions++;
                        Contract.Assert(m_pipAdmissions.Value.Writer.TryWrite(pipId), "Cannot publish a pip after graph completion.");
                    }
                }
            }

            private void CompletePipAdmissions(Exception failure = null)
            {
                // Make this a no-op if dynamic graph mode is not enabled
                if (m_configuration.Engine.UnsafeEnableDynamicGraph)
                {
                    lock (m_dynamicLifetimeLock)
                    {
                        m_pipAdmissions.Value.Writer.TryComplete(failure);
                        m_dynamicGraphCompletion.TrySetResult(failure == null);
                    }
                }
            }
        }
    }
}
