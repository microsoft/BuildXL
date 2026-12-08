// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BuildXL.Engine;
using BuildXL.Engine.Recovery;
using BuildXL.Native.IO;
using BuildXL.Native.IO.Windows;
using BuildXL.Utilities;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Instrumentation.Common;
using BuildXL.Utilities.Tracing;
using Test.BuildXL.Engine;
using Test.BuildXL.TestUtilities.Xunit;
using Test.BuildXL.EngineTestUtilities;
using Xunit;
using BuildXL.Engine.Tracing;
using static BuildXL.Utilities.Core.FormattableStringEx;
using SchedulerLogEventId = BuildXL.Scheduler.Tracing.LogEventId;
using FrontEndLogEventId = BuildXL.FrontEnd.Script.Tracing.LogEventId;
using FrontEndCoreLogEventId = BuildXL.FrontEnd.Core.Tracing.LogEventId;
using FrontEndEventId = BuildXL.FrontEnd.Core.Tracing.LogEventId;

namespace Test.BuildXL.EngineTests
{
    public class EngineTests : BaseEngineTest
    {
        public EngineTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Theory]
        [InlineData(false, "Unknown", 2)]
        [InlineData(true, "Unknown", 2)]
        [InlineData(false, "0", 2)]
        [InlineData(true, "0", 2)]
        [InlineData(false, "Succeeded", -1)]
        [InlineData(true, "Succeeded", -1)]
        [InlineData(false, "Succeeded", 101)]
        [InlineData(true, "Succeeded", 101)]
        [InlineData(false, null, 0)]
        [InlineData(true, null, 0)]
        public void InvalidSamplingConfigurationIsAUserError(bool dynamicGraph, string outcome, int percentage)
        {
            Configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph;
            Configuration.Logging.PipTelemetrySamplePercentages = outcome == null
                ? null
                : new Dictionary<string, int> { [outcome] = percentage };

            var configuration = new CommandLineConfiguration(Configuration);
            Assert.False(BuildXLEngine.PopulateAndValidateConfiguration(
                configuration, configuration, Context.PathTable, LoggingContext));
            AssertErrorEventLogged(LogEventId.InvalidPipTelemetrySamplePercentages);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DuplicateSamplingOutcomeAliasesAreAUserError(bool dynamicGraph)
        {
            Configuration.Engine.UnsafeEnableDynamicGraph = dynamicGraph;
            Configuration.Logging.PipTelemetrySamplePercentages = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["Succeeded"] = 2,
                ["succeeded"] = 3,
            };

            var configuration = new CommandLineConfiguration(Configuration);
            Assert.False(BuildXLEngine.PopulateAndValidateConfiguration(
                configuration, configuration, Context.PathTable, LoggingContext));
            AssertErrorEventLogged(LogEventId.InvalidPipTelemetrySamplePercentages);
        }

        [Fact]
        public void ValidatedSamplingRatesUseOrdinalCaseInsensitiveKeys()
        {
            SetConfig();
            Configuration.Logging.PipTelemetrySamplePercentages = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["sUcCeEdEd"] = 17,
            };
            BuildXLEngine.PopulateLoggingAndLayoutConfiguration(
                Configuration, Context.PathTable, bxlExeLocation: null, inTestMode: true);

            Assert.True(BuildXLEngine.PopulateAndValidateConfiguration(
                Configuration, Configuration, Context.PathTable, LoggingContext));
            Assert.Equal(17, Configuration.Logging.PipTelemetrySamplePercentages["Succeeded"]);
            Configuration.Logging.PipTelemetrySamplePercentages["SUCCEEDED"] = 25;
            Assert.Single(Configuration.Logging.PipTelemetrySamplePercentages);

