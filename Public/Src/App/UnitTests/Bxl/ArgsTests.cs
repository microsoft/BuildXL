// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Linq;
using BuildXL;
using BuildXL.Engine;
using BuildXL.Utilities;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using System.Collections.Generic;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

using static Test.BuildXL.TestUtilities.Xunit.XunitBuildXLTest;
using System.Collections;

namespace Test.BuildXL
{
    public class ArgsTests
    {
        private readonly string m_specFilePath = A("d", "src", "blahBlah.dsc");

        private readonly List<PipSpecificPropertyAndValue> m_propertiesAndValues = new List<PipSpecificPropertyAndValue>
        {
            new PipSpecificPropertyAndValue(PipSpecificPropertiesConfig.PipSpecificProperty.ForcedCacheMiss, 24 ,null),
            new PipSpecificPropertyAndValue(PipSpecificPropertiesConfig.PipSpecificProperty.EnableVerboseProcessLogging, 24, null),
            new PipSpecificPropertyAndValue(PipSpecificPropertiesConfig.PipSpecificProperty.EnableVerboseProcessLogging, 22, null)
        };

        /// <summary>
        /// Test to ensure that every unsafe option added in Args.cs (see m_handlers)
        /// has a logger function associated with it in Engine.cs (see CreateUnsafeOptionLoggers())
        /// </summary>
        [Fact]
        public void EnabledUnsafeOptionsLogWarnings()
        {
            ICommandLineConfiguration config;
            PathTable pt = new PathTable();
            var argsParser = new Args();

            argsParser.TryParse(new[] { "/c:" + m_specFilePath }, pt, out config);

            // Get a list of all possible options
            var options = argsParser.GetParsedOptionNames();

            // Compile unsafe options while removing duplicates
            var unsafeOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var opt in options)
            {
                if (opt.StartsWith("unsafe_", StringComparison.OrdinalIgnoreCase))
                {
                    unsafeOptions.Add(opt);
                }
            }

            // Get all the unsafe options that also associated loggers
            var unsafeOptionLoggers = new HashSet<string>(BuildXLEngine.CreateUnsafeOptionLoggers().Keys, StringComparer.OrdinalIgnoreCase);

            // After all unsafe options are removed, there should be no unsafe options left
            unsafeOptions.ExceptWith(unsafeOptionLoggers);
            XAssert.IsTrue(
                unsafeOptions.Count == 0,
                "The following unsafe options are not logging warnings to users when enabled: "
                + XAssert.SetToString(unsafeOptions)
                + Environment.NewLine
                + "Add an associated logger function in CreateUnsafeOptionLoggers()");
        }

        [Theory]
        [InlineData("Disabled", PipUsageMLMode.Disabled)]
        [InlineData("Cold", PipUsageMLMode.Cold)]
        [InlineData("ColdAndWarm", PipUsageMLMode.ColdAndWarm)]
        [InlineData("HistoricDataUnavailable", PipUsageMLMode.HistoricDataUnavailable)]
        [InlineData("cOlDaNdWaRm", PipUsageMLMode.ColdAndWarm)]
        public void PipUsageMLModeOption(string value, PipUsageMLMode expected)
        {
            var argsParser = new Args();
            var pathTable = new PathTable();
            XAssert.IsTrue(argsParser.TryParse(new[] { "/c:" + m_specFilePath, "/pipUsageMLMode:" + value }, pathTable, out var config));
            Assert.Equal(expected, config.Schedule.PipUsageMLMode);
            var copy = new ScheduleConfiguration(config.Schedule, new PathRemapper());
            Assert.Equal(expected, copy.PipUsageMLMode);
        }

        [Theory]
        [InlineData("")]
        [InlineData("unknown")]
        [InlineData("-1")]
        [InlineData("4")]
        [InlineData("Cold,ColdAndWarm")]
        public void PipUsageMLModeOptionRejectsInvalidValues(string value)
        {
            var argsParser = new Args();
            XAssert.IsFalse(argsParser.TryParse(new[] { "/c:" + m_specFilePath, "/pipUsageMLMode:" + value }, new PathTable(), out var config));
        }

        [Fact]
        public void PipUsageMLModeOptionDefaultsToDisabled()
        {
            var argsParser = new Args();
            XAssert.IsTrue(argsParser.TryParse(new[] { "/c:" + m_specFilePath }, new PathTable(), out var config));
            Assert.Equal(PipUsageMLMode.Disabled, config.Schedule.PipUsageMLMode);
        }

