// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using BuildXL.Cache.ContentStore.UtilitiesCore;
using BuildXL.Pips;
using BuildXL.Pips.Operations;

namespace BuildXL.Scheduler
{
    /// <summary>
    /// Independently samples pip completions and streams bounded telemetry messages without retaining pip objects.
    /// </summary>
    internal sealed class SampledPipPerformanceInformationStore
    {
        private const int MaxSampledBatches = 1;
        private readonly object m_batchLock = new object();
        private readonly Func<double> m_nextRandom;
        private readonly Dictionary<PipResultStatus, int> m_percentages;
        private readonly Action<string> m_emitBatch;
        private readonly PipPerformanceTelemetryBatch m_batch;
        private long m_eligibleCount;
        private long m_selectedCount;
        private long m_reportedCount;
        private long m_oversizedCount;
        private long m_capDroppedCount;
        private long m_messageCount;

        public SampledPipPerformanceInformationStore(
            IReadOnlyDictionary<string, int> percentages, int byteLimit, Action<string> emitBatch, Func<double> nextRandom = null)
        {
            if (!TryCreatePercentages(percentages, out var validatedPercentages, out string error))
            {
                throw new ArgumentException(error, nameof(percentages));
            }

            m_percentages = validatedPercentages;
            if (byteLimit < PipPerformanceTelemetryBatch.EnvelopeBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(byteLimit));
            }

            m_emitBatch = emitBatch ?? throw new ArgumentNullException(nameof(emitBatch));
            m_batch = new PipPerformanceTelemetryBatch(byteLimit);
            m_nextRandom = nextRandom ?? (() => ThreadSafeRandom.Generator.NextDouble());
        }

        public long EligibleCount => Interlocked.Read(ref m_eligibleCount);
        public long SelectedCount => Interlocked.Read(ref m_selectedCount);
        public long ReportedCount => Interlocked.Read(ref m_reportedCount);
        public long OversizedCount => Interlocked.Read(ref m_oversizedCount);
        public long CapDroppedCount => Interlocked.Read(ref m_capDroppedCount);
        public long MessageCount => Interlocked.Read(ref m_messageCount);

        /// <summary>
        /// Validates user settings without throwing so the engine can report configuration errors before scheduling.
        /// </summary>
        public static bool TryValidateConfiguration(IReadOnlyDictionary<string, int> percentages, out string error) =>
            TryCreatePercentages(percentages, out _, out error);

        private static bool TryCreatePercentages(
            IReadOnlyDictionary<string, int> overrides, out Dictionary<PipResultStatus, int> percentages, out string error)
        {
            percentages = null;
            if (overrides == null)
            {
                error = "The outcome sampling percentages must not be null.";
                return false;
            }

            var validated = new Dictionary<PipResultStatus, int>();
            var outcomes = new HashSet<PipResultStatus>();
            foreach (var entry in overrides)
            {
                if (!Enum.TryParse<PipResultStatus>(entry.Key, true, out var outcome) ||
                    !Enum.IsDefined(typeof(PipResultStatus), outcome) ||
                    !string.Equals(entry.Key, outcome.ToString(), StringComparison.OrdinalIgnoreCase) ||
                    !outcomes.Add(outcome))
                {
                    error = "Unknown or duplicate pip sampling outcome: " + entry.Key;
                    return false;
                }

                if (entry.Value < 0 || entry.Value > 100)
                {
                    error = $"The sampling percentage for '{entry.Key}' must be between 0 and 100; got {entry.Value}.";
                    return false;
                }

                validated[outcome] = entry.Value;
            }

            percentages = validated;
            error = null;
            return true;
        }

        /// <summary>
        /// Maps distributed remote process executions that complete with an output-materialization status back to <see cref="PipResultStatus.Succeeded"/>.
        /// </summary>
        public static PipResultStatus GetSamplingOutcome(RunnablePip runnablePip, PipResultStatus status)
        {
            if (runnablePip is ProcessRunnablePip processRunnable &&
                processRunnable.Executed &&
                (status == PipResultStatus.NotMaterialized ||
                 status == PipResultStatus.DeployedFromCache ||
                 status == PipResultStatus.UpToDate))
            {
                return PipResultStatus.Succeeded;
            }

            return status;
        }

        /// <summary>
        /// Selects process completions before allocating or serializing records.
        /// </summary>
        public bool ShouldSample(PipType pipType, PipResultStatus outcome, out int percentage)
        {
            percentage = 0;
            if (pipType != PipType.Process)
            {
                return false;
            }

            Interlocked.Increment(ref m_eligibleCount);
            if (!m_percentages.TryGetValue(outcome, out percentage) || percentage == 0)
            {
                return false;
            }

            if (m_nextRandom() >= percentage / 100.0)
            {
                return false;
            }

            Interlocked.Increment(ref m_selectedCount);
            if (MessageCount >= MaxSampledBatches)
            {
                Interlocked.Increment(ref m_capDroppedCount);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Packs a selected JSON record. Oversized records are counted and cannot prevent later records from being sent.
        /// </summary>
        public void AddSample(byte[] record)
        {
            if (record == null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            lock (m_batchLock)
            {
                if (MessageCount >= MaxSampledBatches)
                {
                    Interlocked.Increment(ref m_capDroppedCount);
                    return;
                }

                if (!m_batch.CanFitInEmptyBatch(record.Length))
                {
                    Interlocked.Increment(ref m_oversizedCount);
                    return;
                }

                if (!m_batch.CanFit(record.Length))
                {
                    FlushBatch();
                    if (MessageCount >= MaxSampledBatches)
                    {
                        Interlocked.Increment(ref m_capDroppedCount);
                        return;
                    }
                }

                m_batch.Add(record);
            }
        }

        /// <summary>
        /// Sends the remaining partial batch after all eligible completions have finished.
        /// </summary>
        public void Flush()
        {
            lock (m_batchLock)
            {
                FlushBatch();
            }
        }

        private void FlushBatch()
        {
            if (m_batch.Count == 0)
            {
                return;
            }

            int recordCount = m_batch.Count;
            m_emitBatch(m_batch.TakeMessage());
            Interlocked.Add(ref m_reportedCount, recordCount);
            Interlocked.Increment(ref m_messageCount);
        }
    }
}