            var copy = new CommandLineConfiguration(Configuration);
            Assert.Equal(25, copy.Logging.PipTelemetrySamplePercentages["succeeded"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReleasesConfigurationWorkspaceBeforeEvaluation(bool disableObsoleteCheck)
        {
            CollectFrontEndMemory = true;
            Configuration.FrontEnd.ReleaseWorkspaceBeforeEvaluation = true;
            Configuration.FrontEnd.ConstructAndSaveBindingFingerprint = false;
            Configuration.FrontEnd.DisableIsObsoleteCheckDuringConversion = disableObsoleteCheck;
            SetConfig(@"config({ fileAccessAllowList: importFile(f`config.allowlists.dsc`).entries });");
            AddFile("config.allowlists.dsc", @"
export const entries = [{
    name: ""Allowed"",
    pathRegex: ""foo,bar"".split("","").join(""|""),
}];");
            AddModule("Test", ("spec.dsc", @"export const value = ""a,b"".split("","").join(""|"");"));

            RunEngine();

            AssertVerboseEventLogged(FrontEndEventId.FrontEndWorkspaceMemoryCollectedSuccessfully, count: 1);
            AssertVerboseEventLogged(FrontEndEventId.FrontEndWorkspaceMemoryNotCollected, count: 0);
        }

        [Theory]
        [MemberData(nameof(TruthTable.GetTable), 1, MemberType = typeof(TruthTable))]
        public void TestValidateEngineState(bool success)
        {
            EngineState stateA = EngineState.CreateDummy(disposed: false);
            EngineState stateB = EngineState.CreateDummy(disposed: false);
            EngineState disposedState = EngineState.CreateDummy(disposed: true);
            EngineState nullState = null;

            // The new state can be null or valid if the previous state is an invalid value.
            ValidateEngineStateCreation(success, disposedState, nullState, false);
            ValidateEngineStateCreation(success, disposedState, stateA, false);
            ValidateEngineStateCreation(success, nullState, nullState, false);
            ValidateEngineStateCreation(success, nullState, stateA, false);

            // The new state can never be a disposed state
            ValidateEngineStateCreation(success, nullState, disposedState, true);
            ValidateEngineStateCreation(success, disposedState, disposedState, true);
            ValidateEngineStateCreation(success, stateA, disposedState, true);

            // The previous & new states can match
            ValidateEngineStateCreation(success, stateA, stateA, false);

            // New & Previous cannot both be valid and different
            ValidateEngineStateCreation(success, stateA, stateB, true);

            // Previous cannot be valid is new is invalid
            ValidateEngineStateCreation(success, stateA, disposedState, true);
            ValidateEngineStateCreation(success, stateA, nullState, true);
        }

        [Fact]
        public void TestEngineStateAgainstFailedBuildXLEngineResult()
        {
            EngineState state = EngineState.CreateDummy(disposed: false);
            EngineState disposedState = EngineState.CreateDummy(disposed: true);
            EngineState nullState = null;

            ValidateFailedBuildXLEngineResult(state);
            ValidateFailedBuildXLEngineResult(disposedState);
            ValidateFailedBuildXLEngineResult(nullState);
        }

        private void ValidateEngineStateCreation(bool success, EngineState previousState, EngineState newState, bool violation)
        {
            bool contractViolation = false;
            try
            {
                var result = BuildXLEngineResult.Create(true, null, previousState, newState, shouldDisposePreviousEngineState: false);
                result.DisposePreviousEngineStateIfRequestedAndVerifyEngineStateTransition();
            }
#pragma warning disable ERP022 // Unobserved exception in generic exception handler
            catch
            {
                contractViolation = true;
            }
#pragma warning restore ERP022 // Unobserved exception in generic exception handler

            XAssert.AreEqual(violation, contractViolation);
        }

        private void ValidateFailedBuildXLEngineResult(EngineState state)
        {
            try
            {
                var result = BuildXLEngineResult.Failed(state);
                result.DisposePreviousEngineStateIfRequestedAndVerifyEngineStateTransition();
            }
#pragma warning disable ERP022 // Unobserved exception in generic exception handler
            catch
            {
                XAssert.Fail();
            }
#pragma warning restore ERP022 // Unobserved exception in generic exception handler
        }

        /// <summary>
        /// Checks that the temp directory for FileUtilities file deletions is automatically set and cleaned by TempCleaner
        /// when the engine runs
        /// </summary>
        [Fact]
        public void TestTempCleanerTempDirectoryCleaned()
        {
            // Run some valid module
            SetupTestData();
            RunEngine();

            // After the engine runs, a temp directory for FileUtilities should have been set
            // It will also be registered for garbage collection with a TempCleaner thread,
            // but there will be nothing to clean
            XAssert.IsTrue(TestHooks.TempCleanerTempDirectory != null);
            XAssert.IsTrue(Directory.Exists(TestHooks.TempCleanerTempDirectory));
            AssertVerboseEventLogged(SchedulerLogEventId.PipTempCleanerThreadSummary);

            // Using the value of the temp directory for FileUtilities,
            // simulate FileUtilities moving a "deleted" file to FileUtilities.TempDirectory
            // The temp directory path is stable build over build as long as the object directory is stable
            string deletedFile = Path.Combine(TestHooks.TempCleanerTempDirectory, "test.txt");
            File.WriteAllText(deletedFile, "asdf");

            // Run again
            RunEngine();

            // The next time the engine runs, TempCleaner should clean up FileUtilities.TempDirectory
            XAssert.IsTrue(Directory.GetFileSystemEntries(TestHooks.TempCleanerTempDirectory).Length == 0);
            XAssert.IsFalse(File.Exists(deletedFile));
            AssertVerboseEventLogged(SchedulerLogEventId.PipTempCleanerThreadSummary);
            XAssert.IsTrue(EventListener.GetLog().Contains("Temp cleaner thread exited with 1 cleaned, 0 remaining and 0 failed temp directories"));
        }

        /// <summary>
        /// Checks that the temp directory for FileUtilities file deletions is NOT scrubbed by the scrubber
        /// This prevents the TempCleaner that cleans the temp directory from getting into a race condition with the scrubber
        /// </summary>
        [Fact]
        public void TestFileUtilitiesTempDirectoryNotScrubbed()
        {
            // Do a run of some valid modules
            // The engine will set and create the path for the FileUtilities temp directory
            // This will also register the directory to be cleaned by TempCleaner
            SetupTestData();
            Configuration.Engine.Scrub = true;
            RunEngine();

            // Expect empty object root to be scrubbed always
            AssertVerboseEventLogged(LogEventId.ScrubbingFinished);

            var objectDirectoryPath = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);

            // Put a file underneath the object root, which is always scrubbed
            string scrubbedFile = Path.Combine(objectDirectoryPath, "scrubbed");
            File.WriteAllText(scrubbedFile, "asdf");

            // Put a file underneath the FileUtilities temp directory, which is underneath the object root but is not scrubbed
            string unscrubbedFile = Path.Combine(TestHooks.TempCleanerTempDirectory, "unscrubbed");
            File.WriteAllText(unscrubbedFile, "hjkl");

            RunEngine();

            string eventLog = EventListener.GetLog();

            // File underneath object root should be scrubbed
            AssertVerboseEventLogged(LogEventId.ScrubbingFile);
            XAssert.IsTrue(eventLog.Contains($"Scrubber deletes file '{ scrubbedFile }"));
            XAssert.IsFalse(File.Exists(scrubbedFile));

            // Check that no file that starts with FileUtilities temp directory was scrubbed
            // Checking directly for /unscrubbedFile existence is invalid since TempCleaner will have cleaned the directory instead
            XAssert.IsFalse(eventLog.Contains($"Scrubber deletes file '{ TestHooks.TempCleanerTempDirectory }"));
        }

        [Fact]
        public void TestCatastrophicFailureRecovery()
        {
            // Run some valid module
            SetupTestData();
            RunEngine();

            // List the files in the engine cache after a valid run
            var engineCacheDirectory = Configuration.Layout.EngineCacheDirectory.ToString(Context.PathTable);
            var engineCacheFilesList = new List<string>();
            FileUtilities.EnumerateDirectoryEntries(engineCacheDirectory, (file, attributes) =>
            {
                if (!attributes.HasFlag(FileAttributes.Directory))
                {
                    engineCacheFilesList.Add(file);
                }
            });

            var recovery = FailureRecoveryFactory.Create(LoggingContext, Context.PathTable, Configuration);
            // This will trigger the recovery mechanism for unknown catastrophic errors, which is to log and remove the engine state (EngineCache folder)
            XAssert.IsTrue(recovery.TryMarkFailure(new BuildXLException("fake failure"), ExceptionRootCause.Unknown));

            // List the files in the logs directory for corrupt engine cache files
            var logsDirectory = Configuration.Logging.EngineCacheCorruptFilesLogDirectory.ToString(Context.PathTable);
            var logsFilesList = new HashSet<string>();
            FileUtilities.EnumerateDirectoryEntries(logsDirectory, (file, attributes) =>
            {
                logsFilesList.Add(file);
            });

            var childrenCount = Directory.GetFiles(engineCacheDirectory, "*", SearchOption.TopDirectoryOnly).Length;
            var expectedCount = -1;

            // File content table has a special exclusion from the removal policy for performance reasons, but it should still be copied to logs
            // (Unless the file content table doesn't exist in the engine cache, then it doesn't need to exist in the logs)
            var engineCacheFileContentTablePath = Configuration.Layout.FileContentTableFile.ToString(Context.PathTable);
            var fileContentTableFile = Path.GetFileName(engineCacheFileContentTablePath);

            // Make sure file content table was copied to logs
            XAssert.Contains(logsFilesList, fileContentTableFile);
            expectedCount = 1;

            // Make sure file content table file exists in the engine cache directory after recovery
            XAssert.IsTrue(File.Exists(engineCacheFileContentTablePath));

            // Check to make sure the engine cache directory is empty except for maybe the file content table
            XAssert.AreEqual(expectedCount, childrenCount);

            // Check to make sure all the file from the engine cache directory ended up in the logs directory
            foreach (var file in engineCacheFilesList)
            {
                XAssert.Contains(logsFilesList, file);
            }
        }

        [FactIfSupported(requiresSandbox: true)]
        public void TestCleanOnlyArgument()
        {
            var spec0 = SpecWithOpaques();
            AddModule("Module0", ("spec0.dsc", spec0), placeInRoot: true);

            Configuration.Engine.CleanOnly = true;
            Configuration.Schedule.DisableProcessRetryOnResourceExhaustion = true;

            // first run to create all necessary directories leading to obj directory
            RunEngine();

            var objectDirectoryPath = Configuration.Layout.ObjectDirectory.ToString(Context.PathTable);

            var shared = Path.Combine(objectDirectoryPath, "shared");
            Directory.CreateDirectory(shared);
            var fileUnderShared = Path.Combine(shared, "foo.txt");
            File.WriteAllText(fileUnderShared, Guid.NewGuid().ToString());

            var exclusive = Path.Combine(objectDirectoryPath, "exclusive");
            Directory.CreateDirectory(exclusive);
            var fileUnderExclusive = Path.Combine(exclusive, "foo.txt");
            File.WriteAllText(fileUnderExclusive, Guid.NewGuid().ToString());

            RunEngine();

            // the opaque dir should be on disk but they should be empty
            XAssert.IsTrue(Directory.Exists(shared));
            XAssert.IsTrue(Directory.Exists(exclusive));
            XAssert.IsFalse(File.Exists(fileUnderShared));
            XAssert.IsFalse(File.Exists(fileUnderExclusive));
        }

        [Fact]
        public void SharedOpaqueDirectoriesRequireSandboxing()
        {
            AddModule("Module0", ("spec0.dsc", SpecWithOpaques()), placeInRoot: true);
            ((UnsafeSandboxConfiguration)Configuration.Sandbox.UnsafeSandboxConfiguration).SandboxKind = SandboxKind.None;

            using (var trackingEventListener = new TrackingEventListener(Events.Log))
            {
                trackingEventListener.RegisterEventSource(global::BuildXL.Engine.ETWLogger.Log);
                RunEngine(expectSuccess: false);

                AssertErrorEventLogged(LogEventId.SharedOpaqueDirectoriesRequireSandboxing);
                XAssert.AreEqual(1, trackingEventListener.UserErrorDetails.Count);
                XAssert.AreEqual(0, trackingEventListener.InternalErrorDetails.Count);
                XAssert.AreEqual(
                    LogEventId.SharedOpaqueDirectoriesRequireSandboxing.ToString(),
                    trackingEventListener.UserErrorDetails.FirstErrorName);
                XAssert.Contains(trackingEventListener.UserErrorDetails.FirstErrorMessage, "Pip");
                XAssert.Contains(trackingEventListener.UserErrorDetails.FirstErrorMessage, "spec0.dsc");
            }
        }

        [Fact]
        public void TestProperLogMessageOnCacheLockAcquisitionFailure()
        {
            var tempDir = Path.Combine(
                OperatingSystemHelper.IsUnixOS ? "/tmp/bxl-temp" : TemporaryDirectory,
                Guid.NewGuid().ToString());
            string cacheDirectory = Path.Combine(tempDir, "cache");

            string cacheConfigJson = $@"{{
    ""MaxCacheSizeInMB"":  1024,
    ""CacheId"":  ""TestCache"",
    ""Assembly"":  ""BuildXL.Cache.MemoizationStoreAdapter"",
    ""CacheLogPath"":  ""[BuildXLSelectedLogPath]"",
    ""Type"": ""BuildXL.Cache.MemoizationStoreAdapter.MemoizationStoreCacheFactory"",
    ""CacheRootPath"":  ""{cacheDirectory.Replace("\\", "\\\\")}"",
    ""UseStreamCAS"":  false,
    ""SingleInstanceTimeoutInSeconds"" : 5
}}";
            AbsolutePath cacheConfigPath = WriteTestCacheConfigToDisk(cacheDirectory, cacheConfigJson);

            var translator = new RootTranslator();
            translator.Seal();

            var possibleFirstCacheInitializer = CacheInitializer.GetCacheInitializationTask(
                LoggingContext,
                Context,
                cacheDirectory,
                Path.Combine(TemporaryDirectory, "tmplogdirectory"),
                new ConfigurationImpl()
                {
                    Cache = new CacheConfiguration
                    {
                        CacheLogFilePath = AbsolutePath.Create(Context.PathTable, tempDir).Combine(Context.PathTable, "cache.log"),
                        CacheConfigFile = cacheConfigPath
                    }
                },
                translator,
                recoveryStatus: false,
                cancellationToken: CancellationToken.None).GetAwaiter().GetResult();

            if (!possibleFirstCacheInitializer.Succeeded)
            {
                AssertTrue(false, "Failed to initialize the cache: " + possibleFirstCacheInitializer.Failure.DescribeIncludingInnerFailures());
            }

            var possibleSecondCacheInitializer = CacheInitializer.GetCacheInitializationTask(
                LoggingContext,
                Context,
                cacheDirectory,
                Path.Combine(TemporaryDirectory, "tmplogdirectory"),
                new ConfigurationImpl()
                {
                    Cache = new CacheConfiguration
                    {
                        // need a different name for the log file (due to the order in which the things are initialized)
                        CacheLogFilePath = AbsolutePath.Create(Context.PathTable, tempDir).Combine(Context.PathTable, "cache_2.log"),
                        CacheConfigFile = cacheConfigPath,

                    }
                },
                translator,
                recoveryStatus: false,
                cancellationToken: CancellationToken.None).GetAwaiter().GetResult();

            // close and dispose the first cache (must be done before the assert block bellow)
            var firstCacheInitializer = possibleFirstCacheInitializer.Result;
            AssertSuccess(firstCacheInitializer.Close());
            firstCacheInitializer.Dispose();

            AssertVerboseEventLogged(global::BuildXL.Engine.Tracing.LogEventId.FailedToAcquireDirectoryLock);
            AssertTrue(!possibleSecondCacheInitializer.Succeeded, "Initialization of the second cache should have failed.");
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public void TestRedirectUserProfileDirectory()
        {
            // first run to create all necessary directories leading to obj directory
            SetupTestData();
            RunEngine();

            string currentUserProfile = SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string junctionPath = Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "buildXLUserProfile");
            bool specialFolderInitializerWasCalled = false;
            var translatedDirectory = new List<TranslateDirectoryData>();
            var properties = new Dictionary<string, string>();
            var expectedProperties = new Dictionary<string, string>
            {
                { "APPDATA", Path.Combine(junctionPath, "AppData", "Roaming") },
                { "LOCALAPPDATA", Path.Combine(junctionPath, "AppData", "Local") },
                { "USERPROFILE", junctionPath },
                { "USERNAME", "buildXLUserProfile" },
                { "HOMEDRIVE", Path.GetPathRoot(junctionPath).TrimEnd('\\') },
                { "HOMEPATH", junctionPath.Substring(Path.GetPathRoot(junctionPath).TrimEnd('\\').Length) },
                { "INTERNETCACHE", Path.Combine(junctionPath, "AppData", "Local", "Microsoft", "Windows", "INetCache") },
                { "INTERNETHISTORY", Path.Combine(junctionPath, "AppData", "Local", "Microsoft", "Windows", "History") },
                { "INETCOOKIES", Path.Combine(junctionPath, "AppData", "Local", "Microsoft", "Windows", "INetCookies") },
                { "LOCALLOW", Path.Combine(junctionPath, "AppData", "LocalLow") },
            };

            // add the variables to the dictionary, so we can verify that the method overrides the existing values
            foreach (var envVar in expectedProperties.Keys)
            {
                properties.Add(envVar, string.Empty);
            }

            try
            {
                var success = BuildXLEngine.RedirectUserProfileDirectory(
                    Configuration.Layout.ObjectDirectory,
                    translatedDirectory,
                    properties,
                    dict => { specialFolderInitializerWasCalled = true; },
                    true,
                    Context.PathTable,
                    LoggingContext);

                // must have finished successfully
                XAssert.IsTrue(success);

                // verify the env block is properly populated
                XAssert.AreSetsEqual(expectedProperties.Keys, properties.Keys, true);
                XAssert.IsFalse(expectedProperties.Any(kvp => properties[kvp.Key] != kvp.Value));

                XAssert.IsTrue(specialFolderInitializerWasCalled);

                // verify junction
                var openResult = FileUtilities.TryOpenDirectory(junctionPath, FileDesiredAccess.FileReadAttributes, FileShare.ReadWrite, FileFlagsAndAttributes.FileFlagOpenReparsePoint, out var handle);
                XAssert.IsTrue(openResult.Succeeded);

                using (handle)
                {
                    var possibleTarget = FileUtilities.TryGetReparsePointTarget(handle, junctionPath);
                    XAssert.IsTrue(possibleTarget.Succeeded);
                    XAssert.AreEqual(FileSystemWin.NtPathPrefix + currentUserProfile, possibleTarget.Result);
                }

                // verify that we added a new directory translation
                AbsolutePath.TryCreate(Context.PathTable, currentUserProfile, out var fromPath);
                AbsolutePath.TryCreate(Context.PathTable, junctionPath, out var toPath);
                XAssert.IsTrue(translatedDirectory.Count == 1);
                XAssert.IsTrue(translatedDirectory[0].FromPath == fromPath && translatedDirectory[0].ToPath == toPath);

                // A redundant redirection (profile already readirected) should not fail
                // This simulates redirection under server mode
                XAssert.IsTrue(BuildXLEngine.RedirectUserProfileDirectory(
                    Configuration.Layout.ObjectDirectory,
                    translatedDirectory,
                    properties,
                    dict => { specialFolderInitializerWasCalled = true; },
                    true,
                    Context.PathTable,
                    LoggingContext));
            }
            finally
            {
                // clean the junction after the test
                var possibleProbe = FileUtilities.TryProbePathExistence(junctionPath, false);
                if (possibleProbe.Succeeded && possibleProbe.Result != PathExistence.Nonexistent)
                {
                    // we attempt to delete the junction, but we do not care if we failed to do
                    FileUtilities.TryRemoveDirectory(junctionPath, out int errCode);
                }
            }
        }

