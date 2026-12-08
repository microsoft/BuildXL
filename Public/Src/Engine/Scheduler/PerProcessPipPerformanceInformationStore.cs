// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration.Mutable;
using Newtonsoft.Json;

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
        private readonly int m_ariaCharLimit;

        /// <summary>
        /// Specifies the max number of batch message to be sent to Telemetry.
        /// </summary>
        private readonly int m_maxNumberOfBatches;

        /// <summary>
        /// Name set to the pip info array inside the final json string.
        /// </summary>
        private const string JsonPerfArrayPropertyName = "TopPipsPerformanceInfo";

        /// <summary>
        /// Approximate size of each process pip message inside the <see cref="JsonPerfArrayPropertyName"/> array
        /// </summary>
        private const int PerProcessPipMessageSizeBytes = 100;

        /// <summary>
        /// Constructs a sorted data structure of the given capacity to store top pip's performance information.
        /// </summary>
        public PerProcessPipPerformanceInformationStore(int maxNumberOfBatches, int ariaLimitBytes)
        {
            m_ariaCharLimit = ariaLimitBytes;
            m_maxNumberOfBatches = maxNumberOfBatches;
            int capacity = maxNumberOfBatches == 0 ? 0 : (m_ariaCharLimit / PerProcessPipMessageSizeBytes) * (maxNumberOfBatches + 1);  // maxNumberOfBatches + 1 avoids reporting fewer pips due to the approximation done by PerPipMessageSizeBytes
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

            var messageJsonPrefix = "{\"" + JsonPerfArrayPropertyName + "\":[";
            var messageJsonSuffix = "]}";

            int firstValidElementIndex = 0;
            string firstValidElement;
            do
            {
                firstValidElement = SerializePipPerfInfo(sortedTopPipPerformanceInfo[firstValidElementIndex]);
                firstValidElementIndex++;
            }
            while (firstValidElement.Length >= m_ariaCharLimit &&
                   firstValidElementIndex < sortedTopPipPerformanceInfo.Length);
            
            if (firstValidElementIndex == sortedTopPipPerformanceInfo.Length &&
                firstValidElement.Length >= m_ariaCharLimit)
            {
                // All values are larger than the telemetry message size limit
                return CollectionUtilities.EmptyArray<string>();
            }

            using var sbPool = Pools.GetStringBuilder();
            var currentMessage = sbPool.Instance;
            currentMessage.Append(messageJsonPrefix)
                .Append(firstValidElement);

            for (var i = firstValidElementIndex; i < sortedTopPipPerformanceInfo.Length && jsonResp.Count < m_maxNumberOfBatches; i++)
            {
                var pipPerfJson = SerializePipPerfInfo(sortedTopPipPerformanceInfo[i]);
                if(pipPerfJson.Length >= m_ariaCharLimit)
                {
                    // Skip pips with large description
                    continue;
                }
                var newMessageLength = currentMessage.Length + 1 + pipPerfJson.Length + messageJsonSuffix.Length;
                if (newMessageLength <= m_ariaCharLimit)
                {
                    // continue current batch
                    currentMessage.Append(",").Append(pipPerfJson);
                }
                else
                {
                    // finish the current batch and start a new one
                    currentMessage.Append(messageJsonSuffix);
                    jsonResp.Add(currentMessage.ToString());
                    currentMessage.Clear();
                    currentMessage.Append(messageJsonPrefix).Append(pipPerfJson);
                }
            }

            if (jsonResp.Count < m_maxNumberOfBatches)
            {
                currentMessage.Append(messageJsonSuffix);
                jsonResp.Add(currentMessage.ToString());
            }

            return jsonResp.ToArray();
        }


        /// <summary>
        /// Serialize Pip's Performance Information into Json Format
        /// </summary>
        public static string SerializePipPerfInfo(PerProcessPipPerformanceInformation perPipInfo)
        {
            var payload = new Dictionary<string, object>
            {
                ["PipDescription"] = perPipInfo.PipDescription,
                ["TelemetryTags"] = perPipInfo.TelemetryTags,
                ["PipExecutionMs"] = perPipInfo.PipExecutionMs,
                ["PeakWorkingMemoryMb"] = perPipInfo.PeakWorkingMemoryMb,
                ["IOReadMb"] = perPipInfo.IOReadMb,
                ["IOWriteMb"] = perPipInfo.IOWriteMb
            };

            // Only emitted when the execution time was injected via a '##bxl[runtimeSecs]' hint, so PipExecutionMs above reflects
            // the injected value while this carries the originally measured one. Kept conditional to avoid bloating every message.
            if (perPipInfo.OriginalPipExecutionMs.HasValue)
            {
                payload["OriginalPipExecutionMs"] = perPipInfo.OriginalPipExecutionMs.Value;
            }

            return JsonConvert.SerializeObject(payload);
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
                (runnablePip, pipExecutionMs, peakWorkingMemoryMb, ioReadMb, ioWriteMb, originalPipExecutionMs),
                static state => new PerProcessPipPerformanceInformation(
                    state.runnablePip,
                    state.pipExecutionMs,
                    state.peakWorkingMemoryMb,
                    state.ioReadMb,
                    state.ioWriteMb,
                    state.originalPipExecutionMs));
        }
    }

    /// <summary>
    /// Defines the information needed for logging individual Process Pip's performance information into telemetry.
    /// </summary>
    public class PerProcessPipPerformanceInformation
    {
        /// <summary>
        /// Process Pip's Description
        /// </summary>
        public string PipDescription { get; }

        /// <summary>
        /// Pip level filtering tags
        /// </summary>
        public string[] TelemetryTags { get; }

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
        {
            // Telemetry must not keep the runnable pip and its execution-result payloads alive.
            PipDescription = runnablePip.Description;
            var stringTable = runnablePip.Environment.Context.StringTable;
            TelemetryTags = runnablePip.Pip.Tags
                .Select(tag => tag.ToString(stringTable))
                .Where(tag => tag.StartsWith(PipCountersByTelemetryTag.DefaultTelemetryTagPrefix))
                .ToArray();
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
            return  (PipDescription == pipInfo.PipDescription) &&
                    TelemetryTags.SequenceEqual(pipInfo.TelemetryTags) &&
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