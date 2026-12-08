// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BuildXL.Pips;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration.Mutable;

namespace BuildXL.Scheduler
{
    /// <summary>
    /// Defines a sorted data structure for the top N Process Pip's performance information needed for logging individual Pip's performance information into telemetry.
    /// Where N = <see cref="LoggingConfiguration.AriaIndividualMessageSizeLimitBytes"/> / <see cref="PerProcessPipMessageSizeBytes"/> * <see cref="LoggingConfiguration.MaxNumPipTelemetryBatches"/>
    /// </summary>
    public class PerProcessPipPerformanceInformationStore
    {
        /// <summary>
        /// Top N Pip performance info for telemetry logging
        /// </summary>
        private readonly ConcurrentBoundedSortedCollection<int, PerProcessPipPerformanceInformation> m_sortedTopPipPerformanceInfo;

        /// <summary>
        /// Specifies the internal max message size to be allowed for each individual message sent to Aria.
        /// </summary>
        private readonly int m_ariaByteLimit;

        /// <summary>
        /// Specifies the max number of batch message to be sent to Telemetry.
        /// </summary>
        private readonly int m_maxNumberOfBatches;

        private readonly ISet<string> m_dimensionKeys;

        /// <summary>
        /// Approximate size of each process pip record.
        /// </summary>
        private const int PerProcessPipMessageSizeBytes = 100;

        /// <summary>
        /// Constructs a sorted data structure of the given capacity to store top pip's performance information.
        /// </summary>
        public PerProcessPipPerformanceInformationStore(int maxNumberOfBatches, int ariaLimitBytes)
            : this(maxNumberOfBatches, ariaLimitBytes, Array.Empty<string>())
        {
        }

        internal PerProcessPipPerformanceInformationStore(int maxNumberOfBatches, int ariaLimitBytes, IEnumerable<string> dimensionKeys)
        {
            m_ariaByteLimit = ariaLimitBytes;
            m_maxNumberOfBatches = maxNumberOfBatches;
            m_dimensionKeys = new HashSet<string>(dimensionKeys, StringComparer.Ordinal);
            // The extra batch compensates for the approximate per-pip size when selecting candidates.
            int capacity = maxNumberOfBatches == 0 ? 0 : (m_ariaByteLimit / PerProcessPipMessageSizeBytes) * (maxNumberOfBatches + 1);
            m_sortedTopPipPerformanceInfo = new ConcurrentBoundedSortedCollection<int, PerProcessPipPerformanceInformation>(capacity,
                Comparer<int>.Create((a, b) => a.CompareTo(b)));  // To keep track of top N pips by execution times. ConcurrentBoundedSortedCollection only works with ascending order since it assumes the minimum is at index 0
        }

        /// <summary>
        /// Returns an array of json strings containing performance information about top N Pips
        /// </summary>
        public string[] GenerateTopPipPerformanceInfoJsonArray()
        {
            var sortedTopPipPerformanceInfo = m_sortedTopPipPerformanceInfo
                                                .Reverse()          // Log highest execution time pips first
                                                .Select(a => a.Value)
                                                .ToArray();

            if (sortedTopPipPerformanceInfo.Length == 0) { 
                return CollectionUtilities.EmptyArray<string>(); 
            }

            // final array of JSON strings to be returned at the end
            var jsonResp = new List<string>();

            var batch = new PipPerformanceTelemetryBatch(m_ariaByteLimit);

            foreach (var pipInfo in sortedTopPipPerformanceInfo)
            {
                byte[] record = SerializeSlowestPip(pipInfo);
                if (!batch.CanFitInEmptyBatch(record.Length))
                {
                    continue;
                }

                if (!batch.CanFit(record.Length))
                {
                    jsonResp.Add(batch.TakeMessage());
                    if (jsonResp.Count == m_maxNumberOfBatches)
                    {
                        return jsonResp.ToArray();
                    }
                }

                batch.Add(record);
            }

            if (batch.Count > 0)
            {
                jsonResp.Add(batch.TakeMessage());
            }

            return jsonResp.ToArray();
        }


        /// <summary>
        /// Serialize Pip's Performance Information into Json Format
        /// </summary>
        public static string SerializePipPerfInfo(PerProcessPipPerformanceInformation perPipInfo) =>
            Encoding.UTF8.GetString(SerializeSlowestPip(perPipInfo));