        [Fact]
        public void TestGraphCacheMissReason()
        {
            foreach (var missReason in Enum.GetValues(typeof(GraphCacheMissReason)))
            {
                var statistics = new GraphCacheCheckStatistics() { MissReason = (GraphCacheMissReason)missReason };
                // Make sure all miss reasons are covered in the display text here
                Console.WriteLine(statistics.MissMessageForConsole);
            }
        }

        /// <summary>
        /// Tests the allow missing specs flag to ensure that the engine doesn't throw an error when an empty module
        /// or spec file is provided.
        /// </summary>
        /// <param name="allowMissingSpecs"> 
        /// Tests with the flag enabled and disabled to ensure that an error is still
        /// thrown when a bad spec is provided without the flag enabled
        /// </param>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void VerifyAllowMissingSpecsFlag(bool allowMissingSpecs)
        {
            var missingModuleConfig = Path.Combine(TestRoot, "src", "inexistentModule.config.dsc");
            var missingTestFile = Path.Combine(TestRoot, "inexistentSpec.dsc");
            var config = @"
config({
    resolvers: [{ 
        kind: ""DScript"",
        modules:[f`module.config.dsc`, f`src/inexistentModule.config.dsc`]
    }],
    mounts: [{
        name: a`Src`,
        isReadable: true,
        isWritable: true,
        isScrubbable: false,
        path: p`.`,
        trackSourceFileChanges: true
    }],
    disableDefaultSourceResolver: true
}); ";

            var moduleContents = @"
module({ 
    name: ""Test"", projects: [f`spec.dsc`, f`inexistentSpec.dsc`]
});";
            var specFileContents = @"const test = Debug.writeLine(""test"");";

            SetConfig(config);
            AddFile(Path.Combine(TestRoot, "module.config.dsc"), moduleContents);
            AddFile(Path.Combine(TestRoot, "spec.dsc"), specFileContents);

            Configuration.FrontEnd.AllowMissingSpecs = allowMissingSpecs;

            RunEngine(expectSuccess: allowMissingSpecs);

            if (allowMissingSpecs)
            {
                AssertVerboseEventLogged(FrontEndLogEventId.SourceResolverModuleFilesDoNotExistVerbose, count: 1); // Logged once for src/module.config.dsc
                AssertVerboseEventLogged(FrontEndLogEventId.ModuleProjectFileDoesNotExist, count: 2); // Logged twice, once for src/module.config.dsc and once for test2.dsc
                AssertLogContains(false, missingModuleConfig);
                AssertLogContains(false, missingTestFile);
            }
            else
            {
                AssertErrorEventLogged(FrontEndLogEventId.SourceResolverPackageFilesDoNotExist, count: 1);
            }
        }

