// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BuildXL.Pips;
using BuildXL.Pips.Operations;
using BuildXL.Scheduler;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using Xunit;

namespace Test.BuildXL.Scheduler
{
    public class SampledPipPerformanceInformationStoreTests
    {
        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(2, 1800, 2200)]
        [InlineData(100, 100000, 100000)]
        public void SamplesTheWholeCompletionSequence(int percentage, int minimum, int maximum)
        {
            var store = new SampledPipPerformanceInformationStore(Rates(percentage), 1024, _ => { }, nextRandom: new Random(123).NextDouble);
            int selected = Enumerable.Range(0, 100000).Count(index => store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out _));
            Assert.InRange(selected, minimum, maximum);
            Assert.Equal(100000, store.EligibleCount);
            Assert.Equal(selected, store.SelectedCount);
        }

        [Theory]
        [InlineData(PipResultStatus.Succeeded)]
        [InlineData(PipResultStatus.UpToDate)]
        [InlineData(PipResultStatus.Skipped)]
        [InlineData(PipResultStatus.Canceled)]
        [InlineData(PipResultStatus.NotCachedNotExecuted)]
        public void DisabledOutcomesCountCompletionsWithoutRandomDraws(PipResultStatus outcome)
        {
            var store = new SampledPipPerformanceInformationStore(
                Rates(0),
                1024,
                _ => throw new InvalidOperationException("Disabled outcomes must not emit telemetry."),
                nextRandom: () => throw new InvalidOperationException("Disabled outcomes must not draw random numbers."));
            Parallel.For(0, 1000, index =>
            {
                Assert.False(store.ShouldSample(PipType.Process, outcome, out int percentage));
                Assert.Equal(0, percentage);
            });
            store.Flush();

            Assert.Equal(1000, store.EligibleCount);
            Assert.Equal(0, store.SelectedCount);
            Assert.Equal(0, store.ReportedCount);
            Assert.Equal(0, store.MessageCount);
        }

        [Fact]
        public void CapsConcurrentSamplesAndCountsEveryRecordAtFullRate()
        {
            var batches = new List<string>();
            var store = new SampledPipPerformanceInformationStore(Rates(100), 256, batches.Add);
            Parallel.For(0, 1000, index =>
            {
                bool selected = store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out int percentage);
                Assert.Equal(100, percentage);
                if (selected)
                {
                    store.AddSample(Encoding.UTF8.GetBytes("{\"PipId\":" + index + ",\"Text\":\"\u4e00\u4e00\u4e00\"}"));
                }
            });
            store.Flush();
            Assert.False(store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out _));
            store.Flush();

            string batch = Assert.Single(batches);
            Assert.True(Encoding.UTF8.GetByteCount(batch) <= 256);
            var ids = JsonNode.Parse(batch)["TopPipsPerformanceInfo"].AsArray().Select(record => record["PipId"].GetValue<int>()).ToArray();
            Assert.NotEmpty(ids);
            Assert.Equal(ids.Length, ids.Distinct().Count());
            Assert.Equal(1001, store.EligibleCount);
            Assert.Equal(1001, store.SelectedCount);
            Assert.Equal(ids.Length, store.ReportedCount);
            Assert.Equal(1001 - ids.Length, store.CapDroppedCount);
            Assert.Equal(0, store.OversizedCount);
            Assert.Equal(1, store.MessageCount);
        }

        [Fact]
        public void CountsOversizedRecordsAndContinuesPacking()
        {
            var batches = new List<string>();
            var store = new SampledPipPerformanceInformationStore(Rates(100), 128, batches.Add);
            Assert.True(store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out _));
            store.AddSample(Encoding.UTF8.GetBytes("{\"Text\":\"" + new string('\u4e00', 128) + "\"}"));
            Assert.True(store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out _));
            store.AddSample(Encoding.UTF8.GetBytes("{\"PipId\":1}"));
            store.Flush();
            Assert.Equal(1, store.OversizedCount);
            Assert.Equal(2, store.SelectedCount);
            Assert.Equal(1, store.ReportedCount);
            Assert.Single(JsonNode.Parse(Assert.Single(batches))["TopPipsPerformanceInfo"].AsArray());
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(101)]
        public void RejectsInvalidSamplingPercentages(int percentage)
        {
            Assert.False(SampledPipPerformanceInformationStore.TryValidateConfiguration(Rates(percentage), out string error));
            Assert.Contains("Succeeded", error);
            Assert.Throws<ArgumentException>(() =>
                new SampledPipPerformanceInformationStore(Rates(percentage), 1024, _ => { }));
        }

        [Fact]
        public void DefaultConfigurationDoesNotSampleAnyOutcome()
        {
            var store = new SampledPipPerformanceInformationStore(
                new LoggingConfiguration().PipTelemetrySamplePercentages,
                1024,
                _ => throw new InvalidOperationException("The default configuration must not emit samples."),
                nextRandom: () => throw new InvalidOperationException("The default configuration must not draw random numbers."));
            foreach (PipResultStatus outcome in Enum.GetValues(typeof(PipResultStatus)))
            {
                Assert.False(store.ShouldSample(PipType.Process, outcome, out int percentage));
                Assert.Equal(0, percentage);
            }

            store.Flush();
        }

        [Fact]
        public void ConfigurationCopiesDoNotShareOutcomeRates()
        {
            var configuration = new LoggingConfiguration();
            configuration.PipTelemetrySamplePercentages["Succeeded"] = 17;
            Assert.Equal(17, configuration.PipTelemetrySamplePercentages["succeeded"]);
            var copy = new LoggingConfiguration(configuration, new PathRemapper());
            Assert.Equal(17, copy.PipTelemetrySamplePercentages["SUCCEEDED"]);
            copy.PipTelemetrySamplePercentages["succeeded"] = 99;
            Assert.Single(copy.PipTelemetrySamplePercentages);
            Assert.Equal(17, configuration.PipTelemetrySamplePercentages["Succeeded"]);
        }

        [Fact]
        public void OutcomeRatesAreSnapshottedAndOmittedOutcomesAreNotSampled()
        {
            var rates = Rates(100);
            var store = new SampledPipPerformanceInformationStore(rates, 1024, _ => { });
            rates["Succeeded"] = 0;
            Assert.True(store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out int percentage));
            Assert.Equal(100, percentage);
            Assert.False(store.ShouldSample(PipType.Process, PipResultStatus.Canceled, out percentage));
            Assert.Equal(0, percentage);
            Assert.False(store.ShouldSample(PipType.Process, PipResultStatus.Failed, out percentage));
            Assert.Equal(0, percentage);
        }

        [Theory]
        [InlineData("Unknown")]
        [InlineData("123")]
        [InlineData("0")]
        public void RejectsUnknownOutcomeNames(string outcome)
        {
            Assert.False(SampledPipPerformanceInformationStore.TryValidateConfiguration(
                new Dictionary<string, int> { [outcome] = 1 }, out string error));
            Assert.Contains(outcome, error);
            Assert.Throws<ArgumentException>(() => new SampledPipPerformanceInformationStore(
                new Dictionary<string, int> { [outcome] = 1 }, 1024, _ => { }));
        }

        [Fact]
        public void RejectsDuplicateOutcomeAliases()
        {
            Assert.Throws<ArgumentException>(() => new SampledPipPerformanceInformationStore(
                new Dictionary<string, int> { ["Succeeded"] = 1, ["succeeded"] = 2 }, 1024, _ => { }));
        }

        [Fact]
        public void NonProcessPipsAreNotEligibleAtFullRate()
        {
            var store = new SampledPipPerformanceInformationStore(Rates(100), 1024, _ => { },
                nextRandom: () => throw new InvalidOperationException("Non-process pips must not draw random numbers."));
            Assert.False(store.ShouldSample(PipType.CopyFile, PipResultStatus.Succeeded, out _));
            Assert.Equal(0, store.EligibleCount);
            Assert.Equal(0, store.SelectedCount);
        }

        [Fact]
        public void ConcurrentRejectedSamplesStillCountEveryEligibleCompletion()
        {
            var store = new SampledPipPerformanceInformationStore(Rates(2), 1024, _ => { }, nextRandom: () => 0.99);
            Parallel.For(0, 10000, index => Assert.False(store.ShouldSample(PipType.Process, PipResultStatus.Succeeded, out _)));
            Assert.Equal(10000, store.EligibleCount);
            Assert.Equal(0, store.SelectedCount);
        }

        private static Dictionary<string, int> Rates(int percentage) =>
            new Dictionary<string, int> { ["Succeeded"] = percentage };
    }
}