        private static byte[] SerializeSlowestPip(PerProcessPipPerformanceInformation perPipInfo)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = CreateWriter(buffer);
            var metadata = perPipInfo.Metadata;
            WriteCommonFields(writer, in metadata);
            writer.WriteNumber("PipExecutionMs", perPipInfo.PipExecutionMs);
            writer.WriteNumber("PeakWorkingMemoryMb", perPipInfo.PeakWorkingMemoryMb);
            writer.WriteNumber("IOReadMb", perPipInfo.IOReadMb);
            writer.WriteNumber("IOWriteMb", perPipInfo.IOWriteMb);
            writer.WriteString("ReportingPopulation", "SlowestExecutedSubset");
            writer.WriteNumber("MeasuredPipExecutionMs", perPipInfo.OriginalPipExecutionMs ?? perPipInfo.PipExecutionMs);

            if (perPipInfo.OriginalPipExecutionMs.HasValue)
            {
                writer.WriteNumber("OriginalPipExecutionMs", perPipInfo.OriginalPipExecutionMs.Value);
            }

            return FinishRecord(writer, buffer);
        }

        internal byte[] SerializeSampledPip(RunnablePip runnable, PipResult result, PipResultStatus outcome, int samplingPercentage) =>
            SerializeSampledPip(runnable, result, outcome, samplingPercentage, m_dimensionKeys);

        internal static byte[] SerializeSampledPip(
            RunnablePip runnable, PipResult result, PipResultStatus outcome, int samplingPercentage, ISet<string> dimensionKeys)
        {
            var metadata = PipPerformanceMetadataSnapshot.Capture(runnable, dimensionKeys);
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = CreateWriter(buffer);
            WriteCommonFields(writer, in metadata);
            writer.WriteString("ReportingPopulation", "OutcomeStratifiedPipSample");
            writer.WriteNumber("SamplingPercentage", samplingPercentage);
            writer.WriteString("PipType", runnable.PipType.ToString());
            writer.WriteString("Result", outcome.ToString());
            writer.WriteString("ExecutionLevel", result.PerformanceInfo?.ExecutionLevel.ToString());

            var performance = result.PerformanceInfo;
            if (result.HasExecutionTiming)
            {
                writer.WriteString("ExecutionStart", performance.ExecutionStart);
                writer.WriteString("ExecutionStop", performance.ExecutionStop);
                writer.WriteNumber("PipElapsedMs", (performance.ExecutionStop - performance.ExecutionStart).TotalMilliseconds);
            }
            else
            {
                writer.WriteNull("ExecutionStart");
                writer.WriteNull("ExecutionStop");
                writer.WriteNull("PipElapsedMs");
            }

            if (result.HasProcessCounters && performance is ProcessPipExecutionPerformance processPerformance)
            {
                writer.WriteNumber("WorkerId", processPerformance.WorkerId);
                writer.WriteNumber("PipExecutionMs", processPerformance.ProcessExecutionTime.TotalMilliseconds);
                writer.WriteNumber("MeasuredPipExecutionMs",
                    (processPerformance.OriginalProcessExecutionTime ?? processPerformance.ProcessExecutionTime).TotalMilliseconds);
                writer.WriteNumber("PeakWorkingMemoryMb", processPerformance.MemoryCounters.PeakWorkingSetMb);
                writer.WriteNumber("IOReadMb", processPerformance.IO.ReadCounters.TransferCount / (1024.0 * 1024));
                writer.WriteNumber("IOWriteMb", processPerformance.IO.WriteCounters.TransferCount / (1024.0 * 1024));
                if (processPerformance.OriginalProcessExecutionTime.HasValue)
                {
                    writer.WriteNumber("OriginalPipExecutionMs", processPerformance.OriginalProcessExecutionTime.Value.TotalMilliseconds);
                }
            }
            else
            {
                writer.WriteNull("WorkerId");
                writer.WriteNull("PipExecutionMs");
                writer.WriteNull("MeasuredPipExecutionMs");
                writer.WriteNull("PeakWorkingMemoryMb");
                writer.WriteNull("IOReadMb");
                writer.WriteNull("IOWriteMb");
            }

            return FinishRecord(writer, buffer);
        }