        /// <summary>
        /// Tests the allowMissingSpec flag with an inline module definition that has a missing project.
        /// </summary>
        [Fact]
        public void VerifyAllowMissingSpecsFlagWithInlineModule()
        {
            var config = @"
config({
    resolvers: [{ 
        kind: ""DScript"",
        modules: [{moduleName: ""Test"", projects: [f`spec.dsc`, f`inexistentSpec.dsc`]}]
    }],
    mounts: [{
        name: a`Src`,
        isReadable: true,
        isWritable: true,
        isScrubbable: false,
        path: p`.`,
        trackSourceFileChanges: true
    }],
    disableDefaultSourceResolver: true
}); ";
            var specFileContents = @"const test = Debug.writeLine(""test"");";

            SetConfig(config);
            AddFile(Path.Combine(TestRoot, "spec.dsc"), specFileContents);

            Configuration.FrontEnd.AllowMissingSpecs = true;

            RunEngine(expectSuccess: true);
            AssertVerboseEventLogged(FrontEndLogEventId.ModuleProjectFileDoesNotExist, count: 1);
        }

        /// <summary>
        /// Verifies that even when the allow missing spec flag is set, if a module that is missing is referenced by another
        /// an error will still be thrown and the build will fail. There should always be an error regardless of whether
        /// the flag is set or not.
        /// </summary>
        /// <param name="allowMissingSpecs"> 
        /// Tests with the flag enabled and disabled to ensure that an error is always thrown regardless of the flag being enabled
        /// when there is a user error.
        /// </param>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void VerifyAllowMissingSpecsWithMissingModuleReference(bool allowMissingSpecs)
        {
            var config = @"
config({
    resolvers: [{ 
        kind: ""DScript"",
        modules: [{moduleName: ""Test"", projects: " + (allowMissingSpecs ? "[f`missingSpec.dsc`]" : "[f`realSpec.dsc`]") + @"}, {moduleName: ""Test2"", projects: [f`realSpec2.dsc`]}]
    }],
    mounts: [{
        name: a`Src`,
        isReadable: true,
        isWritable: true,
        isScrubbable: false,
        path: p`.`,
        trackSourceFileChanges: true
    }],
    disableDefaultSourceResolver: true
}); ";

            var specFile = @" ";
            var spec2File = @"
import * as T from ""Test"";
const y = Debug.writeLine(T.testValue); ";

            SetConfig(config);
            AddFile(Path.Combine(TestRoot, "realSpec.dsc"), specFile);
            AddFile(Path.Combine(TestRoot, "realSpec2.dsc"), spec2File);

            Configuration.FrontEnd.AllowMissingSpecs = allowMissingSpecs;

            RunEngine(expectSuccess: false);

            // allowMissingSpec=true: Property 'testValue' does not exist on type 'typeof Test'.
            // allowMissingSpec=false: Property 'testValue' does not exist on type 'typeof Test'.
            AssertErrorEventLogged(FrontEndCoreLogEventId.CheckerError);
            AssertErrorEventLogged(FrontEndCoreLogEventId.CannotBuildWorkspace); // One or more error occurred during workspace analysis
        }

