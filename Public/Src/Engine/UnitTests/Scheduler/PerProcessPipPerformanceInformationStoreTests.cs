// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BuildXL.Native.IO;
using BuildXL.Pips;
using BuildXL.Pips.Operations;
using BuildXL.Scheduler;
using BuildXL.Scheduler.Tracing;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Instrumentation.Common;
using Newtonsoft.Json;
using Test.BuildXL.Processes;
using Test.BuildXL.Scheduler.Utils;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Scheduler
{
    public class PerProcessPipPerformanceInformationStoreTests : TemporaryStorageTestBase
    {
        private PerProcessPipPerformanceInformationStore m_perPipPerformanceInformationStore;
        private readonly BuildXLContext m_context;
        private readonly CommandLineConfiguration m_configuration;
        private readonly LoggingContext m_loggingContext;
        private readonly int m_individualPipInfoStringLength;
        private readonly IPipExecutionEnvironment m_executionEnvironment;
        private readonly Hashtable m_runnablePips;
        private const int MaxNumPipTelemetryBatches = 10;

        public PerProcessPipPerformanceInformationStoreTests(ITestOutputHelper output)
            : base(output)
        {
            m_context = BuildXLContext.CreateInstanceForTesting();
            m_loggingContext = CreateLoggingContextForTest();
            m_configuration = ConfigurationHelpers.GetDefaultForTesting(m_context.PathTable, AbsolutePath.Create(m_context.PathTable, Path.Combine(TemporaryDirectory, "config.ds")));
            m_perPipPerformanceInformationStore = new PerProcessPipPerformanceInformationStore(MaxNumPipTelemetryBatches, m_configuration.Logging.AriaIndividualMessageSizeLimitBytes);
            m_runnablePips = new Hashtable();

            var pipTable = new PipTable(
                    m_context.PathTable,
                    m_context.SymbolTable,
                    initialBufferSize: 1024,
                    maxDegreeOfParallelism: (Environment.ProcessorCount + 2) / 3,
                    debug: false);
            m_executionEnvironment = new DummyPipExecutionEnvironment(m_loggingContext, m_context, m_configuration, pipTable: pipTable);

            m_individualPipInfoStringLength = PerProcessPipPerformanceInformationStore.SerializePipPerfInfo(
                GeneratePipInfoWithRunnablePipAndIndex(CreateSamplePip(0), 0)).Length;
        }

        [Fact]
        public void TestZeroCapacityPerPipPerformanceInformation()
        {
            var perPipPerformanceInformationStore = new PerProcessPipPerformanceInformationStore(0, m_configuration.Logging.AriaIndividualMessageSizeLimitBytes);
            perPipPerformanceInformationStore.AddPip(null, 1, 1, 1, 1);
            var resp = perPipPerformanceInformationStore.GenerateTopPipPerformanceInfoJsonArray();
            Assert.Equal(0, resp.Length);
            var perfArr = AssertMessageSizesAndParseJsonArray(resp);
            Assert.Equal(0, perfArr.Length);
        }

        [Fact]
        public void TestEmptyPerPipPerformanceInformation()
        {
            var resp = m_perPipPerformanceInformationStore.GenerateTopPipPerformanceInfoJsonArray();
            Assert.Equal(0, resp.Length);
            var perfArr = AssertMessageSizesAndParseJsonArray(resp);
            Assert.Equal(0, perfArr.Length);
        }

        [Fact]
        public void TestSinglePerPipPerformanceInformation()
        {
            m_perPipPerformanceInformationStore.AddPip(CreateSamplePip(1), 1, 1, 1, 1);
            var resp = m_perPipPerformanceInformationStore.GenerateTopPipPerformanceInfoJsonArray();
            Assert.Equal(1, resp.Length);
            VerifyMultiplePips(AssertMessageSizesAndParseJsonArray(resp));
        }

        [Fact]
        public void TestMultipleBatchOfPipPerformanceInformation()
        {
            m_configuration.Logging.MaxNumPipTelemetryBatches = 4;
            m_perPipPerformanceInformationStore = new PerProcessPipPerformanceInformationStore(m_configuration.Logging.MaxNumPipTelemetryBatches, m_configuration.Logging.AriaIndividualMessageSizeLimitBytes);
            AddMultiplePips(200000);
            var resp = m_perPipPerformanceInformationStore.GenerateTopPipPerformanceInfoJsonArray();
            Assert.Equal(4, resp.Length);
            VerifyMultiplePips(AssertMessageSizesAndParseJsonArray(resp));
        }

        [Fact]
        public void TestSmallerBatchsOfPipPerformanceInformation()
        {
            m_configuration.Logging.AriaIndividualMessageSizeLimitBytes = m_individualPipInfoStringLength * 4;
            m_configuration.Logging.MaxNumPipTelemetryBatches = 10;
            m_perPipPerformanceInformationStore = new PerProcessPipPerformanceInformationStore(m_configuration.Logging.MaxNumPipTelemetryBatches, m_configuration.Logging.AriaIndividualMessageSizeLimitBytes);
            AddMultiplePips(100000);
            var resp = m_perPipPerformanceInformationStore.GenerateTopPipPerformanceInfoJsonArray();
            Assert.Equal(10, resp.Length);
            VerifyMultiplePips(AssertMessageSizesAndParseJsonArray(resp));
        }

        [Fact]
        public void TestLargeDescPipPerformanceInformation()
        {
            m_configuration.Logging.AriaIndividualMessageSizeLimitBytes = m_individualPipInfoStringLength - 1;
            m_perPipPerformanceInformationStore = new PerProcessPipPerformanceInformationStore(m_configuration.Logging.MaxNumPipTelemetryBatches, m_configuration.Logging.AriaIndividualMessageSizeLimitBytes);
            AddMultiplePips(100);
            var resp = m_perPipPerformanceInformationStore.GenerateTopPipPerformanceInfoJsonArray();
            Assert.Equal(0, resp.Length);
            VerifyMultiplePips(AssertMessageSizesAndParseJsonArray(resp));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(123)]
        public void TelemetryDoesNotRetainRunnablePip(int? originalPipExecutionMs)
        {
            var store = new PerProcessPipPerformanceInformationStore(
                MaxNumPipTelemetryBatches,
                m_configuration.Logging.AriaIndividualMessageSizeLimitBytes,
                new[] { "component" });
            var runnableReference = AddPipAndReleaseRunnable(store, originalPipExecutionMs, out string expectedJson);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(runnableReference.IsAlive);
            var payload = Assert.Single(AssertMessageSizesAndParseJsonArray(
                store.GenerateTopPipPerformanceInfoJsonArray()));
            JsonObject payloadNode = JsonNode.Parse(payload).AsObject();
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedJson), payloadNode));
            Assert.Equal("tool.exe", payloadNode["Tool"].GetValue<string>());
            Assert.False(string.IsNullOrEmpty(payloadNode["PipSemiStableHash"].GetValue<string>()));
            Assert.Equal("snapshot", payloadNode["Dimensions"]["component"].GetValue<string>());
            GC.KeepAlive(store);
        }

        [Fact]
        public void RejectedPipsDoNotCreateSnapshots()
        {
            var store = new PerProcessPipPerformanceInformationStore(maxNumberOfBatches: 1, ariaLimitBytes: 100);
            Assert.True(store.AddPip(CreateSamplePip(1), 10, 1, 1, 1));
            Assert.True(store.AddPip(CreateSamplePip(2), 20, 2, 2, 2));

            Assert.False(store.AddPip(null, 5, 0, 0, 0));
            Assert.False(store.AddPip(null, 10, 0, 0, 0));
            Assert.False(store.AddPip(null, 20, 0, 0, 0));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WeakReference AddPipAndReleaseRunnable(
            PerProcessPipPerformanceInformationStore store,
            int? originalPipExecutionMs,
            out string expectedJson)
        {
            string telemetryTag = PipCountersByTelemetryTag.DefaultTelemetryTagPrefix + "snapshot";
            var runnablePip = CreateSamplePip(1, new[] { "unrelated", telemetryTag, "component:snapshot" });
            expectedJson = PerProcessPipPerformanceInformationStore.SerializePipPerfInfo(
                new PerProcessPipPerformanceInformation(
                    runnablePip,
                    1,
                    2,
                    3,
                    4,
                    originalPipExecutionMs,
                    new HashSet<string>(StringComparer.Ordinal) { "component" }));
            Assert.True(store.AddPip(runnablePip, 1, 2, 3, 4, originalPipExecutionMs));
            m_runnablePips.Remove(1);
            return new WeakReference(runnablePip);
        }

        [Fact]
        public void ExpandedPayloadRetainsExistingFieldsAndProjectsConfiguredDimensions()
        {
            var runnable = CreateSamplePip(1, new[]
            {
                "component:library_core", "stage:compile", "private:do-not-project", "telemetry:staticNMake",
            });
            var info = new PerProcessPipPerformanceInformation(runnable, 1, 1, 1, 1);
            var store = new PerProcessPipPerformanceInformationStore(1, 8192, new[] { "component", "stage", "missing" });
            store.AddPip(runnable, 1, 1, 1, 1);
            JsonObject payload = Assert.Single(
                JsonNode.Parse(Assert.Single(store.GenerateTopPipPerformanceInfoJsonArray()))["TopPipsPerformanceInfo"].AsArray()).AsObject();

            Assert.Equal(info.PipDescription, payload["PipDescription"].GetValue<string>());
            Assert.Equal(1, payload["PipExecutionMs"].GetValue<int>());
            Assert.Equal("telemetry:staticNMake", payload["TelemetryTags"][0].GetValue<string>());
            JsonObject dimensions = Assert.IsType<JsonObject>(payload["Dimensions"]);
            Assert.Equal(2, dimensions.Count);
            Assert.Equal("library_core", dimensions["component"].GetValue<string>());
            Assert.Equal("compile", dimensions["stage"].GetValue<string>());
            Assert.False(JsonNode.Parse(PerProcessPipPerformanceInformationStore.SerializePipPerfInfo(info)).AsObject().ContainsKey("Dimensions"));
            Assert.False(payload.ContainsKey("DescriptionCategory"));
            Assert.Equal("tool.exe", payload["Tool"].GetValue<string>());
            Assert.Equal("SlowestExecutedSubset", payload["ReportingPopulation"].GetValue<string>());
            Assert.False(payload.ContainsKey("Semaphores"));

            JsonObject sample = ParseSample(runnable, PipResult.CreateWithPointPerformanceInfo(PipResultStatus.Succeeded),
                new HashSet<string>(StringComparer.Ordinal) { "component", "stage", "missing" });
            Assert.True(JsonNode.DeepEquals(dimensions, sample["Dimensions"]));
        }

        [Fact]
        public void ExpandedUnicodeRecordsRespectTheExistingByteLimit()
        {
            var unicode = CreateSamplePip(1, new[]
            {
                "component:" + new string('\u4e00', 250),
            });
            var sizingStore = new PerProcessPipPerformanceInformationStore(1, 8192, new[] { "component" });
            sizingStore.AddPip(unicode, 1, 1, 1, 1);
            string unicodeBatch = Assert.Single(sizingStore.GenerateTopPipPerformanceInfoJsonArray());
            int byteLimit = unicodeBatch.Length;
            Assert.True(Encoding.UTF8.GetByteCount(unicodeBatch) > byteLimit);

            var store = new PerProcessPipPerformanceInformationStore(1, byteLimit, new[] { "component" });
            store.AddPip(unicode, 1, 1, 1, 1);
            store.AddPip(CreateSamplePip(2), 2, 2, 2, 2);
            string batch = Assert.Single(store.GenerateTopPipPerformanceInfoJsonArray());
            Assert.True(Encoding.UTF8.GetByteCount(batch) <= byteLimit);
            Assert.Single(JsonNode.Parse(batch)["TopPipsPerformanceInfo"].AsArray());
        }

        [Fact]
        public void ExpandedPayloadSeparatesMeasuredAndInjectedExecutionTime()
        {
            var runnable = CreateSamplePip(1);
            var info = new PerProcessPipPerformanceInformation(runnable, 9000, 1, 1, 1, originalPipExecutionMs: 120);
            JsonObject payload = JsonNode.Parse(PerProcessPipPerformanceInformationStore.SerializePipPerfInfo(info)).AsObject();

            Assert.Equal(9000, payload["PipExecutionMs"].GetValue<int>());
            Assert.Equal(120, payload["OriginalPipExecutionMs"].GetValue<int>());
            Assert.Equal(120, payload["MeasuredPipExecutionMs"].GetValue<int>());
        }

        [Theory]
        [InlineData(PipResultStatus.Succeeded)]
        [InlineData(PipResultStatus.DeployedFromCache)]
        [InlineData(PipResultStatus.UpToDate)]
        [InlineData(PipResultStatus.Skipped)]
        [InlineData(PipResultStatus.Failed)]
        public void SampledPayloadRetainsOutcomeAndUnavailableTimings(PipResultStatus status)
        {
            var runnable = CreateSamplePip(1);
            PipResult result = status.IndicatesExecution()
                ? PipResult.CreateWithPointPerformanceInfo(status)
                : PipResult.CreateForNonExecution(status);
            JsonObject payload = ParseSample(runnable, result);
            Assert.Equal("OutcomeStratifiedPipSample", payload["ReportingPopulation"].GetValue<string>());
            Assert.Equal(2, payload["SamplingPercentage"].GetValue<double>());
            Assert.Equal(status.ToString(), payload["Result"].GetValue<string>());
            Assert.Equal("Process", payload["PipType"].GetValue<string>());
            Assert.False(result.HasExecutionTiming);
            Assert.False(result.HasProcessCounters);
            AssertUnavailableMeasurements(payload);
            Assert.False(payload.ContainsKey("SourceRoot"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SampledFailureWithRealTimingDoesNotInventProcessCounters(bool withPerformanceInfo)
        {
            var runnable = CreateSamplePip(1);
            DateTime start = DateTime.UtcNow.AddSeconds(-1);
            var result = RunnablePip.CreatePipResultFromExecutionResult(
                start, ExecutionResult.GetFailureResultForTesting(), withPerformanceInfo);
            Assert.NotNull(result.PerformanceInfo);
            Assert.Equal(withPerformanceInfo, result.HasExecutionTiming);
            Assert.False(result.HasProcessCounters);
            JsonObject payload = ParseSample(runnable, result);
            Assert.Equal("Failed", payload["Result"].GetValue<string>());
            Assert.Equal("Failed", payload["ExecutionLevel"].GetValue<string>());
            if (withPerformanceInfo)
            {
                Assert.IsType<ProcessPipExecutionPerformance>(result.PerformanceInfo);
                Assert.Equal(start, payload["ExecutionStart"].GetValue<DateTime>());
                Assert.Equal(result.PerformanceInfo.ExecutionStop, payload["ExecutionStop"].GetValue<DateTime>());
                Assert.Equal((result.PerformanceInfo.ExecutionStop - start).TotalMilliseconds, payload["PipElapsedMs"].GetValue<double>());
            }
            else
            {
                AssertNullField(payload, "ExecutionStart");
                AssertNullField(payload, "ExecutionStop");
                AssertNullField(payload, "PipElapsedMs");
            }

            AssertUnavailableProcessCounters(payload);
        }

        [Fact]
        public void LegacyPipResultConstructorPreservesPerformanceInfoWithoutMarkingItMeasured()
        {
            var runnable = CreateSamplePip(1);
            var performance = PipExecutionPerformance.Create(PipResultStatus.Succeeded, DateTime.UtcNow.AddSeconds(-1));
            var result = new PipResult(PipResultStatus.Succeeded, performance, false,
                ReadOnlyArray<AbsolutePath>.Empty, ReadOnlyArray<AbsolutePath>.Empty,
                ReadOnlyArray<AbsolutePath>.Empty, ReadOnlyArray<AbsolutePath>.Empty, 0);

            Assert.Same(performance, result.PerformanceInfo);
            Assert.False(result.HasExecutionTiming);
            Assert.False(result.HasProcessCounters);
            JsonObject payload = ParseSample(runnable, result);
            AssertUnavailableMeasurements(payload);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(3, 5, 1000)]
        public void SampledProcessPayloadUsesMeasuredIoTransferCounters(int readMb, int writeMb, int executionMs)
        {
            var runnable = CreateSamplePip(1);
            DateTime start = DateTime.UtcNow;
            var performance = new ProcessPipExecutionPerformance(
                PipExecutionLevel.Executed,
                start,
                start.AddMilliseconds(executionMs),
                fingerprint: default,
                processExecutionTime: TimeSpan.FromMilliseconds(executionMs),
                fileMonitoringViolations: default,
                ioCounters: new IOCounters(
                    new IOTypeCounters(10, (ulong)readMb * 1024 * 1024),
                    new IOTypeCounters(20, (ulong)writeMb * 1024 * 1024), default),
                userTime: TimeSpan.Zero,
                kernelTime: TimeSpan.Zero,
                memoryCounters: default,
                numberOfProcesses: 1,
                workerId: 0,
                suspendedDurationMs: 0,
                pushOutputsToCacheDurationMs: 0);
            var result = new PipResult(PipResultStatus.Succeeded, performance, false,
                ReadOnlyArray<AbsolutePath>.Empty, ReadOnlyArray<AbsolutePath>.Empty,
                ReadOnlyArray<AbsolutePath>.Empty, ReadOnlyArray<AbsolutePath>.Empty, 0,
                hasExecutionTiming: true, hasProcessCounters: true);
            JsonObject payload = ParseSample(runnable, result);
            Assert.Equal(readMb, payload["IOReadMb"].GetValue<double>());
            Assert.Equal(writeMb, payload["IOWriteMb"].GetValue<double>());
            Assert.Equal(executionMs, payload["PipExecutionMs"].GetValue<double>());
            Assert.Equal(executionMs, payload["MeasuredPipExecutionMs"].GetValue<double>());
            Assert.Equal(executionMs, payload["PipElapsedMs"].GetValue<double>());
            Assert.Equal(start, payload["ExecutionStart"].GetValue<DateTime>());
            Assert.Equal(start.AddMilliseconds(executionMs), payload["ExecutionStop"].GetValue<DateTime>());
            Assert.Equal(0, payload["WorkerId"].GetValue<int>());
            Assert.Equal(0, payload["PeakWorkingMemoryMb"].GetValue<int>());
        }

        [Theory]
        [InlineData(PipResultStatus.NotMaterialized, true, PipResultStatus.Succeeded)]
        [InlineData(PipResultStatus.DeployedFromCache, true, PipResultStatus.Succeeded)]
        [InlineData(PipResultStatus.UpToDate, true, PipResultStatus.Succeeded)]
        [InlineData(PipResultStatus.Failed, true, PipResultStatus.Failed)]
        [InlineData(PipResultStatus.Canceled, true, PipResultStatus.Canceled)]
        [InlineData(PipResultStatus.NotMaterialized, false, PipResultStatus.NotMaterialized)]
        [InlineData(PipResultStatus.DeployedFromCache, false, PipResultStatus.DeployedFromCache)]
        [InlineData(PipResultStatus.UpToDate, false, PipResultStatus.UpToDate)]
        public void ExecutedProcessWithMaterializationStatusSamplesAsSucceeded(
            PipResultStatus rawStatus, bool executed, PipResultStatus expectedOutcome)
        {
            var runnable = CreateSamplePip(1);
            runnable.Executed = executed;

            PipResultStatus outcome = SampledPipPerformanceInformationStore.GetSamplingOutcome(runnable, rawStatus);
            Assert.Equal(expectedOutcome, outcome);

            var store = new SampledPipPerformanceInformationStore(
                new Dictionary<string, int> { ["Succeeded"] = 100 }, 1024, _ => { });
            bool sampled = store.ShouldSample(PipType.Process, outcome, out int percentage);
            Assert.Equal(expectedOutcome == PipResultStatus.Succeeded, sampled);
            Assert.Equal(expectedOutcome == PipResultStatus.Succeeded ? 100 : 0, percentage);

            DateTime start = DateTime.UtcNow;
            var performance = new ProcessPipExecutionPerformance(
                executed ? PipExecutionLevel.Executed : PipExecutionLevel.Cached,
                start,
                start.AddMilliseconds(50),
                fingerprint: default,
                processExecutionTime: TimeSpan.FromMilliseconds(50),
                fileMonitoringViolations: default,
                ioCounters: default,
                userTime: TimeSpan.Zero,
                kernelTime: TimeSpan.Zero,
                memoryCounters: default,
                numberOfProcesses: 1,
                workerId: 2,
                suspendedDurationMs: 0,
                pushOutputsToCacheDurationMs: 0);
            var result = new PipResult(rawStatus, performance, false,
                ReadOnlyArray<AbsolutePath>.Empty, ReadOnlyArray<AbsolutePath>.Empty,
                ReadOnlyArray<AbsolutePath>.Empty, ReadOnlyArray<AbsolutePath>.Empty, 0,
                hasExecutionTiming: true, hasProcessCounters: executed);

            JsonObject payload = ParseSample(runnable, result);
            Assert.Equal(expectedOutcome.ToString(), payload["Result"].GetValue<string>());
            if (executed)
            {
                Assert.Equal(2, payload["WorkerId"].GetValue<int>());
                Assert.Equal(50, payload["PipExecutionMs"].GetValue<double>());
            }
            else
            {
                AssertUnavailableProcessCounters(payload);
            }
        }

        private static JsonObject ParseSample(RunnablePip pip, PipResult result, ISet<string> dimensionKeys = null) =>
            JsonNode.Parse(Encoding.UTF8.GetString(PerProcessPipPerformanceInformationStore.SerializeSampledPip(
                pip, result, SampledPipPerformanceInformationStore.GetSamplingOutcome(pip, result.Status), 2, dimensionKeys))).AsObject();

        private static void AssertNullField(JsonObject payload, string field)
        {
            Assert.True(payload.ContainsKey(field));
            Assert.Null(payload[field]);
        }

        private static void AssertUnavailableMeasurements(JsonObject payload)
        {
            AssertNullField(payload, "ExecutionStart");
            AssertNullField(payload, "ExecutionStop");
            AssertNullField(payload, "PipElapsedMs");
            AssertUnavailableProcessCounters(payload);
        }

        private static void AssertUnavailableProcessCounters(JsonObject payload)
        {
            foreach (string field in new[]
            {
                "WorkerId",
                "PipExecutionMs", "MeasuredPipExecutionMs", "PeakWorkingMemoryMb", "IOReadMb", "IOWriteMb",
            })
            {
                AssertNullField(payload, field);
            }

            Assert.False(payload.ContainsKey("OriginalPipExecutionMs"));
        }

        private ProcessRunnablePip CreateSamplePip(int index, string[] tags = null)
        {
            Func<RunnablePip, Task<PipResult>> taskFactory = async (runnablePip) =>
            {
                PipResult result;
                var operationTracker = new OperationTracker(runnablePip.LoggingContext);
                var pip = runnablePip.Pip;
                using (var operationContext = operationTracker.StartOperation(PipExecutorCounter.PipRunningStateDuration, pip.PipId, pip.PipType, runnablePip.LoggingContext))
                {
                    result = await TestPipExecutor.ExecuteAsync(operationContext, m_executionEnvironment, pip);
                }

                return result;
            };

            var pathTable = m_context.PathTable;

            var executable = FileArtifact.CreateSourceFile(AbsolutePath.Create(pathTable, X("/x/pkgs/tool.exe")));
            var dependencies = new HashSet<FileArtifact> { executable };

            var processBuilder = new ProcessBuilder()
                .WithExecutable(executable)
                .WithWorkingDirectory(AbsolutePath.Create(pathTable, X("/x/obj/working")))
                .WithArguments(PipDataBuilder.CreatePipData(pathTable.StringTable, " ", PipDataFragmentEscaping.CRuntimeArgumentRules, "-loadargs"))
                .WithStandardDirectory(AbsolutePath.Create(pathTable, X("/x/obj/working.std")))
                .WithDependencies(dependencies)
                .WithTags((tags ?? Array.Empty<string>()).Select(tag => StringId.Create(pathTable.StringTable, tag)))
                .WithContext(m_context);

            var dataBuilder = new PipDataBuilder(m_context.PathTable.StringTable);
            var pipData = dataBuilder.ToPipData(" ", PipDataFragmentEscaping.NoEscaping);
            var pip = processBuilder.WithArguments(pipData).Build();
            var pipId = m_executionEnvironment.PipTable.Add((uint)(index + 1), pip);

            var runnableProcessPip = (ProcessRunnablePip)(RunnablePip.Create(m_loggingContext, m_executionEnvironment, pipId, PipType.Process, 0, taskFactory, 0));
            m_runnablePips.Add(index, runnableProcessPip);      // For verification

            return runnableProcessPip;
        }

        private void AddMultiplePips(int end, int start = 1)
        {
            for (var i = start; i <= end; i++)
            {
                m_perPipPerformanceInformationStore.AddPip(CreateSamplePip(i), i, i, i, i);
            }
        }

        private void VerifyMultiplePips(string[] arr)
        {
            for (var i = 0; i < arr.Length; i++)
            {
                int index = JsonNode.Parse(arr[i])["IOReadMb"].GetValue<int>();
                ProcessRunnablePip runnablePip = (ProcessRunnablePip)m_runnablePips[index];
                PerProcessPipPerformanceInformation pipInfo = GeneratePipInfoWithRunnablePipAndIndex(runnablePip, index);

                Assert.True(JsonNode.DeepEquals(
                    JsonNode.Parse(PerProcessPipPerformanceInformationStore.SerializePipPerfInfo(pipInfo)),
                    JsonNode.Parse(arr[i])));
            }
        }

        private PerProcessPipPerformanceInformation GeneratePipInfoWithRunnablePipAndIndex(ProcessRunnablePip runnablePip, int index)
        {
            return new PerProcessPipPerformanceInformation(runnablePip, index, index, index, index);
        }

        private string[] AssertMessageSizesAndParseJsonArray(string[] arr)
        {
            List<object> resp = new List<object>();
            Assert.True(arr.Length <= MaxNumPipTelemetryBatches);
            foreach (var message in arr)
            {
                var jsonObj = JsonConvert.DeserializeObject<Dictionary<string, object[]>>(message);
                Assert.True(Encoding.UTF8.GetByteCount(message) <= m_configuration.Logging.AriaIndividualMessageSizeLimitBytes);
                foreach (var pipInfoArr in jsonObj.Values)
                {
                    resp.AddRange(pipInfoArr.AsEnumerable());
                }
            }
            return resp.Select(a => JsonConvert.SerializeObject(a)).ToArray();
        }
    }
}