        private static Utf8JsonWriter CreateWriter(IBufferWriter<byte> buffer) =>
            new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        private static byte[] FinishRecord(Utf8JsonWriter writer, ArrayBufferWriter<byte> buffer)
        {
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        private static void WriteCommonFields(Utf8JsonWriter writer, in PipPerformanceMetadataSnapshot metadata)
        {
            writer.WriteStartObject();
            writer.WriteString("PipDescription", metadata.PipDescription);
            writer.WriteStartArray("TelemetryTags");
            foreach (string tag in metadata.TelemetryTags)
            {
                writer.WriteStringValue(tag);
            }

            writer.WriteEndArray();
            writer.WriteNumber("PerPipSchemaVersion", 2);
            writer.WriteNumber("PipId", metadata.PipId);
            WriteNonEmpty(writer, "PipSemiStableHash", Pip.FormatSemiStableHash(metadata.SemiStableHash));
            WriteNonEmpty(writer, "Tool", metadata.Tool);
            WriteNonEmpty(writer, "ToolDescription", metadata.ToolDescription);

            if (metadata.Semaphores.Length > 0)
            {
                writer.WriteStartArray("Semaphores");
                foreach (var semaphore in metadata.Semaphores)
                {
                    writer.WriteStartObject();
                    writer.WriteString("Name", semaphore.Name);
                    writer.WriteNumber("Value", semaphore.Value);
                    writer.WriteNumber("Limit", semaphore.Limit);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            WriteNonEmpty(writer, "ModuleName", metadata.ModuleName);
            WriteNonEmpty(writer, "OutputValue", metadata.OutputValue);
            WriteNonEmpty(writer, "Qualifier", metadata.Qualifier);

            if (metadata.Dimensions != null && metadata.Dimensions.Length > 0)
            {
                writer.WriteStartObject("Dimensions");
                foreach (var dimension in metadata.Dimensions)
                {
                    writer.WriteString(dimension.Key, dimension.Value);
                }

                writer.WriteEndObject();
            }
        }

        private static void WriteNonEmpty(Utf8JsonWriter writer, string field, string value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                writer.WriteString(field, value);
            }
        }

        /// <summary>
        /// Add a Pip into the builds top N pips. 
        /// Will be ignored if it's execution time was lower than the minumum execution time of existing N pips.
        /// </summary>
        public bool AddPip(
            ProcessRunnablePip runnablePip,
            int pipExecutionMs,
            int peakWorkingMemoryMb,
            int ioReadMb,
            int ioWriteMb,
            int? originalPipExecutionMs = null)
        {
            return m_sortedTopPipPerformanceInfo.TryAdd(
                pipExecutionMs,
                (runnablePip, pipExecutionMs, peakWorkingMemoryMb, ioReadMb, ioWriteMb, originalPipExecutionMs, m_dimensionKeys),
                static state => new PerProcessPipPerformanceInformation(
                    state.runnablePip,
                    state.pipExecutionMs,
                    state.peakWorkingMemoryMb,
                    state.ioReadMb,
                    state.ioWriteMb,
                    state.originalPipExecutionMs,
                    state.m_dimensionKeys));
        }
    }

    internal readonly struct PipSemaphoreSnapshot : IEquatable<PipSemaphoreSnapshot>
    {
        public readonly string Name;
        public readonly int Value;
        public readonly int Limit;

        public PipSemaphoreSnapshot(string name, int value, int limit)
        {
            Name = name;
            Value = value;
            Limit = limit;
        }

        public bool Equals(PipSemaphoreSnapshot other) =>
            string.Equals(Name, other.Name, StringComparison.Ordinal) &&
            Value == other.Value &&
            Limit == other.Limit;

        public override bool Equals(object obj) => obj is PipSemaphoreSnapshot other && Equals(other);

        public override int GetHashCode() => (Name?.GetHashCode() ?? 0) ^ Value ^ Limit;
    }

    internal readonly struct PipPerformanceMetadataSnapshot : IEquatable<PipPerformanceMetadataSnapshot>
    {
        public readonly string PipDescription;
        public readonly string[] TelemetryTags;
        public readonly uint PipId;
        public readonly long SemiStableHash;
        public readonly string Tool;
        public readonly string ToolDescription;
        public readonly PipSemaphoreSnapshot[] Semaphores;
        public readonly string ModuleName;
        public readonly string OutputValue;
        public readonly string Qualifier;
        public readonly KeyValuePair<string, string>[] Dimensions;

        private PipPerformanceMetadataSnapshot(
            string pipDescription,
            string[] telemetryTags,
            uint pipId,
            long semiStableHash,
            string tool,
            string toolDescription,
            PipSemaphoreSnapshot[] semaphores,
            string moduleName,
            string outputValue,
            string qualifier,
            KeyValuePair<string, string>[] dimensions)
        {
            PipDescription = pipDescription;
            TelemetryTags = telemetryTags;
            PipId = pipId;
            SemiStableHash = semiStableHash;
            Tool = tool;
            ToolDescription = toolDescription;
            Semaphores = semaphores;
            ModuleName = moduleName;
            OutputValue = outputValue;
            Qualifier = qualifier;
            Dimensions = dimensions;
        }

        /// <summary>
        /// Snapshots telemetry metadata without retaining <see cref="RunnablePip"/>, <see cref="Pip"/>, or execution-result payloads.
        /// </summary>
        public static PipPerformanceMetadataSnapshot Capture(RunnablePip runnable, ISet<string> dimensionKeys)
        {
            var context = runnable.Environment.Context;
            var stringTable = context.StringTable;
            var pip = runnable.Pip;

            List<string> telemetryTagsList = null;
            Dictionary<string, string> dimensionsMap = null;
            bool collectDimensions = dimensionKeys != null && dimensionKeys.Count > 0;
            if (pip.Tags.IsValid && pip.Tags.Length > 0)
            {
                foreach (StringId tagId in pip.Tags)
                {
                    string tag = tagId.ToString(stringTable);
                    if (tag.StartsWith(PipCountersByTelemetryTag.DefaultTelemetryTagPrefix))
                    {
                        if (telemetryTagsList == null)
                        {
                            telemetryTagsList = new List<string>();
                        }

                        telemetryTagsList.Add(tag);
                    }

                    if (collectDimensions)
                    {
                        PipPerformanceDimensions.AddTag(ref dimensionsMap, tag, dimensionKeys);
                    }
                }
            }

            string tool = null;
            string toolDescription = null;
            PipSemaphoreSnapshot[] semaphores = CollectionUtilities.EmptyArray<PipSemaphoreSnapshot>();
            var process = (runnable as ProcessRunnablePip)?.Process;
            if (process != null)
            {
                tool = process.GetToolName(context.PathTable).ToString(stringTable);
                if (process.ToolDescription.IsValid)
                {
                    toolDescription = process.ToolDescription.ToString(stringTable);
                }

                if (process.Semaphores.Length > 0)
                {
                    semaphores = new PipSemaphoreSnapshot[process.Semaphores.Length];
                    for (int i = 0; i < process.Semaphores.Length; i++)
                    {
                        var semaphore = process.Semaphores[i];
                        semaphores[i] = new PipSemaphoreSnapshot(
                            semaphore.Name.ToString(stringTable),
                            semaphore.Value,
                            semaphore.Limit);
                    }
                }
            }

            string moduleName = null;
            string outputValue = null;
            string qualifier = null;
            var provenance = pip.Provenance;
            if (provenance != null)
            {
                if (provenance.ModuleName.IsValid)
                {
                    moduleName = provenance.ModuleName.ToString(stringTable);
                }

                if (provenance.OutputValueSymbol.IsValid && context.SymbolTable != null)
                {
                    outputValue = provenance.OutputValueSymbol.ToString(context.SymbolTable);
                }

                if (provenance.QualifierId.IsValid)
                {
                    qualifier = context.QualifierTable.GetCanonicalDisplayString(provenance.QualifierId);
                }
            }

            return new PipPerformanceMetadataSnapshot(
                runnable.Description,
                telemetryTagsList != null ? telemetryTagsList.ToArray() : CollectionUtilities.EmptyArray<string>(),
                runnable.PipId.Value,
                pip.SemiStableHash,
                tool,
                toolDescription,
                semaphores,
                moduleName,
                outputValue,
                qualifier,
                PipPerformanceDimensions.ToEntries(dimensionsMap));
        }

        public bool Equals(PipPerformanceMetadataSnapshot other) =>
            PipDescription == other.PipDescription &&
            TelemetryTags.SequenceEqual(other.TelemetryTags) &&
            PipId == other.PipId &&
            SemiStableHash == other.SemiStableHash &&
            Tool == other.Tool &&
            ToolDescription == other.ToolDescription &&
            Semaphores.SequenceEqual(other.Semaphores) &&
            ModuleName == other.ModuleName &&
            OutputValue == other.OutputValue &&
            Qualifier == other.Qualifier &&
            DimensionsEqual(Dimensions, other.Dimensions);

        public override bool Equals(object obj) => obj is PipPerformanceMetadataSnapshot other && Equals(other);

        public override int GetHashCode() =>
            (PipDescription?.GetHashCode() ?? 0) ^
            TelemetryTags.GetHashCode() ^
            PipId.GetHashCode() ^
            SemiStableHash.GetHashCode();

        private static bool DimensionsEqual(KeyValuePair<string, string>[] left, KeyValuePair<string, string>[] right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null || left.Length != right.Length)
            {
                return false;
            }

            for (int i = 0; i < left.Length; i++)
            {
                if (!string.Equals(left[i].Key, right[i].Key, StringComparison.Ordinal) ||
                    !string.Equals(left[i].Value, right[i].Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Defines the information needed for logging individual Process Pip's performance information into telemetry.
    /// </summary>
    public class PerProcessPipPerformanceInformation
    {
        internal PipPerformanceMetadataSnapshot Metadata { get; }

        /// <summary>
        /// Process Pip's Description
        /// </summary>
        public string PipDescription => Metadata.PipDescription;

        /// <summary>
        /// Pip level filtering tags
        /// </summary>
        public string[] TelemetryTags => Metadata.TelemetryTags;

        /// <summary>
        /// Difference between Pip's start time and end time in ms 
        /// </summary>
        public int PipExecutionMs { get; }

        /// <summary>
        /// The originally measured execution time in ms when <see cref="PipExecutionMs"/> was injected via a '##bxl[runtimeSecs]' hint;
        /// <c>null</c> when no injection occurred (in which case <see cref="PipExecutionMs"/> is already the measured value).
        /// </summary>
        public int? OriginalPipExecutionMs { get; }

        /// <summary>
        /// Peak Working Set utilization by Pip in Mb
        /// </summary>
        public int PeakWorkingMemoryMb { get; }

        /// <summary>
        /// IO read operations in Mb
        /// </summary>
        public int IOReadMb { get; }

        /// <summary>
        /// IO write operations in Mb
        /// </summary>
        public int IOWriteMb { get; }

        /// <nodoc/>
        public PerProcessPipPerformanceInformation(
            ProcessRunnablePip runnablePip,
            int pipExecutionMs,
            int peakWorkingMemoryMb,
            int ioReadMb,
            int ioWriteMb,
            int? originalPipExecutionMs = null)
            : this(runnablePip, pipExecutionMs, peakWorkingMemoryMb, ioReadMb, ioWriteMb, originalPipExecutionMs, dimensionKeys: null)
        {
        }

        internal PerProcessPipPerformanceInformation(
            ProcessRunnablePip runnablePip,
            int pipExecutionMs,
            int peakWorkingMemoryMb,
            int ioReadMb,
            int ioWriteMb,
            int? originalPipExecutionMs,
            ISet<string> dimensionKeys)
        {
            // Snapshot metadata without retaining the runnable pip or serializing JSON under the collection lock.
            Metadata = PipPerformanceMetadataSnapshot.Capture(runnablePip, dimensionKeys);
            PipExecutionMs = pipExecutionMs;
            OriginalPipExecutionMs = originalPipExecutionMs;
            PeakWorkingMemoryMb = peakWorkingMemoryMb;
            IOReadMb = ioReadMb;
            IOWriteMb = ioWriteMb;
        }

        /// <nodoc/>
        public override bool Equals(object obj)
        {
            if (obj == null || !(obj is PerProcessPipPerformanceInformation))
            {
                return false;
            }

            var pipInfo = ((PerProcessPipPerformanceInformation)obj);
            return  Metadata.Equals(pipInfo.Metadata) &&
                    (PipExecutionMs == pipInfo.PipExecutionMs) &&
                    (OriginalPipExecutionMs == pipInfo.OriginalPipExecutionMs) &&
                    (PeakWorkingMemoryMb == pipInfo.PeakWorkingMemoryMb) &&
                    (IOReadMb == pipInfo.IOReadMb) &&
                    (IOWriteMb == pipInfo.IOWriteMb);
        }

        /// <nodoc/>
        public override int GetHashCode()
        {
            return  PipDescription.GetHashCode() ^
                    TelemetryTags.GetHashCode() ^
                    PipExecutionMs.GetHashCode() ^
                    OriginalPipExecutionMs.GetHashCode() ^
                    PeakWorkingMemoryMb.GetHashCode() ^
                    IOReadMb.GetHashCode() ^
                    IOWriteMb.GetHashCode();
        }
    }
}