        [Theory]
        [InlineData(false, Infra.Developer)]
        [InlineData(true, Infra.Developer)]
        [InlineData(false, Infra.CloudBuild)]
        [InlineData(true, Infra.CloudBuild)]
        public void DistributedGraphCachingHonorsCacheGraph(bool cacheGraph, Infra infra)
        {
            var cache = new TestCache();

            for (int build = 0; build < 2; build++)
            {
                RestartEngine();
                SetupTestData();
                ConfigureInMemoryCache(cache);

                Configuration.Infra = infra;
                Configuration.Cache.CacheGraph = cacheGraph;
                Configuration.Cache.AllowFetchingCachedGraphFromContentCache = true;
                Configuration.Distribution.BuildRole = DistributedBuildRoles.Orchestrator;
                Configuration.Distribution.DynamicBuildWorkerSlots = 1;
                Configuration.Distribution.GrpcEncryptionEnabled = false;

                // Exercise graph construction and publication on the orchestrator without requiring worker execution.
                Configuration.Engine.Phase = EnginePhases.Schedule;

                RunEngine($"Distributed build {build + 1}");

                XAssert.AreEqual(DistributedBuildRoles.Orchestrator, Configuration.Distribution.BuildRole);
                XAssert.AreEqual(cacheGraph, Configuration.Cache.CacheGraph);

                bool shouldReuseGraph = cacheGraph && build == 1;
                AssertVerboseEventLogged(LogEventId.StartCheckingForPipGraphReuse, cacheGraph ? 1 : 0);
                AssertInformationalEventLogged(FrontEndEventId.FrontEndStartEvaluateValues, shouldReuseGraph ? 0 : 1);
                AssertInformationalEventLogged(LogEventId.FetchedSerializedGraphFromCache, shouldReuseGraph ? 1 : 0);
                AssertVerboseEventLogged(LogEventId.EndSerializingPipGraph, shouldReuseGraph ? 0 : 1);
                AssertVerboseEventLogged(LogEventId.PipGraphIdentfier, shouldReuseGraph ? 0 : 1);
                XAssert.AreEqual(shouldReuseGraph, TestHooks.GraphReuseResult?.IsFullReuse ?? false);

                if (!cacheGraph)
                {
                    XAssert.IsNull(TestHooks.GraphReuseResult);
                }
            }
        }