        [Fact]
        public void PipUsageMLModeDefaultsToHistoricDataUnavailableInCloudBuild()
        {
            var config = ConfigurationProvider.GetMutableDefaultConfig(Infra.CloudBuild);
            Assert.Equal(PipUsageMLMode.HistoricDataUnavailable, config.Schedule.PipUsageMLMode);
        }

        [Theory]
        [InlineData("component,stage", true)]
        [InlineData("component,,stage", false)]
        [InlineData("component:storage", false)]
        public void PipPerformanceDimensionsRequireKeysRatherThanTags(string value, bool valid)
        {
            var argsParser = new Args();
            Assert.Equal(valid, argsParser.TryParse(
                new[] { "/c:" + m_specFilePath, "/pipPerformanceDimensions:" + value },
                new PathTable(),
                out var configuration));
            if (valid)
            {
                var copy = new LoggingConfiguration(configuration.Logging, new PathRemapper());
                Assert.Equal(new[] { "component", "stage" }, copy.PipPerformanceDimensions);
            }
        }

        [Fact]
        public void BoolOption()
        {
            ICommandLineConfiguration config;
            PathTable pt = new PathTable();
            var argsParser = new Args();

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/incrementalScheduling-" }, pt, out config));
            XAssert.AreEqual(false, config.Schedule.IncrementalScheduling);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/incrementalScheduling" }, pt, out config));
            XAssert.AreEqual(true, config.Schedule.IncrementalScheduling);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/incrementalScheduling+" }, pt, out config));
            XAssert.AreEqual(true, config.Schedule.IncrementalScheduling);

            // For bool options, passing an unnecessary ":" argument will just enable the option.
            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/incrementalScheduling:Gibberish" }, pt, out config));
            XAssert.AreEqual(true, config.Schedule.IncrementalScheduling);

            // Anything other than "+", "-", or ":" following an option is invalid.
            XAssert.IsFalse(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/incrementalSchedulingGibberish" }, pt, out config));
        }

        [Fact]
        public void GrpcEncryptionOptions()
        {
            ICommandLineConfiguration config;
            PathTable pt = new PathTable();
            var argsParser = new Args();

            // Defaults: not set on the command line (fall back to environment variables).
            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath }, pt, out config));
            XAssert.AreEqual(null, config.Distribution.GrpcCertificateSubjectName);
            XAssert.AreEqual(null, config.Distribution.GrpcEncryptionEnabled);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/grpcCertificateSubjectName:CN=example.contoso.com" }, pt, out config));
            XAssert.AreEqual("CN=example.contoso.com", config.Distribution.GrpcCertificateSubjectName);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/grpcEncryptionEnabled-" }, pt, out config));
            XAssert.AreEqual(false, config.Distribution.GrpcEncryptionEnabled);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/grpcEncryptionEnabled+" }, pt, out config));
            XAssert.AreEqual(true, config.Distribution.GrpcEncryptionEnabled);
        }

        [Fact]
        public void BoolEnumOption()
        {
            ICommandLineConfiguration config;
            PathTable pt = new PathTable();
            var argsParser = new Args();

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs-" }, pt, out config));
            XAssert.AreEqual(PreserveOutputsMode.Disabled, config.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs" }, pt, out config));
            XAssert.AreEqual(PreserveOutputsMode.Enabled, config.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs+" }, pt, out config));
            XAssert.AreEqual(PreserveOutputsMode.Enabled, config.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs:Enabled" }, pt, out config));
            XAssert.AreEqual(PreserveOutputsMode.Enabled, config.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs:Disabled" }, pt, out config));
            XAssert.AreEqual(PreserveOutputsMode.Disabled, config.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs:Reset" }, pt, out config));
            XAssert.AreEqual(PreserveOutputsMode.Reset, config.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs);

            // Arguments that don't correspond with an enum type fail
            XAssert.IsFalse(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/unsafe_PreserveOutputs:Gibberish" }, pt, out config));
        }

        [Fact]
        public void FingerprintStoreModeOption()
        {
            ICommandLineConfiguration config;
            PathTable pt = new PathTable();
            var argsParser = new Args();

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/storeFingerprints-" }, pt, out config));
            XAssert.AreEqual(false, config.Logging.StoreFingerprints);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/storeFingerprints+" }, pt, out config));
            XAssert.AreEqual(true, config.Logging.StoreFingerprints);
            XAssert.AreEqual(FingerprintStoreMode.Default, config.Logging.FingerprintStoreMode);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/storeFingerprints:Default" }, pt, out config));
            XAssert.AreEqual(true, config.Logging.StoreFingerprints);
            XAssert.AreEqual(FingerprintStoreMode.Default, config.Logging.FingerprintStoreMode);

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/storeFingerprints:IgnoreExistingEntries" }, pt, out config));
            XAssert.AreEqual(true, config.Logging.StoreFingerprints);
            XAssert.AreEqual(FingerprintStoreMode.IgnoreExistingEntries, config.Logging.FingerprintStoreMode);

            // Arguments that don't correspond with an enum type fail
            XAssert.IsFalse(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, "/storeFingerprints:Gibberish" }, pt, out config));
        }

        [Theory]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes-", DynamicWriteOnAbsentProbePolicy.IgnoreNothing)]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes+", DynamicWriteOnAbsentProbePolicy.IgnoreAll)]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes", DynamicWriteOnAbsentProbePolicy.IgnoreAll)]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes:IgnoreNothing", DynamicWriteOnAbsentProbePolicy.IgnoreNothing)]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes:IgnoreDirectoryProbes", DynamicWriteOnAbsentProbePolicy.IgnoreDirectoryProbes)]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes:IgnoreFileProbes", DynamicWriteOnAbsentProbePolicy.IgnoreFileProbes)]
        [InlineData("/unsafe_IgnoreDynamicWritesOnAbsentProbes:Gibberish", null)]

        public void IgnoreDynamicWritesOnAbsentProbesOption(string cmdLineOption, DynamicWriteOnAbsentProbePolicy? result)
        {
            PathTable pt = new PathTable();
            var argsParser = new Args();

            XAssert.AreEqual(result.HasValue, argsParser.TryParse(new[] { @"/c:" + m_specFilePath, cmdLineOption }, pt, out var config));
            if (result.HasValue)
            {
                XAssert.AreEqual(result.Value, config.Sandbox.UnsafeSandboxConfiguration.IgnoreDynamicWritesOnAbsentProbes);
            }
        }

        /// <summary>
        /// Primarily makes sure help text format strings do not have any crashes
        /// </summary>
        [Fact]
        public void DisplayHelpText()
        {
            HelpText.DisplayHelp(global::BuildXL.ToolSupport.HelpLevel.Standard);
            HelpText.DisplayHelp(global::BuildXL.ToolSupport.HelpLevel.Verbose);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ABTestingOption(bool wrapInQuotes)
        {
            ICommandLineConfiguration config;
            PathTable pt = new PathTable();
            var argsParser = new Args();

            string args = "/incrementalScheduling+ /maxIO:1";

            string abTestingArg = wrapInQuotes ? $"\"{args}\"" : args;

            XAssert.IsTrue(argsParser.TryParse(new[] { @"/c:" + m_specFilePath, $"/abTesting:Id1={abTestingArg}" }, pt, out config));
            XAssert.IsTrue(config.Schedule.IncrementalScheduling);
            XAssert.IsTrue(config.Schedule.MaxIO == 1);
            XAssert.IsTrue(config.Logging.TraceInfo.ContainsKey(TraceInfoExtensions.ABTesting));
            XAssert.IsTrue(config.Logging.TraceInfo.Values.Any(a => a.Contains($"Id1")));
        }

        [Fact]
        public void ABTestingOptionRelatedActivityIdSeed()
        {
            PathTable pt = new PathTable();
            var argsParser = new Args();

            string relatedActivityArg = "/relatedActivityId:cd0adef6-abef-4990-8cde-32441a54f747";
            string abTestingArg1 = "/abTesting:Id1=\"/maxProc:5\"";
            string abTestingArg2 = "/abTesting:Id2=\"/maxProc:10\"";
            string[] args = new[] { @"/c:" + m_specFilePath, relatedActivityArg, abTestingArg1, abTestingArg2 };
            XAssert.IsTrue(argsParser.TryParse(args, pt, out var config1));

            var chosen = config1.Startup.ChosenABTestingKey;
            XAssert.IsNotNull(chosen);

            XAssert.IsTrue(argsParser.TryParse(args, pt, out var config2));
            XAssert.AreEqual(chosen, config2.Startup.ChosenABTestingKey);

            XAssert.IsTrue(argsParser.TryParse(args, pt, out var config3));
            XAssert.AreEqual(chosen, config3.Startup.ChosenABTestingKey);

            XAssert.IsTrue(argsParser.TryParse(args, pt, out var config4));
            XAssert.AreEqual(chosen, config4.Startup.ChosenABTestingKey);
        }

        [Fact]
        public void RemoteCacheDisabledForIDE()
        {
            PathTable pt = new PathTable();
            var argsParser = new Args();

            // Expect no value for UserLocalOnly by default
            ICommandLineConfiguration config;
            XAssert.IsTrue(argsParser.TryParse(new[] { "/c:" + m_specFilePath }, pt, out config));
            XAssert.IsNull(config.Cache.UseLocalOnly);

            XAssert.IsTrue(argsParser.TryParse(new[] { "/c:" + m_specFilePath, "/vs" }, pt, out config));
            XAssert.IsTrue(config.Cache.UseLocalOnly.Value);

            XAssert.IsTrue(argsParser.TryParse(new[] { "/c:" + m_specFilePath, "/vsnew" }, pt, out config));
            XAssert.IsTrue(config.Cache.UseLocalOnly.Value);
        }
        
        /// <summary>
        /// Ensure that the pipProperty arguments are parsed accordingly.
        /// </summary>
        [Fact]
        public void PassMultiplePropertiesToPip()
        {
            var property1 = PipSpecificPropertiesConfig.PipSpecificProperty.ForcedCacheMiss;
            var property2 = PipSpecificPropertiesConfig.PipSpecificProperty.EnableVerboseProcessLogging;

            PathTable pt = new PathTable();
            var argsParser = new Args();

            string pipProperty1 = $"/pipProperty:Pip0000000000000018[{property1},{property2}]";
            string pipProperty2 = $"/pipProperty:Pip0000000000000016 [{property2}  ] ";

            string[] args = new[] { @"/c:" + m_specFilePath, pipProperty1, pipProperty2 };

            XAssert.IsTrue(argsParser.TryParse(args, pt, out var config));

            var pipSpecificPropertyAndValues = config.Engine.PipSpecificPropertyAndValues.ToList();
            XAssert.IsNotNull(pipSpecificPropertyAndValues);
            XAssert.AreEqual(pipSpecificPropertyAndValues.Count, 3);

            XAssert.IsTrue(pipSpecificPropertyAndValues.SequenceEqual(m_propertiesAndValues));
        }

        /// <summary>
        /// Ensure that a disallowed property is not considered after parsing.
        /// </summary>
        [Fact]
        public void PassDisallowedPropertyToPipProperty()
        {
            PathTable pt = new PathTable();
            var argsParser = new Args();

            var property = "wrongProperty";
            string pipProperty = $"/pipProperty:Pip0000000000000018[{property}]";

            string[] args = new[] { @"/c:" + m_specFilePath, pipProperty };
            XAssert.IsFalse(argsParser.TryParse(args, pt, out var config));
        }

        [Fact]
        public void TestParseFingerprintSalt()
        {
            XAssert.AreEqual("12", ParseCacheSaltArgs("/fingerprintsalt:12"));

            // '*' should be unique each time
            XAssert.AreNotEqual(ParseCacheSaltArgs("/fingerprintsalt:*"), ParseCacheSaltArgs("/fingerprintsalt:*"));

            // Same salt should match every time
            XAssert.AreEqual(ParseCacheSaltArgs("/fingerprintsalt:12"), ParseCacheSaltArgs("/fingerprintsalt:12"));

            // blank arg in the middle should clear prior salts
            XAssert.AreEqual(ParseCacheSaltArgs("/fingerprintsalt:first"), ParseCacheSaltArgs("/fingerprintsalt:second", "/fingerprintsalt",  "/fingerprintsalt:first"));

            // Concatenation of multiple args should be different that specifying both in a single arg (there should be a delimiter)
            XAssert.AreNotEqual(ParseCacheSaltArgs("/fingerprintsalt:12"), ParseCacheSaltArgs("/fingerprintsalt:1", "/fingerprintsalt:2"));
        }

        private string ParseCacheSaltArgs(params string[] input)
        {
            PathTable pt = new PathTable();
            var argsParser = new Args();
            XAssert.IsTrue(argsParser.TryParse((new [] { @"/c:" + m_specFilePath }).Concat(input).ToArray(), pt, out var config));
            return config.Cache.CacheSalt;
        }
    }
}