        /// <summary>
        /// A build can finish (e.g., with all cache hits) before its remote workers had a chance to attach. Those workers were not needed,
        /// so they must not be reported as problematic: that would fail a successful build with an internal error once enough of them are counted.
        /// Workers that did not attach within the minimum attachment wait are still reported.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnattachedWorkersAreOnlyProblematicAfterMinimumAttachmentWait(bool minimumAttachmentWaitElapsed)
        {
            // The build is terminated due to problematic workers only when there are at least 4 remote workers
            const int RemoteWorkerCount = 4;

            SetupTestData();
            ConfigureInMemoryCache(new TestCache());

            Configuration.Distribution.BuildRole = DistributedBuildRoles.Orchestrator;
            // No worker ever says hello to the orchestrator, so none of them attaches
            Configuration.Distribution.DynamicBuildWorkerSlots = RemoteWorkerCount;
            Configuration.Distribution.GrpcEncryptionEnabled = false;
            Configuration.Distribution.EarlyWorkerRelease = false;
            // Finish the build as soon as the pips are done instead of waiting for workers to attach
            Configuration.Distribution.LowWorkersWarningThreshold = 1;

            var minimumAttachmentWait = EngineEnvironmentSettings.MinimumWaitForRemoteWorker.Value;
            try
            {
                if (minimumAttachmentWaitElapsed)
                {
                    EngineEnvironmentSettings.MinimumWaitForRemoteWorker.Value = TimeSpan.Zero;
                }

                RunEngine(expectSuccess: !minimumAttachmentWaitElapsed);
            }
            finally
            {
                EngineEnvironmentSettings.MinimumWaitForRemoteWorker.Value = minimumAttachmentWait;
            }

            if (minimumAttachmentWaitElapsed)
            {
                AssertWarningEventLogged(SchedulerLogEventId.ProblematicWorkerExit, RemoteWorkerCount);
                AssertErrorEventLogged(SchedulerLogEventId.HighCountProblematicWorkers);
                AssertErrorEventLogged(SchedulerLogEventId.TerminatingDueToInternalError);
            }
            else
            {
                AssertVerboseEventLogged(LogEventId.DistributionWorkerStoppedBeforeAttachment, RemoteWorkerCount);
            }
        }

        /// <summary>
        /// Test the environment variable case sensitivity in graph cache
        /// On windows, a value contains path is case insensitive.
        /// On Linux, a value is always case sensitive.
        /// </summary>
        [Fact]
        public void TestEnvValueCaseInGraphCache()
        {
            const string MountName = "MyMountTest";
            const string ModuleName = nameof(TestEnvValueCaseInGraphCache);
            const string EnvVarName1 = "TestEnvVar1";
            const string EnvVarName2 = "TestEnvVar2";
            const string SourceDir = "Src";

            var sourceRootPath = Configuration.Layout.SourceDirectory.ToString(Context.PathTable);
            var sourceDirPath = Path.Combine(sourceRootPath, SourceDir);
            Directory.CreateDirectory(sourceDirPath);
            File.WriteAllText(Path.Combine(sourceDirPath, "file.txt"), "Test");

            // Setup cache
            ConfigureInMemoryCache(new TestCache());

            SetupPipsWithEnvironmentAccess(ModuleName, new string[] { EnvVarName1, EnvVarName2 });
            SetConfigForPipsWithMountAndEnvironmentAccess(MountName, sourceDirPath, ModuleName);
            
            Configuration.Cache.CacheGraph = true;
            Configuration.Cache.AllowFetchingCachedGraphFromContentCache = true;
            Configuration.Cache.Incremental = true;
            Configuration.Startup.Properties.Add(EnvVarName1, "Env1");
            Configuration.Startup.Properties.Add(EnvVarName2, "B:\\TestPath");

            RunEngine("First Build");
            AssertInformationalEventLogged(FrontEndEventId.FrontEndStartEvaluateValues);
            AssertInformationalEventLogged(LogEventId.EndSerializingPipGraph);

            Configuration.Startup.Properties[EnvVarName2] = "B:\\testpath";

            // Tracks the number of times we expect to see the graph cache environment variable mismatch even logged
            int allowedMismatchInputInGraphCounter = 0;
            // Message gets logged once for each cached graph provider (CompatibleGet, ExactGet, Store)
            const int CachedGraphProviderCount = 3;

            RunEngine("Second Build");
            if (OperatingSystemHelper.IsWindowsOS)
            {
                // path value is case insensitive on Windows. Cache graph didn't get rebuild
                AssertInformationalEventLogged(FrontEndEventId.FrontEndStartEvaluateValues, 0);
                AssertVerboseEventLogged(LogEventId.MismatchInputInGraphInputDescriptor, allowedMismatchInputInGraphCounter, false);
            }
            else
            {
                allowedMismatchInputInGraphCounter += CachedGraphProviderCount;
                AssertInformationalEventLogged(FrontEndEventId.FrontEndStartEvaluateValues);
                AssertInformationalEventLogged(LogEventId.EndSerializingPipGraph);
                AssertVerboseEventLogged(LogEventId.MismatchInputInGraphInputDescriptor, allowedMismatchInputInGraphCounter);
            }
            
            Configuration.Startup.Properties[EnvVarName1] = "env1";
            allowedMismatchInputInGraphCounter += CachedGraphProviderCount;

            RunEngine("Third Build");
            AssertInformationalEventLogged(FrontEndEventId.FrontEndStartEvaluateValues);
            AssertInformationalEventLogged(LogEventId.EndSerializingPipGraph);
            AssertVerboseEventLogged(LogEventId.MismatchInputInGraphInputDescriptor, count: allowedMismatchInputInGraphCounter);
        }

        /// <summary>
        /// Check the handling of retained engine output directories.
        /// Ensures that if the `BuildXLCurrentLog` directory exists, it is renamed with a timestamp, and a new log directory is created.
        /// </summary>
        [Fact]
        public void TestCreateOutputDirectories()
        {
            // Create a path similar to Out/BuildXLCurrentLog
            // Set up root and output paths for testing directory creation.
            var outPath = Combine(AbsolutePath.Create(Context.PathTable, TemporaryDirectory), "Out");
            var buildXLCurrentLogPath = Combine(outPath, "BuildXLCurrentLog");

            try
            {
                // Set the redirectedLogsDirectory path.
                Configuration.Logging.RedirectedLogsDirectory = buildXLCurrentLogPath;

                var moveDeleteTempDirectoryName = Path.Combine(Configuration.Layout.ObjectDirectory.ToString(Context.PathTable), "MoveDeleteTempDirectoryName");

                // Create and ensure that the redirectedLogsDirectory exists
                var redirectedLogsDirectory = Configuration.Logging.RedirectedLogsDirectory.ToString(Context.PathTable);
                Directory.CreateDirectory(redirectedLogsDirectory);
                XAssert.IsTrue(Directory.Exists(redirectedLogsDirectory));

                // Add a dummy file to redirectedLogsDirectory
                // Out/BuildXLCurrentLog/dummyFile.txt
                string testFilePath = Path.Combine(redirectedLogsDirectory, "dummyFile.txt");
                File.WriteAllText(testFilePath, "This is a test file.");

                var directoryRedirectionTracker = BuildXLEngine.CreateOutputDirectories(Context.PathTable, LoggingContext, Configuration, moveDeleteTempDirectoryName, out var success);
                XAssert.IsTrue(success);

                // The retained engine output directory is expected to contain the timestamp in the folder name.
                // We expect the both the retained directory and the new engine output directory to be present.
                // Ex: BuildXLCurrentLog and BuildXLCurrrentLog_moved_20240909_0000000 should be present.
                var expectedDatePart = DateTime.Now.ToString("yyyyMMdd");

                var outFolderContents = Directory.GetDirectories(outPath.ToString(Context.PathTable));

                // Retained directory should exist in Linux as well.
                // There is an existing bug in Linux where the retained directory is getting deleted and a new symlink is being created, resulting in the loss of retained directory logs.
                // Although this does not cause BXL to crash, but we expect BuildXL to scrub only the directories it creates, the bug needs to be investigated further, so disabling this behavior on Linux for now.
                if (OperatingSystemHelper.IsWindowsOS)
                {
                    bool timestampedFolderExists = outFolderContents.Any(dir => dir.Contains($"BuildXLCurrentLog_moved_{expectedDatePart}"));
                    XAssert.IsTrue(timestampedFolderExists, $"The directory with expected date '{expectedDatePart}' should have been created.");
                }

                // Newly created directory should also exist.
                bool buildXLCurrentLogFolderExists = outFolderContents.Any(dir =>
                                                        Path.GetFileName(dir).Equals("BuildXLCurrentLog", StringComparison.OrdinalIgnoreCase));
                XAssert.IsTrue(buildXLCurrentLogFolderExists, $"The directory '{buildXLCurrentLogFolderExists}' should have been created.");               
            }
            finally
            {
                // Delete the created directories in the unit test.
                FileUtilities.DeleteDirectoryContents(outPath.ToString(Context.PathTable), deleteRootDirectory: true);
            }
        }

        private void SetupPipsWithEnvironmentAccess(string moduleName, string[] environmentVarName)
        {
            var writenEnvVar = string.Join(",", environmentVarName.Select(e => $@"Environment.getStringValue('{e}')"));

            var spec = I(
                $@"
import {{Transformer}} from 'Sdk.Transformers';

const outputDirectory = Context.getNewOutputDirectory('{moduleName}');
export const writeFile = Transformer.writeAllLines(p`${{outputDirectory}}/write.out`, [{writenEnvVar}]);
");
            AddModule(moduleName, ("spec.dsc", spec));
        }

        private void SetupTestData()
        {
            var spec0 = @"
import {Artifact, Cmd, Tool, Transformer} from 'Sdk.Transformers';

namespace Namespace1.MyValueInTheSameNamespace {
    const subnamespace = 'MyValue';
}

namespace Namespace2 {
    const valueInOtherNamespace = 'MyValue';
}

namespace Namespace1 {
    export const value1 = 'Value from current module which is private';
}

const step1 = Transformer.writeAllLines(
    p`obj/a.txt`,
    [
        Namespace1.value1,
    ]
);
";
            var spec1 = @"
@@public
export const value1 = 'Value from module1';
";

            AddModule("Module0", ("spec0.dsc", spec0), placeInRoot: true);
            AddModule("Module1", ("spec1.dsc", spec1));
        }

        private static string SpecWithOpaques()
        {
            return @"
import {Artifact, Cmd, Tool, Transformer} from 'Sdk.Transformers';

const exclusiveOpaque: Directory = d`obj/exclusive`;
const sharedOpaque: Directory = d`obj/shared`;

export const cmdTool: Transformer.ToolDefinition = {" +
    $"exe: f`{(OperatingSystemHelper.IsUnixOS ? "/bin/sh" : @"${Environment.getPathValue(""COMSPEC"")}")}`"
+ @"};

const pip = Transformer.execute({
    tool: cmdTool,
    workingDirectory: d`.`,
    arguments : [],
    outputs:[
        p`obj/foo.txt`,
		{directory: exclusiveOpaque, kind: ""exclusive""},
        {directory: sharedOpaque, kind: ""shared""},
    ],
});
";
        }

        private static void AssertSuccess<T>(Possible<T, Failure> possible)
        {
            Assert.True(possible.Succeeded);
        }

        private void SetConfigForPipsWithMountAndEnvironmentAccess(string mountName, string mountPath, string moduleName)
        {
            SetConfig(I(
               $@"
config({{
    modules: [f`./{moduleName}/module.config.dsc`],
    mounts: [
        {{
            name: a`{mountName}`,
            path: p`{mountPath}`,
            trackSourceFileChanges: true,
            isWritable: true,
            isReadable: true
        }},
     ]
}});"));
        }
    }
}
