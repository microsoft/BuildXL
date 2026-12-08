// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.ContractsLight;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Cache.ContentStore.Grpc;
using BuildXL.Cache.ContentStore.Interfaces.Sessions;
using BuildXL.Cache.ContentStore.Service.Grpc;
using BuildXL.Cache.MemoizationStore.Interfaces.Sessions;
using BuildXL.Engine.Cache;
using BuildXL.Engine.Cache.Fingerprints;
using BuildXL.Engine.Distribution;
using BuildXL.Engine.Distribution.Grpc;
using BuildXL.Engine.Recovery;
using BuildXL.Engine.Tracing;
using BuildXL.FrontEnd.Script.Constants;
using BuildXL.FrontEnd.Sdk;
using BuildXL.Ide.Generator;
using BuildXL.Native.IO;
using BuildXL.Pips;
using BuildXL.Pips.DirectedGraph;
using BuildXL.Pips.Filter;
using BuildXL.Pips.Graph;
using BuildXL.Pips.Operations;
using BuildXL.Processes;
using BuildXL.Processes.External;
using BuildXL.ProcessPipExecutor;
using BuildXL.Scheduler;
using BuildXL.Storage;
using BuildXL.Storage.Fingerprints;
using BuildXL.Tracing;
using BuildXL.Utilities;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Core.Tasks;
using BuildXL.Utilities.Core.Tracing;
using BuildXL.Utilities.Instrumentation.Common;
using BuildXL.Utilities.Tracing;
using BuildXL.ViewModel;
using Microsoft.Win32.SafeHandles;
using static BuildXL.Utilities.Core.BuildParameters;
using static BuildXL.Utilities.Core.FormattableStringEx;
using IOneBuildModuleConfiguration = BuildXL.Utilities.Configuration.IModuleConfiguration;
using Logger = BuildXL.Engine.Tracing.Logger;
using LogsArtifact = BuildXL.Scheduler.Tracing.LogsArtifact;

namespace BuildXL.Engine
{
    /// <summary>
    /// BuildXL dependency evaluation engine.
    /// </summary>
    [SuppressMessage("Microsoft.Design", "CA1001:TypesThatOwnDisposableFieldsShouldBeDisposable")]
    public sealed partial class BuildXLEngine
    {
        /// <summary>
        /// Class that contains hooks for test to inspect the internal state
        /// while not having to hold on to the state after it is needed in regular executions
        /// </summary>
        internal EngineTestHooksData TestHooks { get; set; }

        /// <summary>
        /// Manages interactions with workers/coordinator for distributed builds.
        /// Exists only when engine runs in orchestrator mode.
        /// </summary>
        private readonly OrchestratorService m_orchestratorService;

        /// <summary>
        /// The worker service - exists only when the engine runs in worker mode.
        /// </summary>
        private readonly WorkerService m_workerService;

        /// <summary>
        /// Common representation of current distribution service
        /// </summary>
        private readonly DistributionService m_distributionService;

        /// <summary>
        /// This holds the state that the engine needs to hand down to the components it hosts.
        /// </summary>
        public EngineContext Context;

        /// <summary>
        /// BuildXLEngine configuration
        /// </summary>
        /// <remarks>
        /// This object is not readonly because it is reset when we load a cached graph.
        /// Then we have a better new PathTable loaded from disk, so the paths in the configuration are moot then.
        /// When we reload the new configuration, the cache is responsible to set the right path.
        /// </remarks>
        public IConfiguration Configuration { get; private set; }

        private readonly IConsole m_console;

        /// <summary>
        /// The startup configuration
        /// </summary>
        /// <remarks>
        /// Only used for:
        ///     SnapshotCollector
        ///     Graph Caching fingerprinting logic
        ///     Pip Filtering
        /// </remarks>
        private ICommandLineConfiguration m_initialCommandLineConfiguration;

        /// <summary>
        /// The factory used to create an <see cref="IFrontEndController"/>.
        /// </summary>
        /// <remarks>
        /// Only used for graph patching: when <see cref="EngineContext"/> is reloaded from disk,
        /// the old one (used to originally create a <see cref="IFrontEndController"/>) is invalidated,
        /// so a new <see cref="IFrontEndController"/> must be created (using this factory) for the
        /// newly reloaded engine context.
        /// </remarks>
        private readonly IFrontEndControllerFactory m_frontEndControllerFactory;

        /// <summary>
        /// The FrontEnd controller
        /// </summary>
        internal IFrontEndController FrontEndController { get; private set; }

        /// <summary>
        /// FileContentTable used for retrieving file hash information.
        /// When created via background loading, the table is immediately usable
        /// but may report cache misses for entries not yet loaded from disk.
        /// </summary>
        private FileContentTable FileContentTable { get; set; }

        private enum FileContentTableType { Stub, FromFileOrNew, FromEngineState }

        private Task<bool> m_graphCacheContentCachePut;

        private Task m_executionLogGraphCopy;
        private Task m_previousInputFilesCopy;

        #region External inspectors to the engine

        /// <summary>
        /// The visualization information
        /// </summary>
        private BuildViewModel m_buildViewModel;

        #endregion External inspectors to the engine

        /// <summary>
        /// UTC time of when the process started
        /// </summary>
        private readonly DateTime m_processStartTimeUtc;

        /// <summary>
        /// Path translator for logging.
        /// </summary>
        private readonly PathTranslator m_translator;

        /// <summary>
        /// Root translator to use to translate paths for caching
        /// </summary>
        private readonly RootTranslator m_rootTranslator;

        /// <summary>
        /// Directory translator.
        /// </summary>
        private readonly DirectoryTranslator m_directoryTranslator;

        /// <summary>
        /// Default cache config file name.
        /// </summary>
        internal const string DefaultCacheConfigFileName = "DefaultCacheConfig.json";

        /// <summary>
        /// Name of temp directory used for file move-deletes
        /// </summary>
        private const string MoveDeleteTempDirectoryName = "MoveDeletionTemp";

        /// <summary>
        /// Full string path of the temp directory used for file move-deletes
        /// </summary>
        private readonly string m_moveDeleteTempDirectory;

        /// <summary>
        /// TempCleaner responsible for cleaning registered directories or files in the background.
        /// This is owned by the outermost layer that calls <see cref="FileUtilities.DeleteFile(string, bool, ITempCleaner)"/>, the engine.
        /// </summary>
        private TempCleaner m_tempCleaner;

        /// <summary>
        /// Performance info used for logging at the app level
        /// </summary>
        private readonly EnginePerformanceInfo m_enginePerformanceInfo = new EnginePerformanceInfo();

        /// <summary>
        /// TrackingEventListener for failing the build when FileAccessErrors are not breaking the build.
        /// </summary>
        private readonly TrackingEventListener m_trackingEventListener;

        /// <summary>
        /// Whether to remember all changed inputs in <see cref="InputTracker.ChangedFiles"/>
        /// (used in <see cref="CheckIfAvailableInputsToGraphMatchPreviousRun"/>).
        /// </summary>
        private readonly bool m_rememberAllChangedTrackedInputs;

        /// <summary>
        /// Commit id of from build info.
        /// </summary>
        /// <remarks>
        /// This is only populate on official builds, on developer builds this null
        /// </remarks>
        [AllowNull]
        private readonly string m_commitId;

        /// <summary>
        /// The version from build info.
        /// </summary>
        /// <remarks>
        /// This is only populate on official builds, on developer builds this null
        /// </remarks>
        [AllowNull]
        private readonly string m_buildVersion;

        private bool IsDistributedOrchestrator => Configuration.Distribution.BuildRole.IsOrchestrator();

        private bool IsDistributedWorker => Configuration.Distribution.BuildRole == DistributedBuildRoles.Worker;

        /// <summary>
        /// PipSpecificPropertiesConfig
        /// </summary>
        private readonly PipSpecificPropertiesConfig m_pipSpecificPropertiesConfig;

        /// <summary>
        /// Stores the original user profile path for the application.
        /// </summary>
        /// <remarks>
        /// This field is used to retain the initial user profile path before any modifications are made
        /// </remarks>
        private static readonly Lazy<string> s_originalUserProfilePath = new Lazy<string>(() => SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.UserProfile));

        /// <summary>
        /// Private constructor. Please use BuildXLEngine.Create
        /// </summary>
        private BuildXLEngine(
            LoggingContext loggingContext,
            EngineContext context,
            IConfiguration configuration,
            ICommandLineConfiguration initialConfig, // some configuration options are still only on the initialConfig. When cleaned up this argument and member should be removed.
            IFrontEndControllerFactory frontEndControllerFactory,
            IFrontEndController frontEndController,
            BuildViewModel buildViewModel,
            PerformanceCollector collector,
            DateTime? processStartTimeUtc,
            TrackingEventListener trackingEventListener,
            bool rememberAllChangedTrackedInputs,
            [AllowNull] string commitId,
            [AllowNull] string buildVersion,
            IConsole console = null)
        {
            Contract.Requires(context != null);
            Contract.Requires(configuration != null);
            Contract.Requires(initialConfig != null);

            BuildXL.Cache.ContentStore.Logging.Logger logger = null;
            GrpcEnvironmentOptions.GrpcVerbosity grpcVerbosity = GrpcEnvironmentOptions.GrpcVerbosity.Disabled;
            List<string> grpcTrace = null;
            if (EngineEnvironmentSettings.GrpcVerbosityEnabled)
            {
                var fileLogger = new BuildXL.Cache.ContentStore.Logging.FileLog(configuration.Logging.RpcLog.ToString(context.PathTable) + ".grpc");
                // Using async logging to avoid making IO work synchronously on a hot path.
                logger = new BuildXL.Cache.ContentStore.Logging.Logger(synchronous: false, fileLogger);
                grpcVerbosity = (GrpcEnvironmentOptions.GrpcVerbosity?)EngineEnvironmentSettings.GrpcVerbosityLevel.Value ?? GrpcEnvironmentOptions.GrpcVerbosity.Error;
                var grpcTraceString = EngineEnvironmentSettings.GrpcTraceList.Value ?? "all";
                grpcTrace = grpcTraceString.Split(',').ToList();

                // gRPC.NET uses a different logging mechanism, we enable it per-client in the ClientConnectionManager
                ClientConnectionManager.EnableVerboseLogging(configuration.Logging.RpcLog.ToString(context.PathTable), grpcVerbosity);
            }

            GrpcEnvironment.Initialize(logger: logger, options: new GrpcEnvironmentOptions { 
                LoggingVerbosity = grpcVerbosity,
                Trace = grpcTrace
            });


            Logger.Log.GrpcSettings(
                loggingContext,
                (int)GrpcSettings.CallTimeout.TotalMinutes,
                (int)GrpcSettings.WorkerAttachTimeout.TotalMinutes);

            if (!string.IsNullOrEmpty(initialConfig.Startup.ChosenABTestingKey))
            {
                string chosenABTestingArgs = initialConfig.Startup.ABTestingArgs[initialConfig.Startup.ChosenABTestingKey];
                Logger.Log.ChosenABTesting(
                    loggingContext,
                    initialConfig.Startup.ChosenABTestingKey,
                    chosenABTestingArgs);
            }

            Context = context;
            Configuration = configuration;
            
            m_console = console;
            m_initialCommandLineConfiguration = initialConfig;
            m_frontEndControllerFactory = frontEndControllerFactory;
            FrontEndController = frontEndController;
            m_processStartTimeUtc = processStartTimeUtc ?? DateTime.UtcNow;
            m_trackingEventListener = trackingEventListener;
            m_rememberAllChangedTrackedInputs = rememberAllChangedTrackedInputs;

            var distributedInvocationId = new DistributedInvocationId(
                Configuration.Logging.RelatedActivityId ?? "00000000-0000-0000-0000-000000000000",  // Can be null in non-distributed builds or if left unspecified
                Configuration.Logging.Environment.ToString(),
                buildVersion ?? "DevBuild");

            if (IsDistributedOrchestrator)
            {
                m_orchestratorService = new OrchestratorService(Configuration, loggingContext, distributedInvocationId, Context);
                m_distributionService = m_orchestratorService;
            }
            else if (IsDistributedWorker)
            {
                m_workerService = new WorkerService(
                    loggingContext,
                    Configuration,
                    distributedInvocationId);
                m_distributionService = m_workerService;
            }

            PathTranslator.CreateIfEnabled(configuration.Logging.SubstTarget, configuration.Logging.SubstSource, Context.PathTable, out m_translator);
            m_directoryTranslator = CreateDirectoryTranslator(Configuration);
            m_rootTranslator = new RootTranslator(m_directoryTranslator.GetReverseTranslator());
            
            m_collector = collector;
            m_commitId = commitId;
            m_buildVersion = buildVersion;
            m_buildViewModel = buildViewModel;
            var loggingConfig = Configuration.Logging;
            if (loggingConfig.OptimizeConsoleOutputForAzureDevOps || loggingConfig.OptimizeVsoAnnotationsForAzureDevOps)
            {
                // A combination of stageId and Label is used to uniquely identify each of the .Summary.md files in ADO.
                List<string> components = new List<string>(2);
                string tempRetriever;
                if (configuration.Logging.TraceInfo.TryGetValue(CaptureBuildProperties.StageIdKey, out tempRetriever))
                {
                    components.Add(tempRetriever);
                }

                if (configuration.Logging.TraceInfo.TryGetValue(CaptureBuildProperties.LabelKey, out tempRetriever))
                {
                    components.Add(tempRetriever);
                }

                var summaryFileName = components.Count > 0 ? string.Join(" - ", components) : loggingConfig.LogPrefix;
                string filePath = Path.Combine(loggingConfig.LogsDirectory.ToString(Context.PathTable), summaryFileName + ".Summary.md");

                // Tell the build viewmodel to collect a builder summary which we report to azure devops.
                m_buildViewModel.BuildSummary = new BuildSummary(filePath);
            }
            // Designate a temp directory under ObjectDirectory for FileUtilities to move files to during deletion attempts
            m_moveDeleteTempDirectory = Path.Combine(configuration.Layout.ObjectDirectory.ToString(context.PathTable), MoveDeleteTempDirectoryName);

            SandboxedProcess.SetMaxWorkingSetToPeakBeforeResume(EngineEnvironmentSettings.SetMaxWorkingSetToPeakBeforeResume.Value);
            PipeReaderFactory.SetKind(EngineEnvironmentSettings.SandboxAsyncPipeReaderKind.Value);
            m_pipSpecificPropertiesConfig = new PipSpecificPropertiesConfig(Configuration.Engine.PipSpecificPropertyAndValues);
        }

        /// <summary>
        /// Constructs a new engine
        /// </summary>
        public static BuildXLEngine Create(
            LoggingContext loggingContext,
            EngineContext context,
            ICommandLineConfiguration initialCommandLineConfiguration,
            IFrontEndControllerFactory frontEndControllerFactory,
            BuildViewModel buildViewModel,
            PerformanceCollector collector = null,
            DateTime? processStartTimeUtc = null,
            TrackingEventListener trackingEventListener = null,
            bool rememberAllChangedTrackedInputs = false,
            string commitId = null,
            string buildVersion = null,
            IConsole console = null)
        {
            Contract.Requires(context != null);
            Contract.Requires(buildViewModel != null);
            Contract.Requires(initialCommandLineConfiguration != null);
            Contract.Requires(initialCommandLineConfiguration.Layout != null);
            Contract.Requires(initialCommandLineConfiguration.Layout.PrimaryConfigFile.IsValid, "The caller is responsible for making sure the initial layout is properly configured by calling PopulateLoggingAndLayoutConfiguration on the config.");
            Contract.Requires(initialCommandLineConfiguration.Layout.BuildEngineDirectory.IsValid, "The caller is responsible for making sure the initial layout is properly configured by calling PopulateLoggingAndLayoutConfiguration on the config.");

            // Engine is responsible for front-end construction.
            // This helps to release all front-end related memory right after evaluation phase.
            var frontEndController = frontEndControllerFactory.Create(context.PathTable, context.SymbolTable);
            if (frontEndController == null)
            {
                return null;
            }
            // Use a copy of the provided configuration. The engine mutates the configuration and invalidates old copies
            // as a safety mechanism against using out of date references. An external consumer of the engine may want
            // to use the same config for multiple engine runs. So make a copy here to avoid invalidating the config
            // object that a consumer may want to use later
            var mutableInitialConfig = new CommandLineConfiguration(initialCommandLineConfiguration);
            if (!ModifyConfigurationForCloudbuild(mutableInitialConfig, true, context.PathTable, loggingContext))
            {
                return null;
            }
            initialCommandLineConfiguration = mutableInitialConfig;
            var frontEndContext = context.ToFrontEndContext(loggingContext, initialCommandLineConfiguration.FrontEnd);
            frontEndController.InitializeHost(frontEndContext, initialCommandLineConfiguration);

            ConfigurationImpl configuration;
            using (PerformanceMeasurement.StartWithoutStatistic(
                loggingContext,
                Logger.Log.StartParseConfig,
                Logger.Log.EndParseConfig))
            {
                var configurationEngine = new BasicFrontEndEngineAbstraction(context.PathTable, context.FileSystem, initialCommandLineConfiguration);
                if (!configurationEngine.TryPopulateWithDefaultMountsTable(loggingContext, context, initialCommandLineConfiguration, initialCommandLineConfiguration.Startup.Properties))
                {
                    Contract.Assert(loggingContext.ErrorWasLogged);
                    return null;
                }

                var parsedConfiguration = frontEndController.ParseConfig(configurationEngine, initialCommandLineConfiguration);
                if (parsedConfiguration == null)
                {
                    return null;
                }

                configuration = new ConfigurationImpl(parsedConfiguration);
            }

            PopulateFileSystemCapabilities(initialCommandLineConfiguration, context.PathTable);

            // No need to call PopulateLoggingAndLayoutConfiguration, the caller is responsible for calling this.
            if (!PopulateAndValidateConfiguration(configuration, initialCommandLineConfiguration, context.PathTable, loggingContext))
            {
                Contract.Assume(loggingContext.ErrorWasLogged, "Engine configuration failed the validation, but no error was logged.");
                return null;
            }

            return new BuildXLEngine(
                loggingContext,
                context,
                configuration,
                initialCommandLineConfiguration,
                frontEndControllerFactory,
                frontEndController,
                buildViewModel,
                collector,
                processStartTimeUtc,
                trackingEventListener,
                rememberAllChangedTrackedInputs,
                commitId,
                buildVersion,
                console);
        }

        /// <summary>
        /// Applies directory junctions and redirection needed for cloudbuild
        /// </summary>
        /// <param name="mutableInitialConfig">Initial configuration</param>
        /// <param name="createProfileRedirectionJunctions">If true, create directory junctions on disk for user profile redirection.  If false, just set the variables for redirection, but don't create the directories</param>
        /// <param name="pathTable">Path table</param>
        /// <param name="loggingContext">Logging context</param>
        /// <returns>True if successful</returns>
        public static bool ModifyConfigurationForCloudbuild(CommandLineConfiguration mutableInitialConfig, bool createProfileRedirectionJunctions, PathTable pathTable, LoggingContext loggingContext)
        {
            if (mutableInitialConfig.InCloudBuild())
            {
                NormalizeCloudBuildEnvironmentPaths(pathTable, mutableInitialConfig);
                InjectDirectoryTranslationValuesIntoEnvironment(pathTable, mutableInitialConfig);
            }

            if (mutableInitialConfig.Layout.RedirectedUserProfileJunctionRoot.IsValid && !OperatingSystemHelper.IsUnixOS)
            {
                if (!RedirectUserProfileDirectory(
                    mutableInitialConfig.Layout.RedirectedUserProfileJunctionRoot,
                    mutableInitialConfig.Engine.DirectoriesToTranslate,
                    mutableInitialConfig.Startup.Properties,
                    SpecialFolderUtilities.InitRedirectedUserProfilePaths,
                    createProfileRedirectionJunctions,
                    pathTable,
                    loggingContext))
                {
                    Contract.Assume(loggingContext.ErrorWasLogged, "Failed to redirect user profile, but no error was logged.");
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Normalizes environment variable paths that contain a CloudBuild session id so that builds running in
        /// CloudBuild produce stable, session-independent paths.
        /// </summary>
        /// <remarks>
        /// Environment variables set by CloudBuild can embed a per-session directory (e.g. <c>d:\dbs\sh\enlistment\timestamp\</c>).
        /// These are rewritten to a canonical, session-independent form so that path-dependent state (such as fingerprints)
        /// remains stable across builds.
        /// </remarks>
        private static void NormalizeCloudBuildEnvironmentPaths(PathTable pathTable, CommandLineConfiguration commandLineConfiguration)
        {
            Contract.Requires(commandLineConfiguration != null);
            Contract.Requires(commandLineConfiguration.InCloudBuild());

            // Replace directories in environment containing CloudBuild session id with the one without.
            // The environment variables that have been identified so far are the following:
            // - BUILDXL_DROP_CONFIG
            // - __CLOUDBUILD_AUTH_HELPER_CONFIG__
            // - __CREDENTIAL_PROVIDER_LOG_DIR
            var regex = new Regex(@"d:\\dbs\\sh\\(?<enlistmentShortName>\w+)\\[0-9]+_[0-9]+(_[0-9]+)?\\", RegexOptions.IgnoreCase);
            const string Replacement = @"K:\dbs\sh\${enlistmentShortName}\b\";

            bool checkedHasDirectoryTranslation = false;

            foreach (DictionaryEntry envVar in Environment.GetEnvironmentVariables())
            {
                var key = (string)envVar.Key;
                string value = (string)envVar.Value;

                if (DisallowedTempVariables.Contains(key))
                {
                    // Skip for disallowed temp variables.
                    continue;
                }

                if (commandLineConfiguration.Startup.Properties.ContainsKey(key))
                {
                    // Skip if it is explicitly specified by users.
                    continue;
                }

                if (string.Equals(key, "SystemRoot", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "windir", StringComparison.OrdinalIgnoreCase))
                {
                    // Normalize %SystemRoot% and %WinDir%.
                    commandLineConfiguration.Startup.Properties.Add(key.ToCanonicalizedEnvVar(), value.ToCanonicalizedPath());
                    continue;
                }

                if (!string.IsNullOrEmpty(value))
                {
                    var replacedValue = regex.Replace(value, Replacement);
                    if (!checkedHasDirectoryTranslation && replacedValue != value)
                    {
                        var sessionDirMatch = regex.Matches(value)[0];
                        var sessionDir = sessionDirMatch.Value;
                        var fixedSsdSessionDir = sessionDirMatch.Result(Replacement);

                        var sessionDirPath = AbsolutePath.Create(pathTable, sessionDir);
                        var fixedSsdSessionDirPath = AbsolutePath.Create(pathTable, fixedSsdSessionDir);

                        if (!Directory.Exists(fixedSsdSessionDir))
                        {
                            continue;
                        }

                        foreach (var directoryTranslation in commandLineConfiguration.Engine.DirectoriesToTranslate)
                        {
                            // Check for directory translation between the paths.
                            if ((sessionDirPath == directoryTranslation.FromPath && fixedSsdSessionDirPath == directoryTranslation.ToPath) ||
                                (fixedSsdSessionDirPath == directoryTranslation.FromPath && sessionDirPath == directoryTranslation.ToPath))
                            {
                                checkedHasDirectoryTranslation = true;
                            }
                        }

                        if (!checkedHasDirectoryTranslation)
                        {
                            continue;
                        }
                    }
                    commandLineConfiguration.Startup.Properties.Add(key, replacedValue);
                }
            }
        }

        /// <summary>
        /// The CloudBuild CI setup runs with several directory translations in place to enable transparent caching over the use of junctions. When full reparse point
        /// resolving is enabled, the junction target values would cause DFAs in some of our test suites. We inject the directory translations into the environment here,
        /// so tests can use that data and detours behaves properly / does not resolve reparse points that are affected by directory translations.
        /// </summary>
        private static void InjectDirectoryTranslationValuesIntoEnvironment(PathTable pathTable, CommandLineConfiguration commandLineConfiguration)
        {
            var translations = new List<DirectoryTranslator.Translation>(commandLineConfiguration.Engine.DirectoriesToTranslate.Count + 1)
            {
                new DirectoryTranslator.Translation(commandLineConfiguration.Logging.SubstSource.ToString(pathTable), commandLineConfiguration.Logging.SubstTarget.ToString(pathTable))
            };
            translations.AddRange(commandLineConfiguration.Engine.DirectoriesToTranslate.Select(d => new DirectoryTranslator.Translation(d.FromPath.ToString(pathTable), d.ToPath.ToString(pathTable))));
            var (variable, value) = DirectoryTranslator.GetEnvironmentVaribleRepresentationForTranslations(translations);

            Environment.SetEnvironmentVariable(variable, value);
            commandLineConfiguration.Sandbox.GlobalUnsafePassthroughEnvironmentVariables.Add(variable);
        }

        private static AbsolutePath AppendNoIndexSuffixToLayoutDirectoryIfNeeded(PathTable pathTable, AbsolutePath directory, bool inTestMode)
        {
            if (OperatingSystemHelper.IsMacOS && !inTestMode)
            {
                if (PathAtom.TryCreate(pathTable.StringTable, Strings.Layout_DefaultNoIndexSuffix, out var suffix))
                {
                    // If we are running on macOS, we add the Layout_DefaultNoIndexSuffix to our artifact directories so Spotlight does not index their contents.
                    // This only happens if the user has not specified custom directories on the command line, in that case, we only emit a warning.
                    // This helps reducing memory and cpu usage during very involved builds.
                    if (!directory.ToString(pathTable).EndsWith(Strings.Layout_DefaultNoIndexSuffix))
                    {
                        return directory.Concat(pathTable, suffix);
                    }
                }
            }

            return directory;
        }

        /// <summary>
        /// Apps should call this method to ensure that the logging and layout parts of the config are properly populated.
        /// </summary>
        /// <remarks>
        /// When modifying the config object in this function and adding more implicit settings, please review this entire function and PopulateConfiguration
        /// To make sure that there is no foul interplay between feature A turning feature X on and feature B turning feature X off. I.e., what should happen when A and B are both enabled.
        /// </remarks>
        public static void PopulateLoggingAndLayoutConfiguration(CommandLineConfiguration mutableConfig, PathTable pathTable, string bxlExeLocation, bool inTestMode = false)
        {
            Contract.Requires(mutableConfig != null);

            var primaryConfigFile = mutableConfig.Startup.ConfigFile;
            var layout = mutableConfig.Layout;
            var logging = mutableConfig.Logging;

            // Configure layout inferred values.
            if (!layout.PrimaryConfigFile.IsValid)
            {
                layout.PrimaryConfigFile = primaryConfigFile;
            }

            if (!layout.SourceDirectory.IsValid)
            {
                layout.SourceDirectory = primaryConfigFile.GetParent(pathTable);
            }

            if (!layout.OutputDirectory.IsValid)
            {
                layout.OutputDirectory = layout.SourceDirectory.Combine(pathTable, Strings.Layout_DefaultOutputFolderName);
            }

            if (!layout.ObjectDirectory.IsValid)
            {
                var objectDirectory = layout.OutputDirectory.Combine(pathTable, Strings.Layout_DefaultObjectsFolderName);
                layout.ObjectDirectory = AppendNoIndexSuffixToLayoutDirectoryIfNeeded(pathTable, objectDirectory, inTestMode);
            }

            if (!layout.RedirectedDirectory.IsValid)
            {
                // By default the root of all redirected directories (that is, for pips running in containers) is directly under object root
                // with a well-known name. This allows for easily identifying if a file is a redirected one.
                var redirectedDirectory = layout.ObjectDirectory.Combine(pathTable, Strings.Layout_DefaultRedirectedFolderName);
                layout.RedirectedDirectory = AppendNoIndexSuffixToLayoutDirectoryIfNeeded(pathTable, redirectedDirectory, inTestMode);
            }

            if (!layout.FrontEndDirectory.IsValid)
            {
                var frontEndDirectory = layout.ObjectDirectory.GetParent(pathTable).Combine(pathTable, Strings.Layout_DefaultFrontEndFolderName);
                layout.FrontEndDirectory = AppendNoIndexSuffixToLayoutDirectoryIfNeeded(pathTable, frontEndDirectory, inTestMode);
            }

            if (!layout.CacheDirectory.IsValid)
            {
                var cacheDirectory = layout.OutputDirectory.Combine(pathTable, Strings.Layout_DefaultCacheFolderName);
                layout.CacheDirectory = AppendNoIndexSuffixToLayoutDirectoryIfNeeded(pathTable, cacheDirectory, inTestMode);
            }

            if (!layout.EngineCacheDirectory.IsValid)
            {
                var engineCacheDirectory = layout.CacheDirectory.Combine(pathTable, Strings.Layout_DefaultEngineCacheFolderName);
                layout.EngineCacheDirectory = AppendNoIndexSuffixToLayoutDirectoryIfNeeded(pathTable, engineCacheDirectory, inTestMode);
            }

            if (!layout.BuildEngineDirectory.IsValid)
            {
                var assemblyLocation = bxlExeLocation ?? AssemblyHelper.GetAssemblyLocation(typeof(BuildXLEngine).GetTypeInfo().Assembly);
                layout.BuildEngineDirectory = AbsolutePath.Create(pathTable, assemblyLocation).GetParent(pathTable);
            }

            layout.NormalizedBuildEngineDirectory = layout.EngineCacheDirectory.Combine(pathTable, Strings.Layout_NormalizedBuildEngineDirectoryName);

            if (!layout.FileContentTableFile.IsValid)
            {
                layout.FileContentTableFile = layout.EngineCacheDirectory.Combine(pathTable, Strings.Layout_DefaultFileContentTableFileName);
            }

            if (!layout.SchedulerFileChangeTrackerFile.IsValid)
            {
                if (!mutableConfig.InCloudBuild())
                {
                    // Default outside of CloudBuild or when disabled
                    layout.SchedulerFileChangeTrackerFile = layout.EngineCacheDirectory.Combine(pathTable, Scheduler.Scheduler.DefaultSchedulerFileChangeTrackerFile);
                }
                else
                {
                    // Place the scheduler change tracker file next to the file content table in cloud build
                    layout.SchedulerFileChangeTrackerFile = layout.FileContentTableFile.GetParent(pathTable).Combine(pathTable, Scheduler.Scheduler.DefaultSchedulerFileChangeTrackerFile);
                }
            }

            if (!layout.IncrementalSchedulingStateFile.IsValid)
            {
                layout.IncrementalSchedulingStateFile = layout.EngineCacheDirectory.Combine(pathTable, Scheduler.Scheduler.DefaultIncrementalSchedulingStateFile);
            }

            if (!layout.FingerprintStoreDirectory.IsValid)
            {
                layout.FingerprintStoreDirectory = layout.EngineCacheDirectory.Combine(pathTable, Scheduler.Scheduler.FingerprintStoreDirectory);
            }

            if (!layout.SharedOpaqueSidebandDirectory.IsValid)
            {
                layout.SharedOpaqueSidebandDirectory = layout.EngineCacheDirectory.Combine(pathTable, Scheduler.Scheduler.SharedOpaqueSidebandDirectory);
            }

            if (!layout.ExternalSandboxedProcessDirectory.IsValid)
            {
                layout.ExternalSandboxedProcessDirectory = layout.ObjectDirectory.Combine(pathTable, nameof(ExternalSandboxedProcess));
            }

            // Logging
            if (string.IsNullOrEmpty(logging.LogPrefix))
            {
                logging.LogPrefix = LogFileExtensions.DefaultLogPrefix;
            }

            if (!logging.LogsDirectory.IsValid)
            {
                logging.LogsDirectory = layout.OutputDirectory.Combine(pathTable, Strings.Layout_DefaultLogFolderName);
            }

            if (logging.LogsToRetain > 0)
            {
                string logsRootPath = logging.LogsDirectory.ToString(pathTable);
                string dateBasedLogName = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string uniqueLogName = dateBasedLogName;

                int idx = 1;
                while (Directory.Exists(Path.Combine(logsRootPath, uniqueLogName)))
                {
                    uniqueLogName = I($"{dateBasedLogName}.{idx}");
                    idx++;
                }

                logging.LogsDirectory = logging.LogsDirectory.Combine(pathTable, uniqueLogName);
            }

            logging.RedirectedLogsDirectory = layout.OutputDirectory.Combine(pathTable, Strings.Layout_DefaultJunctionNameTotLogFolder);

            mutableConfig.Sandbox.TimeoutDumpDirectory = logging.LogsDirectory.Combine(pathTable, "TimeoutDumps");
            mutableConfig.Sandbox.SurvivingPipProcessChildrenDumpDirectory = logging.LogsDirectory.Combine(pathTable, LogFileExtensions.SurvivingPipProcessChildrenDumpDirectory);

            logging.Log = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Log);
            logging.ErrorLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Errors);
            logging.WarningLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Warnings);
            
            logging.StatsLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Stats);
            logging.StatsPrfLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.StatsPrf);
            logging.StatusLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Status);
            logging.TraceLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Trace);

            if (logging.LogExecution)
            {
                logging.ExecutionLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Execution);
            }

            if (!logging.CacheMissLog.IsValid)
            {
                logging.CacheMissLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.CacheMissLog);
            }

            if (!logging.PipOutputLog.IsValid)
            {
                logging.PipOutputLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.PipOutputLog);
            }

            if (!logging.DevLog.IsValid)
            {
                logging.DevLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.DevLog);
            }

            if (!logging.RpcLog.IsValid)
            {
                logging.RpcLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.RpcLog);
            }

            if (!mutableConfig.Cache.CacheLogFilePath.IsValid)
            {
                mutableConfig.Cache.CacheLogFilePath = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.Cache);
            }

            if (!logging.EngineCacheLogDirectory.IsValid)
            {
                logging.EngineCacheLogDirectory = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix);
                logging.EngineCacheCorruptFilesLogDirectory = logging.EngineCacheLogDirectory.Combine(pathTable, EngineSerializer.CorruptFilesLogLocation);
            }

            if (!logging.FingerprintsLogDirectory.IsValid)
            {
                logging.FingerprintsLogDirectory = logging.LogsDirectory.Combine(pathTable, LogFileExtensions.FingerprintsLogDirectory);
            }

            if (!logging.ExecutionFingerprintStoreLogDirectory.IsValid)
            {
                logging.ExecutionFingerprintStoreLogDirectory = logging.FingerprintsLogDirectory.Combine(pathTable, Scheduler.Scheduler.FingerprintStoreDirectory);
            }

            if (!logging.CacheLookupFingerprintStoreLogDirectory.IsValid)
            {
                logging.CacheLookupFingerprintStoreLogDirectory = logging.FingerprintsLogDirectory.Combine(pathTable, Scheduler.Scheduler.FingerprintStoreDirectory + LogFileExtensions.CacheLookupFingerprintStore);
            }

            if (mutableConfig.Cache.HistoricMetadataCache != HistoricMetadataCacheMode.Disable && !logging.HistoricMetadataCacheLogDirectory.IsValid)
            {
                logging.HistoricMetadataCacheLogDirectory = logging.EngineCacheLogDirectory.Combine(pathTable, EngineSerializer.HistoricMetadataCacheLocation);
            }

            if (!logging.PluginLog.IsValid)
            {
                logging.PluginLog = logging.LogsDirectory.Combine(pathTable, logging.LogPrefix + LogFileExtensions.PluginLog);
            }
        }

        /// <summary>
        /// Populates file system capability.
        /// </summary>
        public static void PopulateFileSystemCapabilities(
            ICommandLineConfiguration initialCommandLineConfiguration,
            PathTable pathTable)
        {
            string mainConfigFile = initialCommandLineConfiguration.Startup.ConfigFile.ToString(pathTable);

            if (FileUtilities.FileExistsNoFollow(mainConfigFile))
            {
                // This method is also called from tests, but they may have non-existent config file.
                using (var configFileStream = FileUtilities.CreateFileStream(
                    mainConfigFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete))
                {
                    FileUtilities.IsPreciseFileVersionSupportedByEnlistmentVolume = VersionedFileIdentity.HasPreciseFileVersion(configFileStream.SafeFileHandle);
                    FileUtilitiesExtensions.IsCopyOnWriteSupportedByEnlistmentVolume = FileUtilitiesExtensions.CheckIfVolumeSupportsCopyOnWriteByHandle(configFileStream.SafeFileHandle);
                }
            }
        }

        /// <summary>
        /// This method takes the configuration as provided by the user in the config file and the commandline
        /// and applies custom defaulting rules and inference for omitted information.
        /// </summary>
        /// <remarks>
        /// When modifying the config object in this function and adding more implicit settings, please review this entire function and PopulateLoggingAndLayoutConfiguration
        /// To make sure that there is no foul interplay between feature A turning feature X on and feature B turning feature X off. I.e., what should happen when A and B are both enabled.
        /// </remarks>
        [SuppressMessage("Microsoft.Design", "CA1011:ConsiderPassingBaseTypesAsParameters")]
        public static bool PopulateAndValidateConfiguration(
            ConfigurationImpl mutableConfig,
            ICommandLineConfiguration initialCommandLineConfiguration,
            PathTable pathTable,
            LoggingContext loggingContext)
        {
            if (!SampledPipPerformanceInformationStore.TryValidateConfiguration(
                mutableConfig.Logging.PipTelemetrySamplePercentages, out string samplingError))
            {
                Logger.Log.InvalidPipTelemetrySamplePercentages(loggingContext, samplingError);
                return false;
            }

            mutableConfig.Logging.PipTelemetrySamplePercentages = new Dictionary<string, int>(
                mutableConfig.Logging.PipTelemetrySamplePercentages, StringComparer.OrdinalIgnoreCase);
            bool success = true;

            foreach (var property in initialCommandLineConfiguration.Startup.Properties)
            {
                EngineEnvironmentSettings.SetVariable(property.Key, property.Value);
            }

            // Customer builds may involve a lot of large strings that can fill up the string table.
            // Adding a non-zero overflow buffer count increases the capacity of the string table.
            // Large string buffer is a secondary table used when the strings are large. By adjusting the threshold for
            // the string size, some of the large strings that used to go to the string table can go to the large string buffer.
            StringTable.OverrideStringTableDefaults(EngineEnvironmentSettings.LargeStringBufferThresholdBytes);

            // Make the configuration object the single source of truth for the post-execution optimization threshold.
            // The threshold is still advertised as an environment variable via EngineEnvironmentSettings; honor it here
            // (including any /p: override applied above) unless the configuration already carries an explicit value.
            mutableConfig.Engine.PostExecOptimizeThreshold ??= EngineEnvironmentSettings.PostExecOptimizeThreshold.Value;

            // The /cleanonly option should override the phase to only schedule and not perform execution
            if (mutableConfig.Engine.CleanOnly)
            {
                // Note: the snapshot option also sets the phase. In this case it is safe. An evaluation snapshot 'can' work with the 'schedule' phase in case both are set.
                mutableConfig.Engine.Phase = EnginePhases.Schedule;
            }

            // Distribution overrides

            // Route the command-line gRPC encryption distribution settings into the process-wide overrides consulted by
            // the cache layer's GrpcEncryptionUtils (the engine distribution layer plumbs these values through its
            // configuration instead). These are assigned raw (null when not specified on the command line); the fallback
            // to the corresponding environment variables is resolved solely inside GrpcEncryptionUtils.
            GrpcEncryptionUtils.CertificateSubjectNameOverride = mutableConfig.Distribution.GrpcCertificateSubjectName;
            GrpcEncryptionUtils.EncryptionEnabledOverride = mutableConfig.Distribution.GrpcEncryptionEnabled;

            if (mutableConfig.Distribution.BuildRole.IsOrchestrator())
            {
                if (mutableConfig.Distribution.RemoteWorkerCount == 0)
                {
                    // Disable the distribution if no remote worker is given.
                    mutableConfig.Distribution.BuildRole = DistributedBuildRoles.None;
                    mutableConfig.Distribution.LowWorkersWarningThreshold = 0;
                }
                else
                {
                    var remoteWorkerCount = mutableConfig.Distribution.RemoteWorkerCount;

                    if (mutableConfig.Distribution.LowWorkersWarningThreshold == null)
                    {
                        if (mutableConfig.InCloudBuild())
                        {
                            // On CB, where builds are we don't want to warn if a few workers are missing
                            // If half the workers are missing, we probably have an issue, so let's use that as the threshold
                            mutableConfig.Distribution.LowWorkersWarningThreshold = remoteWorkerCount / 2;
                        }
                        else
                        {
                            // On ADO distributed builds, by default we consider that any missing worker warrants a warning
                            // (note we have to add 1 to account for the orchestrator machine)
                            mutableConfig.Distribution.LowWorkersWarningThreshold = remoteWorkerCount + 1;
                        }
                    }
                    else
                    {
                        mutableConfig.Distribution.LowWorkersWarningThreshold = Math.Min(remoteWorkerCount + 1, mutableConfig.Distribution.LowWorkersWarningThreshold.Value);
                    }
                }
            }
            else
            {
                mutableConfig.Distribution.LowWorkersWarningThreshold = 0;
            }

            success &= ConfigureDynamicGraphMode(mutableConfig, initialCommandLineConfiguration, loggingContext);

            if (!mutableConfig.Distribution.BuildRole.IsOrchestrator() || mutableConfig.Schedule.ModuleAffinityEnabled())
            {
                // No additional choose worker threads needed in single machine builds, workers, or orchestrators when module affinity is enabled
                mutableConfig.Schedule.MaxChooseWorkerCpu = 1;
                mutableConfig.Schedule.MaxChooseWorkerCacheLookup = 1;
                mutableConfig.Schedule.MaxChooseWorkerLight = 1;
            }

            // Caching overrides
            if (mutableConfig.Cache.CachedGraphLastBuildLoad)
            {
                mutableConfig.Cache.CachedGraphPathToLoad = mutableConfig.Layout.EngineCacheDirectory;
                mutableConfig.Cache.CachedGraphLastBuildLoad = false;
            }

            // Cache config file path.
            if (!mutableConfig.Cache.CacheConfigFile.IsValid)
            {
                // Use default cache config file if nothing is specified.
                Assembly executingAssembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                var executingAssemblyDirectory = Path.GetDirectoryName(AssemblyHelper.GetAssemblyLocation(executingAssembly));
                Contract.Assert(!string.IsNullOrEmpty(executingAssemblyDirectory));

                var defaultCacheConfigFile = AbsolutePath.Create(pathTable, Path.Combine(executingAssemblyDirectory, DefaultCacheConfigFileName));
                mutableConfig.Cache.CacheConfigFile = defaultCacheConfigFile;
            }

            // There is funny handling in the configuration for these two settings in conjuction with allowlist settings:
            //  * Turning off UnexpectedFileAccessesAreErrors (this code), or
            //  * Declaring a allowlist in config.
            // (story 169157) Tracks cleaning this up.
            mutableConfig.Sandbox.FailUnexpectedFileAccesses = mutableConfig.Sandbox.UnsafeSandboxConfiguration.UnexpectedFileAccessesAreErrors;

            // New semantics of /unsafe_DisableDetours --> fully disables sandboxing and runs processes using the plain .NET Process class.
            // This effectively means that MonitorFileAccesses should be disabled.
            if (mutableConfig.Sandbox.UnsafeSandboxConfiguration.DisableDetours())
            {
                mutableConfig.Sandbox.UnsafeSandboxConfigurationMutable.MonitorFileAccesses = false;
            }

            if (OperatingSystemHelper.IsMacOS &&
                mutableConfig.Sandbox.UnsafeSandboxConfigurationMutable.SandboxKind != SandboxKind.None)
            {
                Logger.Log.ConfigSandboxingNotSupportedOnMacOS(loggingContext);
                success = false;
            }

            foreach (var variable in mutableConfig.AllowedEnvironmentVariables)
            {
                if (DisallowedTempVariables.Contains(variable))
                {
                    Logger.Log.EnvironmentValueForTempDisallowed(
                        loggingContext,
                        mutableConfig.Layout.PrimaryConfigFile.ToString(pathTable),
                        0,
                        0,
                        variable);
                    success = false;
                }
            }

            mutableConfig.Location = new LocationData(mutableConfig.Layout.PrimaryConfigFile, 0, 0);

            // Validate the global module configuration from the config file
            success &= ValidateModuleConfig(mutableConfig, pathTable, loggingContext, mutableConfig.Sandbox);

            foreach (var moduleConfiguration in mutableConfig.ModulePolicies.Values)
            {
                // Validate the module specific configurations
                success &= ValidateModuleConfig(moduleConfiguration, pathTable, loggingContext, mutableConfig.Sandbox);
            }

            // Directory translation.
            success &= ValidateSubstAndDirectoryTranslation(mutableConfig, pathTable, loggingContext);

            // Configure Ide Generation if it is enabled
            if (mutableConfig.Ide.IsEnabled)
            {
                IdeGenerator.Configure(mutableConfig, initialCommandLineConfiguration.Startup, pathTable);
            }

            var frontEndConfig = mutableConfig.FrontEnd;

            // Incremental frontend is turned off for office.
            if (frontEndConfig.UseLegacyOfficeLogic == true)
            {
                frontEndConfig.EnableIncrementalFrontEnd = false;
            }

            // Reusing ast and public facade implies that the binding fingerprint is saved
            // It also implies that we need to partially reload the engine state, since consistent
            // tables across builds are needed
            if (frontEndConfig.UseSpecPublicFacadeAndAstWhenAvailable())
            {
                frontEndConfig.ConstructAndSaveBindingFingerprint = true;
                frontEndConfig.ReloadPartialEngineStateWhenPossible = true;
            }

            if (mutableConfig.Schedule.ForceSkipDependencies != ForceSkipDependenciesMode.Disabled)
            {
                // Lazy materialization is not compatible with force skip dependencies
                mutableConfig.Schedule.EnableLazyOutputMaterialization = false;
            }

            if (!mutableConfig.Logging.FailPipOnFileAccessError)
            {
                mutableConfig.Sandbox.UnsafeSandboxConfigurationMutable.UnexpectedFileAccessesAreErrors = false;
            }

            if (mutableConfig.Schedule.UnsafeLazySODeletion &&
                mutableConfig.Sandbox.UnsafeSandboxConfigurationMutable.SandboxKind == SandboxKind.None)
            {
                mutableConfig.Schedule.UnsafeLazySODeletion = false;
            }

            if (mutableConfig.Schedule.UnsafeLazySODeletion)
            {
                // must compute static fingerprints when using lazy shared opaque output deletion
                mutableConfig.Schedule.ComputePipStaticFingerprints = true;
            }

            // Turn off incremental scheduling when incompatible features are enabled.
            if (mutableConfig.Schedule.IncrementalScheduling)
            {
                if (!mutableConfig.Cache.Incremental)
                {
                    // If incremental is turned off, incremental scheduling should be too. Don't bother logging.
                    mutableConfig.Schedule.IncrementalScheduling = false;
                }

                if (!mutableConfig.Engine.ScanChangeJournal)
                {
                    // If scan change journal is turned off, incremental scheduling should be too. Don't bother logging.
                    mutableConfig.Schedule.IncrementalScheduling = false;
                }

                if (mutableConfig.Cache.FileChangeTrackingExclusionRoots.Count != 0)
                {
                    mutableConfig.Schedule.IncrementalScheduling = false;
                    Logger.Log.ConfigIncompatibleIncrementalSchedulingDisabled(loggingContext, "/fileChangeTrackingExclusionRoot");
                }

                if (mutableConfig.Cache.FileChangeTrackingInclusionRoots.Count != 0)
                {
                    mutableConfig.Schedule.IncrementalScheduling = false;
                    Logger.Log.ConfigIncompatibleIncrementalSchedulingDisabled(loggingContext, "/fileChangeTrackingInclusionRoot");
                }

                if (mutableConfig.Schedule.SkipHashSourceFile)
                {
                    mutableConfig.Schedule.IncrementalScheduling = false;
                    Logger.Log.ConfigIncompatibleIncrementalSchedulingDisabled(loggingContext, "/skipHashSourceFile");
                }

                if (mutableConfig.InCloudBuild())
                {
                    // Need to set it here (and not with other CB overrides below), so ComputePipStaticFingerprints has a proper value.
                    mutableConfig.Schedule.IncrementalScheduling = false;
                }

                // If incremental scheduling is still on, then we need to compute the static fingerprints.
                if (mutableConfig.Schedule.IncrementalScheduling)
                {
                    mutableConfig.Schedule.ComputePipStaticFingerprints = true;
                }
            }

            // Environment-specific defaults/behaviors
            mutableConfig.Schedule.EnvironmentFingerprint = I($"RunningEnvironment:{mutableConfig.Logging.Environment}|InCloudBuild:{mutableConfig.InCloudBuild()}");

            // Distributed build overrides (including all CB builds because one worker CB builds are configured as distributed)
            if (mutableConfig.Distribution.BuildRole != DistributedBuildRoles.None)
            {
                mutableConfig.Schedule.ScheduleMetaPips = false;

                if (!mutableConfig.Schedule.StoreOutputsToCache)
                {
                    mutableConfig.Schedule.StoreOutputsToCache = true;
                    Logger.Log.ConfigIncompatibleOptionWithDistributedBuildWarn(
                        loggingContext,
                        "/storeOutputsToCache",
                        mutableConfig.Schedule.StoreOutputsToCache.ToString(CultureInfo.InvariantCulture),
                        true.ToString(CultureInfo.InvariantCulture));
                }

                if (mutableConfig.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs != PreserveOutputsMode.Disabled)
                {
                    mutableConfig.Sandbox.UnsafeSandboxConfigurationMutable.PreserveOutputs = PreserveOutputsMode.Disabled;
                    Logger.Log.ConfigIncompatibleOptionWithDistributedBuildWarn(
                        loggingContext,
                        "/unsafe_PreserveOutputs",
                        mutableConfig.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs.ToString(),
                        PreserveOutputsMode.Disabled.ToString());
                }
            }

            if (mutableConfig.Sandbox.UnsafeSandboxConfiguration.IgnorePreserveOutputsPrivatization
                && mutableConfig.Sandbox.UnsafeSandboxConfiguration.PreserveOutputs != PreserveOutputsMode.Disabled
                && mutableConfig.Schedule.StoreOutputsToCache)
            {
                Logger.Log.ConfigIncompatibleOptionIgnorePreserveOutputsPrivatization(loggingContext);
                success = false;
            }

            // Apply required overrides, i.e., regardless of the provided configuration (command line and/or specs), we will be using specific values. 
            ConfigurationProvider.ApplyRequiredOverrides(mutableConfig);
            
            // CloudBuild overrides, i.e., regardless of the provided configuration (command line and/or specs), we are using the following values.
            if (mutableConfig.InCloudBuild())
            {
                // In CloudBuild always place EngineCache under object directory.
                // Ideally, we'd set this inside of the ApplyRequiredOverrides above, however, the Strings class is not visible there.
                mutableConfig.Layout.EngineCacheDirectory = mutableConfig.Layout.ObjectDirectory.Combine(pathTable, Strings.Layout_DefaultEngineCacheFolderName);
            }
            else
            {
                mutableConfig.Logging.StoreFingerprints = initialCommandLineConfiguration.Logging.StoreFingerprints ?? true;
            }

            if (mutableConfig.Schedule.MaxWorkersPerModule.HasValue &&
                !mutableConfig.Schedule.ModuleAffinityLoadFactor.HasValue)
            {
                //If module affinity is enabled and a custom load factor is not given as an argument, we need to use the default value.
                mutableConfig.Schedule.ModuleAffinityLoadFactor = 1;
                if (mutableConfig.Logging.Environment == ExecutionEnvironment.OsgLab)
                {
                    // When choosing a worker for a module, we need to fill 2x capacity of the preferred worker before the next workers.
                    // Running a module in another worker can be expensive for Cosine, so that's why, we try to fill the double capacity for the first preferred worker.
                    mutableConfig.Schedule.ModuleAffinityLoadFactor = 2;
                }
            }

            // If graph patching is requested, we need to reload the engine state when possible
            if (frontEndConfig.UseGraphPatching())
            {
                frontEndConfig.ReloadPartialEngineStateWhenPossible = true;
            }

            // If incremental is turned off, HistoricMetadataCache should also be turned off.
            if (!mutableConfig.Cache.Incremental)
            {
                mutableConfig.Cache.HistoricMetadataCache = HistoricMetadataCacheMode.HashToHashOnly;
            }

            // If runtime cache miss analysis is enabled, the fingerprint store is required.
            if (mutableConfig.Logging.CacheMissAnalysisOption.Mode != CacheMissMode.Disabled)
            {
                mutableConfig.Logging.StoreFingerprints = true;
            }

            // When replicating outputs to workers, workers cannot be released early.
            if (mutableConfig.Distribution.ReplicateOutputsToWorkers())
            {
                mutableConfig.Distribution.EarlyWorkerRelease = false;
            }

            if (mutableConfig.Cache.VfsCasRoot.IsValid)
            {
                // VFS CAS root should be untracked for purposes of sandboxing.
                mutableConfig.Sandbox.GlobalUnsafeUntrackedScopes.Add(mutableConfig.Cache.VfsCasRoot);
            }

            // Disable flagging shared opaque outputs when BuildXL assumes that outputs are clean.
            if (mutableConfig.Engine.AssumeCleanOutputs == true)
            {
                mutableConfig.Sandbox.UnsafeSandboxConfigurationMutable.SkipFlaggingSharedOpaqueOutputs = true;
            }

            // On Linux, override ptrace option if the required tools are not installed
            if (OperatingSystemHelper.IsLinuxOS && !PtraceSandboxProcessChecker.AreRequiredToolsInstalled(out var error) && mutableConfig.Sandbox.EnableLinuxPTraceSandbox)
            {
                mutableConfig.Sandbox.EnableLinuxPTraceSandbox = false;
                Logger.Log.RequiredToolsNotInstalled(loggingContext, error);
            }

            // The build timeout set from CB via env var cannot coexist with the equivalent command line flag
            if (mutableConfig.Engine.BuildTimeoutMins != null && EngineEnvironmentSettings.CbUtcTimeoutTicks.Value != null)
            {
                Logger.Log.ConfigIncompatibleOptionBuildTimeoutMinsAndCbTimeout(loggingContext);
                success = false;
            }

            if (mutableConfig.Schedule.DeprioritizeOnSemaphoreConstraints)
            {
                mutableConfig.Schedule.MaxChooseWorkerCpu = 1;
            }

            if (mutableConfig.Schedule.UseHistoricalCpuThrottling)
            {
                // CpuUsageAsSemaphore feature is a modern replacement for UseHistoricalCpuUsageInfo.
                mutableConfig.Schedule.UseHistoricalCpuUsageInfo = false;
            }

            if (mutableConfig.Sandbox.EBPFRingBufferSizeMultiplier != null)
            {
                int multiplier = mutableConfig.Sandbox.EBPFRingBufferSizeMultiplier.Value;

                // Let's check that the multiplier is a power of 2
                // We are just after giving the user a more specific error message. If the final ring buffer
                // is not a power of two, that will also fail at creation time, but with a more cryptic message.
                if (!(multiplier > 0 && (multiplier & (multiplier - 1)) == 0))
                {
                    Logger.Log.InvalidEBPFRingBufferSizeMultiplier(loggingContext, multiplier);
                    success = false;
                }
            }

            return success;
        }

        internal static bool RedirectUserProfileDirectory(
            AbsolutePath root,
            List<TranslateDirectoryData> redirectedDirectories,
            Dictionary<string, string> properties,
            Action<IReadOnlyDictionary<string, string>> specialFolderInitializer,
            bool createRedirectionJunctions,
            PathTable pathTable,
            LoggingContext loggingContext)
        {
            string currentUserProfile;
            string redirectedProfile;
            if (!SetRedirectedEnvironment(root, redirectedDirectories, properties, specialFolderInitializer, pathTable, loggingContext, out currentUserProfile, out redirectedProfile))
            {
                return false;
            }

            if (currentUserProfile == redirectedProfile)
            {
                // Nothing to do
                return true;
            }

            return !createRedirectionJunctions || CreateUserProfileRedirectionJunctions(currentUserProfile, redirectedProfile, loggingContext);
        }

        internal static bool SetRedirectedEnvironment(AbsolutePath root, List<TranslateDirectoryData> redirectedDirectories, Dictionary<string, string> properties, Action<IReadOnlyDictionary<string, string>> specialFolderInitializer, PathTable pathTable, LoggingContext loggingContext, out string currentUserProfile, out string redirectedProfile)
        {
            Contract.Requires(root.IsValid);

            string rootPath = root.ToString(pathTable);
            if (!FileUtilities.DirectoryExistsNoFollow(rootPath))
            {
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Junction root '{rootPath}' does not exist."));
                currentUserProfile = null;
                redirectedProfile = null;
                return false;
            }

            const string RedirectedUserName = "buildXLUserProfile";

            // In case of user server mode, a previous build may have set environment variables and cause SpecialFolderUtilities
            // to return the redirected path. We need to do redirection based on the original user profile path from when the
            // process started to ensure it is comprehensive.
            // We cannot simply noop redirection in this case because the path translation and environment variables below still
            // need to be computed.
            currentUserProfile = s_originalUserProfilePath.Value;

            if (string.IsNullOrWhiteSpace(currentUserProfile))
            {
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Environment.SpecialFolder.UserProfile returns empty value."));
                currentUserProfile = null;
                redirectedProfile = null;
                return false;
            }

            if (!FileUtilities.DirectoryExistsNoFollow(currentUserProfile))
            {
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"currentUserProfile '{currentUserProfile}' does not exist."));
                currentUserProfile = null;
                redirectedProfile = null;
                return false;
            }

            // <root>\RedirectedUserName
            redirectedProfile = Path.Combine(rootPath, RedirectedUserName);

            var homeDrive = Path.GetPathRoot(redirectedProfile).TrimEnd('\\');
            var homePath = redirectedProfile.Substring(homeDrive.Length);

            // <root>\RedirectedUserName\AppData\
            string appData = Path.Combine(redirectedProfile, "AppData");

            // <root>\RedirectedUserName\AppData\Roaming
            string appDataRoaming = Path.Combine(appData, "Roaming");

            // <root>\RedirectedUserName\AppData\Local
            string appDataLocal = Path.Combine(appData, "Local");

            // <root>\RedirectedUserName\AppData\LocalLow
            string appDataLocalLow = Path.Combine(appData, "LocalLow");

            // <root>\RedirectedUserName\AppData\Local\Microsoft\Windows\INetCache
            string iNetCache = Path.Combine(appDataLocal, "Microsoft", "Windows", "INetCache");

            // <root>\RedirectedUserName\AppData\Local\Microsoft\Windows\History
            string history = Path.Combine(appDataLocal, "Microsoft", "Windows", "History");

            // <root>\RedirectedUserName\AppData\Local\Microsoft\Windows\INetCookies
            string iNetCookies = Path.Combine(appDataLocal, "Microsoft", "Windows", "INetCookies");

            var envVariables = new List<(string name, string original, string redirected)>()
            {
                ("APPDATA" , SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), appDataRoaming),
                ("LOCALAPPDATA" , SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), appDataLocal),
                ("USERPROFILE" , currentUserProfile, redirectedProfile),
                ("USERNAME" , Environment.GetEnvironmentVariable("USERNAME"), RedirectedUserName),
                ("HOMEDRIVE", Environment.GetEnvironmentVariable("HOMEDRIVE"), homeDrive),
                ("HOMEPATH" , Environment.GetEnvironmentVariable("HOMEPATH"), homePath),
                ("INTERNETCACHE" , SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.InternetCache, Environment.SpecialFolderOption.DoNotVerify), iNetCache),
                ("INTERNETHISTORY", SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.History, Environment.SpecialFolderOption.DoNotVerify) , history),
                ("INETCOOKIES", SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.Cookies, Environment.SpecialFolderOption.DoNotVerify), iNetCookies),
                ("LOCALLOW" , FileUtilities.GetKnownFolderPath(FileUtilities.KnownFolderLocalLow), appDataLocalLow),
            };

            var redirectedEnvVariables = envVariables.ToDictionary(entry => entry.name, entry => entry.redirected);

            specialFolderInitializer(redirectedEnvVariables);
            properties.AddRange(redirectedEnvVariables);

            // Some tools use mysterious ways of getting paths under <currentUserProfile>\AppData.
            // Create a directory translation here, this would take care of any potential leaks out of our redirected profile.

            if (!AbsolutePath.TryCreate(pathTable, currentUserProfile, out var fromPath))
            {
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Failed to create an absolute path from '{currentUserProfile}'."));
                return false;
            }

            if (!AbsolutePath.TryCreate(pathTable, redirectedProfile, out var toPath))
            {
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Failed to create an absolute path from '{redirectedProfile}'."));
                return false;
            }

            redirectedDirectories.Add(new TranslateDirectoryData(I($"{currentUserProfile}<{redirectedProfile}"), fromPath, toPath));

            Logger.Log.UsingRedirectedUserProfile(
                loggingContext,
                currentUserProfile,
                redirectedProfile,
                string.Join(Environment.NewLine, envVariables.Select(entry => I($"{entry.name}: '{entry.original}' -> '{entry.redirected}'"))));
            return true;
        }

        private static bool CreateUserProfileRedirectionJunctions(
            string currentUserProfile,
            string redirectedProfile,
            LoggingContext loggingContext)
        {
            // Setup the junction: <root>\RedirectedUserName => <currentUserProfile>

            var r = FileUtilities.TryProbePathExistence(redirectedProfile, false);
            if (!r.Succeeded)
            {
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Failed to probe the junction for existence ('{redirectedProfile}'). {r.Failure.Describe()}"));
                return false;
            }

            // We need to delete any junction that existed prior to this build.
            // Although a junction is directory with a reparse point, we treat it as a file
            // for the purposes of existence probe; however, we still need to delete it as a directory.
            if (r.Result == PathExistence.ExistsAsFile)
            {
                if (!FileUtilities.TryRemoveDirectory(redirectedProfile, out int errorCode))
                {
                    Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Failed to delete existing junction '{redirectedProfile}' (error code: '{errorCode}')."));
                    return false;
                }
            }
            else if (r.Result == PathExistence.ExistsAsDirectory)
            {
                if (!FileUtilities.TryRemoveDirectory(redirectedProfile, out int errorCode))
                {
                    Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Failed to delete existing directory '{redirectedProfile}' (error code: '{errorCode}')."));
                    return false;
                }
            }

            try
            {
                Directory.CreateDirectory(redirectedProfile);
                FileUtilities.CreateJunction(redirectedProfile, currentUserProfile);
            }
            catch (Exception e)
            {
                // If we successfully create a directory and the junction creation fails, we need to delete that directory.
                FileUtilities.TryRemoveDirectory(redirectedProfile, out var _);
                Logger.Log.FailedToRedirectUserProfile(loggingContext, I($"Failed to create a junction from '{redirectedProfile}' to '{currentUserProfile}': {e.ToString()}"));
                return false;
            }

            return true;
        }

        private static bool ValidateSubstAndDirectoryTranslation(ConfigurationImpl mutableConfig, PathTable pathTable, LoggingContext loggingContext)
        {
            var translations = JoinSubstAndDirectoryTranslation(mutableConfig, pathTable);
            string error;

            if (!DirectoryTranslator.ValidateDirectoryTranslation(pathTable, translations, out error))
            {
                Logger.Log.InvalidDirectoryTranslation(loggingContext, error);
                return false;
            }

            if (mutableConfig.Engine.VerifyJunctionsDoNotConflictWithDirectoryTranslations && !DirectoryTranslator.TestForJunctions(pathTable, translations, out error))
            {
                Logger.Log.DirectoryTranslationsDoNotPassJunctionTest(loggingContext, Environment.NewLine + error);
            }

            return true;
        }

        /// <summary>
        /// Return the translations associated to subst use and other potential translations specified
        /// </summary>
        internal static List<DirectoryTranslator.RawInputTranslation> JoinSubstAndDirectoryTranslation(IConfiguration config, PathTable pathTable)
        {
            var translations = new List<DirectoryTranslator.RawInputTranslation>();

            if (config.Logging.SubstTarget.IsValid && config.Logging.SubstSource.IsValid)
            {
                translations.Add(DirectoryTranslator.RawInputTranslation.Create(
                    config.Logging.SubstSource,
                    config.Logging.SubstTarget,
                    config.Logging.SubstSource.ToString(pathTable) + "<" + config.Logging.SubstTarget.ToString(pathTable)));
            }

            translations.AddRange(config.Engine.DirectoriesToTranslate.Select(td => DirectoryTranslator.RawInputTranslation.Create(td.FromPath, td.ToPath, td.RawUserOption)));

            return translations;
        }

        private static bool ValidateModuleConfig(
            IOneBuildModuleConfiguration moduleConfig,
            PathTable pathTable,
            LoggingContext loggingContext,
            SandboxConfiguration sandboxConfig)
        {
            bool success = true;

            // Engine settings for allowlists.
            // NOTE: This is temporarily duplicated in the ConfigFileState.MergeIntoConfiguration for when the config is loaded from Cached Graph. This is scheduled for a later cleanup
            if (moduleConfig.FileAccessAllowList.Count > 0 || moduleConfig.CacheableFileAccessAllowList.Count > 0)
            {
                sandboxConfig.FailUnexpectedFileAccesses = false;
                Logger.Log.FileAccessManifestSummary(
                    loggingContext,
                    moduleConfig.Name,
                    moduleConfig.CacheableFileAccessAllowList.Count,
                    moduleConfig.FileAccessAllowList.Count);
            }

            var allRules = new Dictionary<AbsolutePath, IDirectoryMembershipFingerprinterRule>();
            foreach (var rule in moduleConfig.DirectoryMembershipFingerprinterRules)
            {
                var location = rule.Location.IsValid ? rule.Location : moduleConfig.Location;

                // Need to check for duplicate rules when merging configs since rules can be defined across multiple config files
                IDirectoryMembershipFingerprinterRule existingRule;
                if (allRules.TryGetValue(rule.Root, out existingRule))
                {
                    Logger.Log.DuplicateDirectoryMembershipFingerprinterRule(
                        loggingContext,
                        location.Path.ToString(pathTable),
                        existingRule.Name,
                        rule.Name,
                        rule.Root.ToString(pathTable));

                    success = false;
                }
                else
                {
                    allRules.Add(rule.Root, rule);
                }

                if (!(rule.DisableFilesystemEnumeration ^ rule.FileIgnoreWildcards.Count >= 1))
                {
                    Logger.Log.DirectoryMembershipFingerprinterRuleError(
                        loggingContext,
                        rule.Name,
                        rule.Root.ToString(pathTable));
                    success = false;
                }
            }

            var symbolTableForValidation = new SymbolTable(pathTable.StringTable);
            foreach (var allowListEntry in moduleConfig.FileAccessAllowList.Union(moduleConfig.CacheableFileAccessAllowList))
            {
                var location = allowListEntry.Location.IsValid ? allowListEntry.Location : moduleConfig.Location;
                SerializableRegex pathRegex;
                string error;

                if (string.IsNullOrEmpty(allowListEntry.PathRegex))
                {
                    if (!FileAccessAllowlist.TryCreateAllowlistRegex(Regex.Escape(allowListEntry.PathFragment), out pathRegex, out error))
                    {
                        throw Contract.AssertFailure("An allowlist regex should never fail to construct from an escaped pattern.");
                    }
                }
                else
                {
                    if (!FileAccessAllowlist.TryCreateAllowlistRegex(allowListEntry.PathRegex, out pathRegex, out error))
                    {
                        Logger.Log.FileAccessAllowlistEntryHasInvalidRegex(
                            loggingContext,
                            location.Path.ToString(pathTable),
                            location.Line,
                            location.Position,
                            error);
                        success = false;
                    }
                }

                if (!string.IsNullOrEmpty(allowListEntry.Value))
                {
                    FullSymbol symbol;
                    int characterWithError;
                    if (FullSymbol.TryCreate(symbolTableForValidation, allowListEntry.Value, out symbol, out characterWithError) !=
                        FullSymbol.ParseResult.Success)
                    {
                        Logger.Log.FileAccessAllowlistCouldNotCreateIdentifier(
                            loggingContext,
                            location.Path.ToString(pathTable),
                            location.Line,
                            location.Position,
                            allowListEntry.Value);
                        success = false;
                    }
                }
            }

            return success;
        }

        /// <summary>
        /// Perf counter collector for the session. This may be null if perf counter collection is not enabled
        /// </summary>
        private readonly PerformanceCollector m_collector;

        /// <summary>
        /// Runs the engine, producing the output values requested by the arguments.
        /// </summary>
        [SuppressMessage("Microsoft.Maintainability", "CA1505:AvoidUnmaintainableCode")]
        public BuildXLEngineResult Run(LoggingContext loggingContext, EngineState engineState = null)
        {
            return DoRunAndVerifyEngineState(loggingContext, engineState, disposeFrontEnd: true);
        }

        /// <summary>
        /// Runs the engine for testing purposes, producing the output values requested by the arguments.
        /// </summary>
        /// <remarks>
        /// The FrontEndHost is not disposed in this case, and callers are responsible for that. This allows
        /// tests to inspect the host after the engine has run.
        /// </remarks>
        public BuildXLEngineResult RunForFrontEndTests(LoggingContext loggingContext, EngineState engineState = null)
        {
            // The graph construction process will spawn a sandboxed process. Make sure we honor EBPF sandboxing settings
            // from the main config. Our test infra is not well prepped to handle the fact that EBPF is already running,
            // for the frontend construction, so we just assume the daemon is running (given we checked that already in the
            // first line of this test).
            if (Configuration.Sandbox.EnableEBPFLinuxSandbox)
            {
                EBPFDaemon.AssumeEBPFDaemonTaskRunningForTesting();
            }

            return DoRunAndVerifyEngineState(loggingContext, engineState, disposeFrontEnd: false);
        }

        private VolumeMap TryGetVolumeMapOfAllLocalVolumes(PerformanceMeasurement pm, MountsTable mountsTable, LoggingContext loggingContext)
        {
            if (OperatingSystemHelper.IsUnixOS)
            {
                return null;
            }

            IReadOnlyList<string> junctionRoots = Configuration.Engine.DirectoriesToTranslate?.Select(a => a.ToPath.ToString(Context.PathTable)).ToList();
            IReadOnlyList<string> gvfsProjections = Configuration.Engine.TrackGvfsProjections
                ? DiscoverGvfsProjectionFiles(mountsTable)
                : CollectionUtilities.EmptyArray<string>();
            VolumeMap volumeMap = VolumeMap.CreateMapOfAllLocalVolumes(loggingContext, junctionRoots, gvfsProjections);

            if (volumeMap == null)
            {
                Contract.Assume(pm.LoggingContext.ErrorWasLogged, "An error should have been logged during local volumes map creation.");
            }

            return volumeMap;
        }

        private JournalState GetJournalStateWithVolumeMap(VolumeMap volumeMap, LoggingContext loggingContext)
        {
            if (OperatingSystemHelper.IsUnixOS || !Configuration.Engine.ScanChangeJournal)
            {
                return JournalState.DisabledJournal;
            }

            Contract.Requires(volumeMap != null);
            Contract.Requires(loggingContext != null);

            var maybeJournal = JournalAccessorGetter.TryGetJournalAccessor(
                volumeMap,
                m_initialCommandLineConfiguration.Startup.ConfigFile.ToString(Context.PathTable));

            if (!maybeJournal.Succeeded)
            {
                Logger.Log.FailedToGetJournalAccessor(loggingContext, maybeJournal.Failure.Describe());
                return JournalState.DisabledJournal;
            }

            return JournalState.CreateEnabledJournal(volumeMap, maybeJournal.Result);
        }

        private IReadOnlyList<string> DiscoverGvfsProjectionFiles(MountsTable mountsTable)
        {
            var result = new HashSet<string>(OperatingSystemHelper.PathComparer);
            // There might be extra readable mounts coming from module specified ones, but the logic below is a heuristics already
            // that tries to catch the most common cases
            var readableMountRoots = mountsTable.AllMountsSoFar.Where(m => m.IsReadable).Select(m => m.Path);
            foreach (var mountRoot in readableMountRoots)
            {
                for (var path = mountRoot; path.IsValid; path = path.GetParent(Context.PathTable))
                {
                    var gvfsProjectionFile = Path.Combine(path.ToString(Context.PathTable), ".gvfs", "GVFS_projection");
                    if (File.Exists(gvfsProjectionFile))
                    {
                        result.Add(gvfsProjectionFile);
                        break;
                    }
                }
            }

            return result.ToList();
        }

        private BuildXLEngineResult DoRunAndVerifyEngineState(LoggingContext loggingContext, EngineState engineState = null, bool disposeFrontEnd = true)
        {
            Contract.Requires(engineState == null || Configuration.Engine.ReuseEngineState);

            BuildXLEngineResult result = DoRunAsync(loggingContext, engineState, disposeFrontEnd).GetAwaiter().GetResult();

            // When failed, we cannot dispose the engine state in the DoRun method because its finally clause still need
            // the engine state (i.e., the pip table) to complete the stats logging.
            result.DisposePreviousEngineStateIfRequestedAndVerifyEngineStateTransition();

            return result;
        }

        [SuppressMessage("Microsoft.Maintainability", "CA1505:AvoidUnmaintainableCode")]
        private async Task<BuildXLEngineResult> DoRunAsync(LoggingContext loggingContext, EngineState engineState = null, bool disposeFrontEnd = true)
        {
            Contract.Requires(engineState == null || Configuration.Engine.ReuseEngineState);
            if (m_distributionService != null && !m_distributionService.Initialize())
            {
                return BuildXLEngineResult.Failed(engineState);
            }

            if (Configuration.Experiment.ForceContractFailure)
            {
                Contract.Assert(false, "Assert induced by /exp:ForceContractFailure on command line.");
            }

            if (!OperatingSystemHelper.IsUnixOS)
            {
                if (TestHooks == null || TestHooks.DoWarnForVirusScan)
                {
                    WarnForVirusScan(loggingContext, Configuration.Layout);
                }
            }
            else
            {
                // Make sure we are running on a case-insensitive file system in the macOS/Unix case for the time being
                if (FileUtilities.IsFileSystemCaseSensitive())
                {
                    // The Linux version is still experimental so we are willing to run on a case-sensitive filesystem;
                    // otherwise, be conservative and fail if the filesystem is case sensitive.
                    if (!OperatingSystemHelper.IsLinuxOS)
                    {
                        Logger.Log.ErrorCaseSensitiveFileSystemDetected(loggingContext);
                        return BuildXLEngineResult.Failed(engineState);
                    }
                }
            }

            // Changing the min count of threads in the thread pool to speed-up CPU and IO intensive operations during front-end phase.
            ThreadPoolHelper.ConfigureWorkerThreadPools(Configuration.Schedule.MaxProcesses, Configuration.FrontEnd.ThreadPoolMinThreadCountMultiplier());
            ConfigureServicePointManager();

            EngineState newEngineState = null;
            bool success = true;
            bool completedTryBlock = false;

            using (var pm = PerformanceMeasurement.StartWithoutStatistic(
                loggingContext,
                Logger.Log.StartEngineRun,
                Logger.Log.EndEngineRun))
            {
                var engineLoggingContext = pm.LoggingContext;
                using (CreateOutputDirectories(Context.PathTable, engineLoggingContext, Configuration, m_moveDeleteTempDirectory, out var directoryCreationSuccess))
                {
                    if (!directoryCreationSuccess)
                    {
                        Contract.Assume(engineLoggingContext.ErrorWasLogged, "An error should have been logged during output directory creation.");
                        return BuildXLEngineResult.Failed(engineState);
                    }

                    // Check the build sentinel BEFORE the engine writes any artifacts into EngineCache.
                    // At this point, CreateOutputDirectories has ensured the directory exists, but only
                    // files from a prior build (if any) are present. Later steps (FileContentTable, etc.)
                    // will populate EngineCache, which would poison the HasPriorBuild() check.
                    bool skipScrubbingOnCleanMachine = false;
                    if (Configuration.Engine.SkipScrubbingOnCleanMachine)
                    {
                        var engineCachePath = Configuration.Layout.EngineCacheDirectory.ToString(Context.PathTable);
                        var sentinel = new BuildSentinel(engineCachePath);

                        skipScrubbingOnCleanMachine = !sentinel.HasPriorBuild();

                        // Always write the sentinel so subsequent builds detect this execution.
                        if (!sentinel.TryMarkBuildStarted())
                        {
                            Logger.Log.FailedToWriteBuildSentinel(engineLoggingContext, sentinel.SentinelFilePath ?? "<unavailable>");
                            return BuildXLEngineResult.Failed(engineState);
                        }
                    }

                    // Once output directories including MoveDeleteTempDirectory have been created,
                    // create a TempCleaner for cleaning all temp directories
                    m_tempCleaner = new TempCleaner(engineLoggingContext, tempDirectory: m_moveDeleteTempDirectory);

                    using (
                        var objFolderLock = FolderLock.Take(
                            engineLoggingContext,
                            Configuration.Layout.ObjectDirectory.ToString(Context.PathTable),
                            Configuration.Engine.BuildLockPollingIntervalSec,
                            Configuration.Engine.BuildLockWaitTimeoutMins))
                    {
                        if (!objFolderLock.SuccessfullyCreatedLock)
                        {
                            Contract.Assume(engineLoggingContext.ErrorWasLogged, "An error should have been logged during folder lock acquisition.");
                            return BuildXLEngineResult.Failed(engineState);
                        }

                        using (
                            var engineCacheLock = FolderLock.Take(
                                engineLoggingContext,
                                Configuration.Layout.EngineCacheDirectory.ToString(Context.PathTable),
                                Configuration.Engine.BuildLockPollingIntervalSec,
                                Configuration.Engine.BuildLockWaitTimeoutMins))
                        {
                            if (!engineCacheLock.SuccessfullyCreatedLock)
                            {
                                Contract.Assume(engineLoggingContext.ErrorWasLogged, "An error should have been logged during folder lock acquisition.");
                                return BuildXLEngineResult.Failed(engineState);
                            }

                            if (!LogAndValidateConfiguration(engineLoggingContext))
                            {
                                Contract.Assume(engineLoggingContext.ErrorWasLogged, "An error should have been logged during configuration validation.");
                                return BuildXLEngineResult.Failed(engineState);
                            }

                            var recovery = FailureRecoveryFactory.Create(engineLoggingContext, Context.PathTable, Configuration);
                            bool recoveryStatus = recovery.TryRecoverIfNeeded();

                            var mountsTable = MountsTable.CreateAndRegister(loggingContext, Context, Configuration, m_initialCommandLineConfiguration.Startup.Properties);
                            var volumeMap = TryGetVolumeMapOfAllLocalVolumes(pm, mountsTable, loggingContext);
                            var journalState = GetJournalStateWithVolumeMap(volumeMap, loggingContext);

                            if (!OperatingSystemHelper.IsUnixOS)
                            {
                                if (volumeMap == null)
                                {
                                    return BuildXLEngineResult.Failed(engineState);
                                }
                            }

                            FileContentTable = LoadFileContentTable(engineState, engineLoggingContext);
                            IEngineSchedule engineSchedule = null;

                            // Task representing the async initialization of this engine's cache.
                            // Cache initialization can be long-running, so we pass around this init task so that consumers can choose
                            // to wait on close to when it is actually needed.
                            CacheInitializationTask cacheInitializationTask = null;
                            EBPFDaemonTask ebpfDaemonTask = null;

                            ConstructScheduleResult constructScheduleResult = ConstructScheduleResult.None;

                            if (Configuration.Engine.TrackBuildsInUserFolder &&
                                Configuration.Distribution.BuildRole == DistributedBuildRoles.None)
                            {
                                using (Context.EngineCounters.StartStopwatch(EngineCounter.RecordingBuildsInUserFolderDuration))
                                {
                                    var primaryConfigFile = Configuration.Layout.PrimaryConfigFile.ToString(Context.PathTable);
                                    var logsDirectory = Configuration.Logging.LogsDirectory.ToString(Context.PathTable);
                                    var binDirectory = Configuration.Layout.BuildEngineDirectory.ToString(Context.PathTable);
                                    if (m_translator != null)
                                    {
                                        primaryConfigFile = m_translator.Translate(primaryConfigFile);
                                        logsDirectory = m_translator.Translate(logsDirectory);
                                        binDirectory = m_translator.Translate(binDirectory);
                                    }

                                    new Invocations().RecordInvocation(
                                        loggingContext,
                                        new Invocations.Invocation(
                                            loggingContext.Session.Id,
                                            m_processStartTimeUtc,
                                            primaryConfigFile,
                                            logsDirectory,
                                            m_buildVersion,
                                            binDirectory,
                                            m_commitId
                                        ));
                                }
                            }

                            try
                            {
                                string orchestratorIpAddress = null;

                                if (Configuration.Distribution.BuildRole == DistributedBuildRoles.Worker)
                                {
                                    if (Configuration.Distribution.OrchestratorLocation != null)
                                    {
                                        // Dynamic worker. Let's say hello to let the orchestrator know where we are.
                                        if (!m_workerService.SayHello(Configuration.Distribution.OrchestratorLocation))
                                        {
                                            // Worker timeout logs a warning but no error. It is not considered a failure wrt the worker
                                            Contract.Assert(
                                                engineLoggingContext.ErrorWasLogged,
                                                "An error should have been logged during waiting for attaching to the orchestrator.");
                                            return BuildXLEngineResult.Failed(engineState);
                                        }
                                    }

                                    var attachResult = m_workerService.WaitForOrchestratorAttach();
                                    if (attachResult == WorkerService.AttachResult.Failed)
                                    {
                                        // Worker timeout logs a warning but no error. It is not considered a failure wrt the worker
                                        Contract.Assert(
                                            engineLoggingContext.ErrorWasLogged,
                                            "An error should have been logged during waiting for attaching to the orchestrator.");
                                        return BuildXLEngineResult.Failed(engineState);
                                    }
                                    else if (attachResult == WorkerService.AttachResult.Released)
                                    {
                                        // Early released before attachment. Let's exit gracefully.
                                        return BuildXLEngineResult.SuccessNotRun(engineState);
                                    }

                                    orchestratorIpAddress = m_workerService.OrchestratorIpAddress;
                                }

                                // Init the container (this will make BoxRef visible to all downstream async contexts).
                                BlobCacheAccessor.GlobalBlobCacheSession.Value = new BoxRef<IBlobContentSession>();
                                BlobCacheAccessor.CacheLogger.Value = new BoxRef<BuildXL.Cache.ContentStore.Interfaces.Logging.ILogger>();

                                cacheInitializationTask = CacheInitializer.GetCacheInitializationTask(
                                    loggingContext,
                                    Context,
                                    Configuration.Layout.CacheDirectory.ToString(Context.PathTable),
                                    Configuration.Logging.LogsDirectory.ToString(Context.PathTable),
                                    Configuration,
                                    orchestratorIpAddress: orchestratorIpAddress,
                                    rootTranslator: m_rootTranslator,
                                    recoveryStatus: recoveryStatus,
                                    cancellationToken: Context.CancellationToken,
                                    testHookCacheFactory: TestHooks?.CacheFactory);

                                // When distribution is on, we have to finish initializing the EngineCache right away.
                                // (rather than trying to defer waiting as much as possible).

                                // Ensure the EngineCache initialized correctly if this is a distributed build
                                if (Configuration.Distribution.BuildRole != DistributedBuildRoles.None)
                                {
                                    Possible<CacheInitializer> possibleCacheInitializerForDistribution = await cacheInitializationTask;

                                    if (!possibleCacheInitializerForDistribution.Succeeded)
                                    {
                                        // StorageCacheStartupError has been logged by CacheInitializer
                                        Logger.Log.ErrorCacheDisabledDistributedBuild(engineLoggingContext, possibleCacheInitializerForDistribution.Failure.Describe());
                                        return BuildXLEngineResult.Failed(engineState);
                                    }
                                }

                                RootFilter rootFilter;
                                constructScheduleResult = ConstructSchedule(
                                    loggingContext,
                                    Configuration.FrontEnd.MaxFrontEndConcurrency(),
                                    cacheInitializationTask,
                                    journalState,
                                    engineState,
                                    skipScrubbingOnCleanMachine,
                                    out ebpfDaemonTask,
                                    out engineSchedule,
                                    out rootFilter);
                                success &= constructScheduleResult != ConstructScheduleResult.Failure;

                                bool exitOnNewGraph = constructScheduleResult == ConstructScheduleResult.ExitOnNewGraph;
                                if (exitOnNewGraph)
                                {
                                    Context.EngineCounters.AddToCounter(EngineCounter.ExitOnNewGraph, 1);
                                }

                                ValidateFailureLoggedErrors(success, engineLoggingContext);

                                var phase = Configuration.Engine.Phase;

                                if (success && phase.HasFlag(EnginePhases.Schedule) && Configuration.Ide.IsEnabled)
                                {
                                    Contract.Assert(engineSchedule != null);
                                    // DYNAMIC-GRAPH: IDE generation consumes the complete graph and therefore
                                    // runs against the closure-time graph rather than the scheduler's live graph.
                                    var finalizedPipGraph = engineSchedule.FinalizedPipGraph;

                                    IdeGenerator.Generate(
                                        engineSchedule.Context,
                                        finalizedPipGraph,
                                        engineSchedule.Scheduler.ScheduledGraph,
                                        m_initialCommandLineConfiguration.Startup.ConfigFile,
                                        Configuration.Ide);
                                }

                                // Front end is no longer needed and can be clean-up before moving to a next phase.
                                // It make no sense to check for error case.
                                // If there is an error, the process will be closed any way.
                                if (disposeFrontEnd)
                                {
                                    CleanUpFrontEndOnSuccess(success, constructScheduleResult);
                                }

                                if (m_initialCommandLineConfiguration.Schedule.StopOnFirstInternalError ?? false)
                                {
                                    m_trackingEventListener.RegisterInternalErrorAction(loggingContext, () => engineSchedule.Scheduler.TerminateForInternalError());
                                }

                                // Build workers don't allow CleanOnly builds since the orchestrator selects which pips they run
                                if (success && Configuration.Engine.CleanOnly && Configuration.Distribution.BuildRole != DistributedBuildRoles.Worker)
                                {
                                    Contract.Assert(
                                        !phase.HasFlag(EnginePhases.Execute),
                                        "CleanOnly in conjunction with executing pips doesn't make sense since output file cleaning happens again before each pip run.");
                                    Contract.Assert(rootFilter != null);
                                    // DYNAMIC-GRAPH: Clean-only output selection requires the complete graph.
                                    var finalizedPipGraph = engineSchedule.FinalizedPipGraph;

                                    Func<DirectoryArtifact, bool> isOutputDir = artifact =>
                                    {
                                        NodeId node = finalizedPipGraph.GetSealedDirectoryNode(artifact);
                                        SealDirectoryKind sealDirectoryKind = finalizedPipGraph.PipTable.GetSealDirectoryKind(node.ToPipId());

                                        return sealDirectoryKind == SealDirectoryKind.Opaque || sealDirectoryKind == SealDirectoryKind.SharedOpaque;
                                    };

                                    success &= OutputCleaner.DeleteOutputs(
                                        engineLoggingContext,
                                        isOutputDir,
                                        finalizedPipGraph.FilterOutputsForClean(
                                            rootFilter).ToArray(),
                                        Context.PathTable,
                                        m_tempCleaner);
                                    ValidateFailureLoggedErrors(success, engineLoggingContext);
                                }

                                // Keep this as close to the Execute phase as possible
                                if (phase.HasFlag(EnginePhases.Schedule) && !exitOnNewGraph && Configuration.Engine.LogStatistics)
                                {
                                    BuildXL.Tracing.Logger.Log.Statistic(
                                        engineLoggingContext,
                                        new BuildXL.Tracing.Statistic
                                        {
                                            Name = Statistics.TimeToFirstPipSyntheticMs,
                                            Value = (int)(DateTime.UtcNow - m_processStartTimeUtc).TotalMilliseconds,
                                        });
                                }

                                ThreadPoolHelper.ConfigureWorkerThreadPools(Configuration.Schedule.MaxProcesses);

                                // We are done with the Schedule phase. Config is final at this point, so we can log it now.
                                var configLoggingTask = Configuration.SerialzieToFileAsync(Context.PathTable, m_translator, indent: true, includePaths: true, ignoreNulls: false);

                                if (success && !exitOnNewGraph && phase.HasFlag(EnginePhases.Execute))
                                {
                                    Contract.Assert(
                                        phase.HasFlag(EnginePhases.Schedule),
                                        "Must have already scheduled the values. It should be impossible to Execute without scheduling.");
                                    Contract.Assert(engineSchedule != null, "Scheduler is non-null when we are at least in the Schedule phase.");

                                    WorkerService workerservice = null;

                                    if (Configuration.Distribution.BuildRole == DistributedBuildRoles.Worker)
                                    {
                                        workerservice = m_workerService;
                                    }

                                    var stats = default(ExecuteStatistics);
                                    using (var executePhase = StartPhase(
                                        loggingContext,
                                        EnginePhases.Execute,
                                        Logger.Log.ExecutePhaseStart,
                                        (context, executeStats) =>
                                        {
                                            m_enginePerformanceInfo.LimitingResourcePercentages = engineSchedule.Scheduler.GetLimitingResourcePercentages();
                                            Logger.Log.ExecutePhaseComplete(
                                                context,
                                                executeStats,
                                                m_enginePerformanceInfo.LimitingResourcePercentages);
                                            m_enginePerformanceInfo.ExecutePhaseDurationMs = executeStats.ElapsedMilliseconds;
                                        },
                                        () => stats))
                                    {
                                        var executePhaseLoggingContext = executePhase.LoggingContext;
                                        Contract.Assert(
                                            executePhaseLoggingContext.GetRootContext() == loggingContext.GetRootContext(),
                                            "PhaseLoggingContext's root context doesn't match AppLoggingContext's root.");
                                        Contract.Assert(
                                            executePhaseLoggingContext.GetRootContext() == engineLoggingContext.GetRootContext(),
                                            "PhaseLoggingContext's root context doesn't match pm's root.");
                                        success &= engineSchedule.ExecuteScheduledPips(
                                            executePhaseLoggingContext,
                                            workerservice);
                                        ValidateFailureLoggedErrors(success, engineLoggingContext);
                                    }
                                }

                                Task<bool> postExecutionTasks = Task.FromResult(true);

                                // Post execution tasks are only performed on orchestrator.
                                if (Configuration.Distribution.BuildRole != DistributedBuildRoles.Worker && engineSchedule != null)
                                {
                                    // Even if the execution phase failed or was skipped, we want to persist / finish persisting some structures like the exported pip graph.
                                    // TODO: Should this also happen in the event we have a fully constructed engine schedule, but e.g. evaluation failures?
                                    //       Need to quantify how successful schedule construction was, and branch in ProcessEndOfBuild accordingly.

                                    postExecutionTasks = engineSchedule.ProcessPostExecutionTasksAsync(
                                        loggingContext,
                                        Context,
                                        Configuration);
                                }

                                if (TestHooks == null && !string.IsNullOrEmpty(PipEnvironment.RestrictedTemp))
                                {
                                    m_tempCleaner.RegisterDirectoryToDelete(PipEnvironment.RestrictedTemp, false);
                                }

                                // The file content table should now contain all of the hashes needed for this build.
                                // At this point we may have failed (but have not exploded), so it is safe to write it out. Note that we might want to write it
                                // out even if we did not run the execution phase at all, due to file content table usage before then (e.g. cached graph reloading).
                                var savingFileContentTableTask = FileContentTable.IsStub
                                    ? Task.FromResult(true)
                                    : TrySaveFileContentTable(loggingContext);

                                // Saving file content table and post execution tasks are happening in parallel.
                                success &= await postExecutionTasks;
                                success &= await savingFileContentTableTask;

                                ValidateFailureLoggedErrors(success, engineLoggingContext);

                                if (!savingFileContentTableTask.Result)
                                {
                                    Contract.Assert(
                                        engineLoggingContext.ErrorWasLogged,
                                        "An error should have been logged during saving file content table.");
                                    return BuildXLEngineResult.Failed(engineState);
                                }
                                var configLoggingResult = await configLoggingTask;
                                if (!configLoggingResult.Succeeded)
                                {
                                    // Serialization / logging might throw. If it does happen, it has no impact on a build process,
                                    // so just log a warning and move on.
                                    UnexpectedCondition.Log(loggingContext, $"An exception occurred while serializing config to a file. Exception: {configLoggingResult.Failure.DescribeIncludingInnerFailures()}");
                                }
                                completedTryBlock = true;
                            }
                            finally
                            {
                                // This section on shutdown is known to hang in some scenarios on Linux
                                // This background thread will kill the process if hung.
                                // The cancellation token below will be signalled if no hang occurs.
                                var timeoutCancellationTokenSource = new CancellationTokenSource();
                                Thread backgroundThread = null;

                                // success being true here means all pips in the build succeeded
                                // since a pip failure would log an error and would trigger an assert in ValidateFailureLoggedErrors if success was true with no errors
                                // In which case we should be safe to trigger exit with an abnormal exit code if necessary.
                                if (success && completedTryBlock && OperatingSystemHelper.IsLinuxOS)
                                {
                                    // This thread will throw an exception on completion that will trigger dump collection
                                    // on unhandled failure.
                                    backgroundThread = new Thread(() =>
                                    {
                                        try
                                        {
                                            Task.Delay(TimeSpan.FromMinutes(10), timeoutCancellationTokenSource.Token).GetAwaiter().GetResult();
                                            if (timeoutCancellationTokenSource.IsCancellationRequested)
                                            {
                                                return;
                                            }

                                            // Throw an unhandled exception to trigger dump collection on the BuildXLApp layer
                                            throw new BuildXLException("BuildXL hung on engine shutdown.", ExceptionRootCause.ProcessHung);
                                        }
                                        catch (TaskCanceledException)
                                        {
                                            return;
                                        }
                                    })
                                    {
                                        IsBackground = true
                                    };
                                    backgroundThread.Start();
                                }

                                if (ebpfDaemonTask != null)
                                {
                                    // If EBPF is on, the daemon task has probably been awaited already by running pips. But since we are about to tear everything down
                                    // let's get a definitive answer regarding whether there was any problem with EBPF
                                    var ebpfDaemon = await ebpfDaemonTask;
                                    // Log some counters about ebpf initialization times
                                    LoggingHelpers.LogCategorizedStatistic(loggingContext, "EBPFInitialization", "TimeWaitedMs", ebpfDaemonTask.InitializationTime.Milliseconds);
                                    LoggingHelpers.LogCategorizedStatistic(loggingContext, "EBPFInitialization", "OverlappedInitializationMs", ebpfDaemonTask.OverlappedInitialization.Milliseconds);

                                    if (ebpfDaemon.Succeeded)
                                    {
                                        // These errors are not expected. They are indicating a situation where EBPF was initialized successfully
                                        // but then the daemon failed at some point while the build was running. Pips may have failed as well as a result
                                        // but log these errors to provide more insights into the failure.
                                        if (ebpfDaemon.Result.EBPFErrorCount > 0)
                                        {
                                            Logger.Log.ErrorEBPFFailedUnexpectedly(loggingContext, ebpfDaemon.Result.EBPFErrors);
                                            success = false;
                                        }
                                    }
                                    else
                                    {
                                        success = false;
                                    }

                                    ebpfDaemonTask.Dispose();
                                }

                                // Ensure the task that saves the graph to the content cache has finished
                                try
                                {
                                    await (m_graphCacheContentCachePut ?? Task.CompletedTask);
                                }
                                catch (Exception e)
                                {
                                    BuildXL.Tracing.UnexpectedCondition.Log(loggingContext, e.ToString());
                                }

                                // Ensure the execution log supporting graph files have finished copying to the logs directory
                                await (m_executionLogGraphCopy ?? Task.CompletedTask);
                                await (m_previousInputFilesCopy ?? Task.CompletedTask);

                                LogStats(loggingContext, engineSchedule, cacheInitializationTask, constructScheduleResult);

                                Context.EngineCounters.MeasuredDispose(m_orchestratorService, EngineCounter.OrchestratorServiceDisposeDuration);

                                Context.EngineCounters.MeasuredDispose(m_workerService, EngineCounter.WorkerServiceDisposeDuration);

                                if (Configuration.Engine.ReuseEngineState)
                                {
                                    // There are three places where EngineState get disposed:
                                    // (1) When a new engine schedule is constructed from scratch, we dispose the existing engine state.
                                    // (2) When the graph cache is a hit and BuildXL tries to reload the graph from the engine state, the engine state gets disposed if the engine state and engine cache dir are out-of-sync.
                                    //     this happens when the engine cache dir is manually edited externally or another BuildXL build (non-server) changed the engine cache dir during the lifetime of the engine state.
                                    //     EngineState.Version property and EngineState file in the engineCache dir allow us to understand whether they are in-sync.
                                    // (3) On creating failed BuildXLEngineResult.
                                    if (engineSchedule != null)
                                    {
                                        // If the build graph is successfully created, then we create one or reuse based on EngineSchedule
                                        newEngineState = engineSchedule.GetOrCreateNewEngineState(engineState);
                                    }
                                    else
                                    {
                                        // If the build is unsuccessful, i.e., engineSchedule is null, and engine state is not disposed, 
                                        // then reuse the existing engine, updating the file content table
                                        newEngineState = !EngineState.IsUsable(engineState)
                                            ? null
                                            : engineState.WithFileContentTable(FileContentTable);
                                    }

                                    Contract.Assert(newEngineState == null || ReferenceEquals(FileContentTable, newEngineState.FileContentTable), "The file content table wasn't correctly updated");
                                    Contract.Assume(EngineState.CorrectEngineStateTransition(engineState, newEngineState, out var incorrectMessage), incorrectMessage);
                                }

                                if (engineSchedule != null)
                                {
                                    // We cannot dispose the PipTable in the EngineSchedule if TestHooks or Visualization is enabled.
                                    // We transfer PipTable ownership to TestHooks or EngineLiveVisualizationInformation if at least one of them are enabled.
                                    // DYNAMIC-GRAPH: EngineTestHooksData retains only the concrete production Scheduler.
                                    // Transferring ownership for DynamicScheduler would orphan the PipTable, so its schedule keeps ownership.
                                    if (TestHooks?.Scheduler != null && engineSchedule is EngineSchedule regularEngineSchedule)
                                    {
                                        var isTransferred = regularEngineSchedule.TransferPipTableOwnership(TestHooks.Scheduler.Value.PipGraph.PipTable);
                                        Contract.Assume(isTransferred);

                                        var directedGraph = TestHooks.Scheduler.Value.PipGraph.DataflowGraph;
                                        if (regularEngineSchedule.TryTransferDirectedGraphOwnership(directedGraph))
                                        {
                                            TestHooks.TakeDirectedGraphOwnership(directedGraph);
                                        }
                                    }

                                    // Dispose engineSchedule before disposing EngineCache
                                    // Do not move this statement after engineCacheInitialization.GetAwaiter().GetResult() below
                                    engineSchedule.Dispose();
                                }

                                using (Context.EngineCounters.StartStopwatch(EngineCounter.EngineCacheInitDisposeDuration))
                                {
                                    if (cacheInitializationTask != null)
                                    {
                                        // ReSharper disable once ReturnValueOfPureMethodIsNotUsed
                                        var maybeCacheInitializer = await cacheInitializationTask;
                                        if (maybeCacheInitializer.Succeeded)
                                        {
                                            var cacheInitializer = maybeCacheInitializer.Result;
                                            // Check for successful cache session close, otherwise fail the build
                                            Possible<string, Failure> cacheCloseResult = cacheInitializer.Close();
                                            if (!cacheCloseResult.Succeeded)
                                            {
                                                Logger.Log.CacheSessionCloseFailed(
                                                    loggingContext,
                                                    cacheCloseResult.Failure.DescribeIncludingInnerFailures());
                                                success = false;
                                            }
                                            Context.EngineCounters.MeasuredDispose(cacheInitializer, EngineCounter.EngineCacheDisposeDuration);
                                        }
                                    }
                                }

                                cacheInitializationTask?.Dispose();

                                if (Configuration.Engine.LogStatistics)
                                {
                                    Context.EngineCounters.LogAsStatistics("Engine", loggingContext);
                                }
                                await timeoutCancellationTokenSource.CancelAsync();

                                backgroundThread?.Join();
                            }
                        } // End of EngineCache mutex lock
                    } // End of object directory mutex Lock
                } // End of output directory deletion lock
            } // End of perf measurement

            if (ShouldUpgradeFileAccessWarningsToHighLevelError(Configuration) &&
                m_trackingEventListener != null &&
                ((m_trackingEventListener.CountsPerEventId((int)BuildXL.Scheduler.Tracing.LogEventId.FileMonitoringWarning) != 0) ||
                 (m_trackingEventListener.CountsPerEventId((int)BuildXL.Processes.Tracing.LogEventId.PipProcessDisallowedNtCreateFileAccessWarning) != 0)))
            {
                Logger.Log.FileAccessErrorsExist(loggingContext);
                success = false;
            }

            ValidateFailureLoggedErrors(success, loggingContext);
            ValidateSuccessLoggedNoErrors(success, loggingContext);

            return BuildXLEngineResult.Create(
                success,
                m_enginePerformanceInfo,
                previousState: engineState,
                newState: newEngineState,
                shouldDisposePreviousEngineState: false /* Engine state can still be usable. */);
        }

        private FileContentTable LoadFileContentTable(EngineState engineState, LoggingContext engineLoggingContext)
        {
            FileContentTableType type;
            FileContentTable fct;

            var sw = Stopwatch.StartNew();
            if (Configuration.Engine.UseFileContentTable == false)
            {
                // Returns stub if explicitly not use file content table.
                type = FileContentTableType.Stub;
                fct = FileContentTable.CreateStub(engineLoggingContext);
            }
            else if (!EngineState.IsUsable(engineState) || engineState.FileContentTable.IsStub)
            {
                // Create FCT immediately and load entries from disk in the background.
                // The table is usable right away; entries loaded from disk are merged in when loading completes.
                type = FileContentTableType.FromFileOrNew;
                fct = FileContentTable.CreateWithBackgroundLoad(
                                engineLoggingContext,
                                Configuration.Layout.FileContentTableFile.ToString(Context.PathTable),
                                Configuration.Cache.FileContentTableEntryTimeToLive ?? FileContentTable.DefaultTimeToLive);
            }
            else
            {
                // Reuse from engine state
                type = FileContentTableType.FromEngineState;
                fct = FileContentTable.CreateFromTable(engineState.FileContentTable, engineLoggingContext, Configuration.Cache.FileContentTableEntryTimeToLive);
            }

            Logger.Log.EngineLoadedFileContentTable(engineLoggingContext, type.ToString(), sw.ElapsedMilliseconds);
            return fct;
        }

        private static bool ShouldUpgradeFileAccessWarningsToHighLevelError(IConfiguration configuration)
        {
            return !configuration.Logging.FailPipOnFileAccessError && !configuration.Sandbox.FailUnexpectedFileAccesses;
        }

        private DirectoryTranslator CreateDirectoryTranslator(IConfiguration configuration)
        {
            var translations = JoinSubstAndDirectoryTranslation(configuration, Context.PathTable);
            var translator = new DirectoryTranslator();

            translator.AddTranslations(translations, Context.PathTable);
            translator.Seal();

            return translator;
        }

        private void ValidateFailureLoggedErrors(bool success, LoggingContext loggingContext)
        {
            // When cancellation is requested, an error is logged. But not all tasks are long running enough to
            // check the cancellation token. So a step may be successful even when an error is logged. Don't validate
            // success and the error logging matches on cancellation since the build will terminate anyway.
            if (Context.CancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!success)
            {
                Contract.Assert(loggingContext.ErrorWasLogged, "Error should have been logged for non-success");
            }
        }

        /// <summary>
        /// Validates that a successful run logged no errors.
        /// </summary>
        /// <remarks>
        /// This should only be called at the end of a successful engine run. The check was previously made in
        /// <see cref="ValidateFailureLoggedErrors(bool, LoggingContext)"/>, but the check in this method was removed
        /// because some background operations, like initializing the cache or ebpf daemon, may log errors prior to
        /// their result being checked. That can trigger intermediate checks to incorrectly fail. This can be put
        /// off to the end since it is not hard to debug where an bad error message comes from.
        /// </remarks>
        private void ValidateSuccessLoggedNoErrors(bool success, LoggingContext loggingContext)
        {
            if (success && !Context.CancellationToken.IsCancellationRequested)
            {
                if (loggingContext.ErrorWasLogged)
                {
                    throw new BuildXLException("No error should be logged if status is success. " +
                        "Errors logged: " + string.Join(", ", loggingContext.ErrorsLoggedById.ToArray()));
                }
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2001:AvoidCallingProblematicMethods")]
        private void CleanUpFrontEndOnSuccess(bool success, ConstructScheduleResult constructScheduleResult)
        {
            // The front end controller is always disposed, independently of succeeding.
            FrontEndController.Dispose();

            if (success && constructScheduleResult == ConstructScheduleResult.ConstructedNewGraph)
            {
                // This is very important to release the reference to a front end controller
                // and collect the garbage.
                // Front end itself is very heavy and this code releases gigs of memory for a large build.
                FrontEndController = null;

                // Frontend allocates a lot of large objects for parsing.
                // Triggering large object heap compaction
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;

                // In general this is dangerous API, but we know what we're doing. Right?
                GC.Collect();

                // TODO: Investigate if this check is always reliable, and in that case, remove the configuration flag check
                if (Configuration.FrontEnd.FailIfFrontendMemoryIsNotCollected() && FrontEndControllerMemoryObserver.IsFrontEndAlive())
                {
                    // This is a real problem that needs to be addressed.
                    // Crashing the app in this case.
                    throw new InvalidOperationException("Front end memory is not released successfully.");
                }
            }
        }

        private static void ConfigureServicePointManager()
        {
            // As of .NET 4.6 ServicePointManager defaults to int.MaxValue; in .NET 4.5.2 or less,
            // the default value is 2 which is way too low for us.  The primary consumer of Http at this point is Cache.
            // Each cache query makes approximately 1 GetSelectorsCall, 1 concurrent GetContentHashList call
            // and up to 2 additional blob calls to (pre-)fetch files.
#pragma warning disable SYSLIB0014 // Type or member is obsolete. This setting is not used by HttpClient but it is
                                   // used by other classes (which are also obsolete starting Net9) that are present
                                   // in our codebase. The default value used by HttpClient is int.MaxValue.
            ServicePointManager.DefaultConnectionLimit = int.MaxValue;
#pragma warning restore SYSLIB0014 // Type or member is obsolete
        }

        /// <summary>
        /// Creates output directories for the engine, and returns a disposable object that when disposed will delete the redirected links.
        /// </summary>
        [SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope")]
        internal static DirectoryRedirectionTracker CreateOutputDirectories(PathTable pathTable, LoggingContext loggingContext, IConfiguration configuration, string moveDeleteTempDirectory, out bool success)
        {
            Contract.Requires(pathTable != null);

            var container = new DirectoryRedirectionTracker(loggingContext);
            var layout = configuration.Layout;
            success = false;
            try
            {
                FileUtilities.CreateDirectoryWithRetry(layout.ObjectDirectory.ToString(pathTable));
                FileUtilities.CreateDirectoryWithRetry(layout.CacheDirectory.ToString(pathTable));
                FileUtilities.CreateDirectoryWithRetry(layout.EngineCacheDirectory.ToString(pathTable));
                FileUtilities.CreateDirectoryWithRetry(configuration.Logging.LogsDirectory.ToString(pathTable));

                if (configuration.Logging.RedirectedLogsDirectory.IsValid)
                {
                    var redirectedLogsDir = configuration.Logging.RedirectedLogsDirectory.ToString(pathTable);

                    container.CreateRedirection(
                        redirectedLogsDir,
                        configuration.Logging.LogsDirectory.ToString(pathTable),
                        deleteOnDispose: true);
                }

                FileUtilities.CreateDirectoryWithRetry(moveDeleteTempDirectory);
                if (configuration.Layout.NormalizedBuildEngineDirectory.IsValid)
                {
                    container.CreateRedirection(
                        layout.NormalizedBuildEngineDirectory.ToString(pathTable),
                        Directory.GetParent(AssemblyHelper.GetAssemblyLocation(Assembly.GetExecutingAssembly())).FullName,
                        deleteOnDispose: true);
                }

                success = true;
            }
            catch (BuildXLException ex)
            {
                Logger.Log.FailedToCreateEngineOutputDirectories(loggingContext, ex.Message);
            }
            finally
            {
                if (!success)
                {
                    container.Dispose();
                }
            }

            return success ? container : null;
        }

        /// <summary>
        /// Creates a dictionary of all unsafe options mapped to their associated logger functions.
        /// This should be added to every time a new unsafe option is added.
        /// </summary>
        public static Dictionary<string, Action<LoggingContext>> CreateUnsafeOptionLoggers()
        {
            // Associate unsafe command line options with logger warnings
            // If an unsafe option was added to args.cs, a new logging function should be added
            return new Dictionary<string, Action<LoggingContext>>(StringComparer.OrdinalIgnoreCase)
            {
                { "unsafe_AllowCopySymlink", loggingContext => { } /* Special case: unsafe option we do not want logged */ },
                { "unsafe_AllowMissingOutput", Logger.Log.ConfigUnsafeAllowMissingOutput },
                { "unsafe_AssumeCleanOutputs", Logger.Log.ConfigAssumeCleanOutputs },
                { "unsafe_DisableCycleDetection", Logger.Log.ConfigUnsafeDisableCycleDetection },
                { "unsafe_DisableDetours", Logger.Log.ConfigDisableDetours },
                { "unsafe_DisableGraphPostValidation", loggingContext => { } /* Special case: unsafe option we do not want logged */ },
                { "unsafe_EnableDynamicGraph", Logger.Log.DynamicGraphModeEnabled },
                { "unsafe_DisableSharedOpaqueEmptyDirectoryScrubbing", Logger.Log.ConfigUnsafeDisableSharedOpaqueEmptyDirectoryScrubbing },
                { "unsafe_ExistingDirectoryProbesAsEnumerations", Logger.Log.ConfigUnsafeExistingDirectoryProbesAsEnumerations },
                { "unsafe_ForceSkipDeps", Logger.Log.ForceSkipDependenciesEnabled },
                { "unsafe_GlobalPassthroughEnvVars",  loggingContext => { } /* Special case: unsafe option we do not want logged */ },
                { "unsafe_GlobalUntrackedScopes",  loggingContext => { } /* Special case: unsafe option we do not want logged */ },
                { "unsafe_IgnoreReparsePoints", Logger.Log.ConfigIgnoreReparsePoints },
                { "unsafe_IgnoreFullReparsePointResolving", Logger.Log.ConfigIgnoreFullReparsePointResolving },
                { "unsafe_IgnoreUntrackedPathsInFullReparsePointResolving", Logger.Log.ConfigIgnoreUntrackedPathsInFullReparsePointResolving },
                { "unsafe_IgnoreDynamicWritesOnAbsentProbes", Logger.Log.ConfigIgnoreDynamicWritesOnAbsentProbes },
                { "unsafe_IgnoreSetFileInformationByHandle", Logger.Log.ConfigIgnoreSetFileInformationByHandle },
                { "unsafe_MonitorFileAccesses", Logger.Log.ConfigUnsafeDisabledFileAccessMonitoring },
                { "unsafe_PreserveOutputs", Logger.Log.ConfigPreserveOutputs },
                { "unsafe_PreserveOutputsTrustLevel", loggingContext => { } /* Special case: unsafe option we do not want logged */ },
                { "unsafe_SourceFileCanBeInsideOutputDirectory", loggingContext => { } /* Special case: unsafe option we do not want logged */ },
                { "unsafe_UnexpectedFileAccessesAreErrors", Logger.Log.ConfigUnsafeUnexpectedFileAccessesAsWarnings },
                { "unsafe_OptimizedAstConversion", Logger.Log.ConfigUnsafeOptimizedAstConversion },
                { "unsafe_AllowDuplicateTemporaryDirectory", Logger.Log.ConfigUnsafeAllowDuplicateTemporaryDirectory },
                { "unsafe_SkipFlaggingSharedOpaqueOutputs", Logger.Log.ConfigUnsafeSkipFlaggingSharedOpaqueOutputs },
                { "unsafe_IgnorePreserveOutputsPrivatization", Logger.Log.ConfigUnsafeIgnorePreserveOutputsPrivatization },
                { "unsafe_RunPathTranslationForGetFinalPathNameByHandle", Logger.Log.ConfigUnsafeRunPathTranslationForGetFinalPathNameByHandle },
                { "unsafe_RunPathTranslationForDeviceIoControlGetReparsePoint", Logger.Log.ConfigUnsafeRunPathTranslationForDeviceIoControlReparsePoint },
                { "unsafe_DoNotApplyAllowListToDynamicOutputs", loggingContext => { } /* Special case: unsafe option we do not want logged because the option is temporary and the default value is unsafe */ },
                { "unsafe_MonitorCreateProcessAsUser", Logger.Log.ConfigUnsafeMonitorCreateProcessAsUser },
                { "unsafe_TreatStatAsProbe", loggingContext => {} /* Special case: unsafe option we do not want logged because the default value is unsafe and the option should be temporary */ }
            };
        }

        // Keep this method and DynamicGraphWorkingNotes.md in sync as restrictions are implemented or removed.
        private static bool ConfigureDynamicGraphMode(
            ConfigurationImpl mutableConfig,
            ICommandLineConfiguration initialCommandLineConfiguration,
            LoggingContext loggingContext)
        {
            if (!mutableConfig.Engine.UnsafeEnableDynamicGraph)
            {
                return true;
            }

            var incompatibleOptions = new List<string>();

            if (mutableConfig.Distribution.BuildRole != DistributedBuildRoles.None)
            {
                incompatibleOptions.Add("distributed builds");
            }

            if (mutableConfig.Schedule.IncrementalScheduling)
            {
                incompatibleOptions.Add("incremental scheduling");
            }

            if (mutableConfig.Sandbox.FileSystemMode == FileSystemMode.RealAndPipGraph ||
                mutableConfig.Sandbox.FileSystemMode == FileSystemMode.AlwaysMinimalWithAlienFilesGraph)
            {
                incompatibleOptions.Add($"filesystem mode '{mutableConfig.Sandbox.FileSystemMode}'");
            }

            if (mutableConfig.Engine.Scrub || mutableConfig.Engine.ScrubDirectories.Count != 0)
            {
                incompatibleOptions.Add("scrubbing");
            }

            if (mutableConfig.Cache.CachedGraphLastBuildLoad || HasExplicitlyLoadedGraph(mutableConfig.Cache))
            {
                incompatibleOptions.Add("explicit graph loading");
            }

            if (mutableConfig.Cache.CacheGraph)
            {
                mutableConfig.Cache.CacheGraph = false;
                Logger.Log.DynamicGraphConfigurationOptionDisabled(loggingContext, nameof(mutableConfig.Cache.CacheGraph));
            }

            if (incompatibleOptions.Count != 0)
            {
                Logger.Log.DynamicGraphConfigurationIncompatible(loggingContext, string.Join(", ", incompatibleOptions));
                return false;
            }

            return true;
        }

        [SuppressMessage("Microsoft.Interoperability", "CA1404:CallGetLastErrorImmediatelyAfterPInvoke", Justification = "Intentionally wrapping GetLastWin32Error")]
        private bool LogAndValidateConfiguration(LoggingContext loggingContext)
        {
            LogExperimentalOptions(loggingContext, Configuration);

            var artificialCacheMissOptions = Configuration.Cache.ArtificialCacheMissConfig;
            if (artificialCacheMissOptions != null)
            {
                var effectiveMissRate = artificialCacheMissOptions.IsInverted
                    ? ushort.MaxValue - artificialCacheMissOptions.Rate
                    : artificialCacheMissOptions.Rate;
                var effectiveMissRateDouble = (double)effectiveMissRate / ushort.MaxValue;
                var regularSign = artificialCacheMissOptions.IsInverted ? "~" : string.Empty;
                var regular = I($"{regularSign}{(double)artificialCacheMissOptions.Rate / ushort.MaxValue}#{artificialCacheMissOptions.Seed}");
                var invertedSign = !artificialCacheMissOptions.IsInverted ? "~" : string.Empty;
                var inverted =
                    I($"{invertedSign}{(double)(ushort.MaxValue - artificialCacheMissOptions.Rate) / ushort.MaxValue}#{artificialCacheMissOptions.Seed}");

                Logger.Log.ConfigArtificialCacheMissOptions(loggingContext, effectiveMissRateDouble, regular, inverted);
            }

            if (Configuration.Schedule.LowPriority)
            {
                if (!JobObject.SetLimitInformationOnCurrentProcessJob(priorityClass: ProcessPriorityClass.BelowNormal))
                {
                    Logger.Log.AssignProcessToJobObjectFailed(loggingContext, NativeWin32Exception.GetFormattedMessageForNativeErrorCode(System.Runtime.InteropServices.Marshal.GetLastWin32Error()));
                }
            }

            var unsafeOptionLoggers = CreateUnsafeOptionLoggers();

            // Log a warning for every unsafe option enabled by command line
            foreach (var opt in Configuration.CommandLineEnabledUnsafeOptions)
            {
                Contract.Assert(unsafeOptionLoggers.ContainsKey(opt));
                unsafeOptionLoggers[opt](loggingContext);
            }

            // Layout has been set up including directory creation. If journals are required,
            // we want to make sure that all key engine directories have a journal enabled.
            // This can catch configuration issues before the execution phase.
            if (!OperatingSystemHelper.IsUnixOS && !VerifyJournalAvailableForEngineVolumesIfRequired(loggingContext))
            {
                return false;
            }

            if (Configuration.FrontEnd.DebugScript() && Configuration.FrontEnd.ProfileScript())
            {
                Logger.Log.ConfigDebuggingAndProfilingCannotBeSpecifiedSimultaneously(loggingContext);
                return false;
            }

            if (!Configuration.FrontEnd.UseLegacyOfficeLogic())
            {
                // DScript V1 remnant warnings of deprecation
                if (Configuration.Packages != null)
                {
                    Logger.Log.WarnToNotUsePackagesButModules(loggingContext, Configuration.Layout.PrimaryConfigFile.ToString(Context.PathTable));
                }

                // DScript warnings for orphaned projects. Unfortunately given the current implementation lots of codebases have
                // to still set it to an empty array to function, so we'll need a multi-state deprecation.
                if (Configuration.Projects != null && Configuration.Projects.Count() > 0)
                {
                    var currentImplicitModuleName = Configuration.Layout.PrimaryConfigFile.GetParent(Context.PathTable).GetName(Context.PathTable).ToString(Context.StringTable);
                    Logger.Log.WarnToNotUseProjectsField(loggingContext, Configuration.Layout.PrimaryConfigFile.ToString(Context.PathTable), Names.ModuleConfigDsc, currentImplicitModuleName);
                }
            }

            return true;
        }

        private static void LogExperimentalOptions(LoggingContext loggingContext, IConfiguration config)
        {
            bool hasExperimentalOptions = false;
            var builder = new StringBuilder();

            Action<bool, string> appendConditionally = (condition, text) =>
            {
                if (!condition)
                {
                    return;
                }

                AppendWithSeparator(builder, text);
                hasExperimentalOptions = true;
            };

            appendConditionally(config.Sandbox.ForceReadOnlyForRequestedReadWrite, "Force read-only for requested read-write access");
            appendConditionally(config.Experiment.UseSubstTargetForCache, "Using subst target for the cache");

            if (hasExperimentalOptions)
            {
                Logger.Log.ConfigUsingExperimentalOptions(loggingContext, builder.ToString());
            }
        }

        private static void AppendWithSeparator(StringBuilder builder, string append)
        {
            if (builder.Length > 0)
            {
                builder.Append(", ");
            }

            builder.Append(append);
        }

        /// <summary>
        /// If a change journal is needed in the current configuration, verifies that key engine directories (such as the object directory and cache directory)
        /// are on a journal-enabled volume. If false is returned, an error has been logged.
        /// This should be called after all engine directories have been created with <see cref="BuildXLEngine.CreateOutputDirectories" />.
        /// </summary>
        private bool VerifyJournalAvailableForEngineVolumesIfRequired(LoggingContext loggingContext)
        {
            bool isRequired = Configuration.Engine.VerifyJournalForEngineVolumes;
            bool allEnabled =
                VerifyJournalAvailableForPath(loggingContext, Configuration.Layout.SourceDirectory, isRequired) &&
                VerifyJournalAvailableForPath(loggingContext, Configuration.Layout.ObjectDirectory, isRequired) &&
                VerifyJournalAvailableForPath(loggingContext, Configuration.Layout.CacheDirectory, isRequired) &&
                VerifyJournalAvailableForPath(loggingContext, Configuration.Layout.BuildEngineDirectory, isRequired) &&
                VerifyJournalAvailableForPath(loggingContext, Configuration.Layout.EngineCacheDirectory, isRequired);

            return !isRequired || allEnabled;
        }

        /// <summary>
        /// Verifies that a path is possibly on a volume with an enabled change journal. If false is returned, an error has been logged.
        /// </summary>
        private bool VerifyJournalAvailableForPath(LoggingContext loggingContext, AbsolutePath path, bool isRequired)
        {
            Contract.Requires(path.IsValid);

            bool possiblyEnabled = IsJournalPossiblyAvailableForPath(Context.PathTable, path, out AbsolutePath finalPath);
            if (!possiblyEnabled)
            {
                var drive = finalPath.GetRoot(Context.PathTable).ToString(Context.PathTable).TrimEnd('\\');
                var pathStr = path.ToString(Context.PathTable);
                var finalPathStr = finalPath.IsValid ? finalPath.ToString(Context.PathTable) : string.Empty;
                var command = GetConfigureJournalCommand(drive);

                if (isRequired)
                {
                    Logger.Log.JournalRequiredOnVolumeError(
                        loggingContext,
                        drive,
                        pathStr,
                        finalPathStr,
                        command);
                }
                else
                {
                    Logger.Log.JournalNotEnabledOnVolumeWarning(
                        loggingContext,
                        drive,
                        pathStr,
                        finalPathStr,
                        command);
                }
            }

            return possiblyEnabled;
        }

        /// <summary>
        /// Command to configure the journal for a given volume drive
        /// </summary>
        private static string GetConfigureJournalCommand(string drive)
        {
            // (hold up to ~5M records and costs ~512mb)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "fsutil") + " usn createjournal m=0x20000000 a=0x8000000 " + drive;
        }

        /// <summary>
        /// Low-risk check if a path is definitely on a volume with a disabled change journal. In some configurations, the journal is
        /// required and so we want to fail early if misconfiguration is apparent.
        /// </summary>
        private static bool IsJournalPossiblyAvailableForPath(PathTable pathTable, AbsolutePath path, out AbsolutePath finalPath)
        {
            Contract.Requires(pathTable != null);
            Contract.Requires(path.IsValid);

            finalPath = path;

            // We open the path without reparse point flag. This will returns the handle to the final path, if the original
            // path is a junction or symlink. This means that we will check the journal availability of the volume where the final path
            // resides.
            OpenFileResult result = FileUtilities.TryOpenDirectory(
                path.ToString(pathTable),
                FileShare.Delete | FileShare.ReadWrite,
                out SafeFileHandle handle);

            using (handle)
            {
                if (result.Succeeded)
                {
                    Possible<VersionedFileIdentity, Failure<VersionedFileIdentity.IdentityUnavailabilityReason>> possibleIdentity =
                        VersionedFileIdentity.TryQuery(handle);

                    if (!possibleIdentity.Succeeded &&
                        possibleIdentity.Failure.Content == VersionedFileIdentity.IdentityUnavailabilityReason.NotSupported)
                    {
                        try
                        {
                            // For correct reporting, we try to get the final path, so that we know precisely which volume
                            // that does not have the journal capability.
                            string finalPathStr = FileUtilities.GetFinalPathNameByHandle(handle);
                            finalPath = AbsolutePath.Create(pathTable, finalPathStr);
                        }
                        catch (NativeWin32Exception)
                        {
                            // GetFinalPathNameByHandle currently only throws NativeWin32Exception.
                            finalPath = path;
                        }

                        return false;
                    }
                }
            }

            return true;
        }

        private async Task<bool> TrySaveFileContentTable(LoggingContext loggingContext)
        {
            try
            {
                await FileContentTable.SaveAsync(Configuration.Layout.FileContentTableFile.ToString(Context.PathTable));
            }
            catch (BuildXLException ex)
            {
                Logger.Log.EngineErrorSavingFileContentTable(
                    loggingContext,
                    Configuration.Layout.FileContentTableFile.ToString(Context.PathTable),
                    ex.LogEventMessage);
                return false;
            }

            return true;
        }

        private TimedBlock<EmptyStruct, TEndObject> StartPhase<TEndObject>(
            LoggingContext loggingContext,
            EnginePhases phase,
            Action<LoggingContext> startAction,
            Action<LoggingContext, TEndObject> endAction,
            Func<TEndObject> endObjGetter)
            where TEndObject : IHasEndTime
        {
            var tb = TimedBlock<EmptyStruct, TEndObject>.Start(
                loggingContext,
                m_collector,
                phase.ToString(),
                (context, startObject) => startAction(context),
                default(EmptyStruct),
                (context, endObject) =>
                {
                    endAction(context, endObject);
                    EndPhase(phase);
                },
                endObjGetter);

            return tb;
        }

        private static void EndPhase(EnginePhases phase)
        {
            EngineEnvironmentSettings.TryLaunchDebuggerAfterPhase(phase);
        }

        /// <summary>
        /// Result of constructing the schedule
        /// </summary>
        /// <remarks>
        /// Needed to differentiate whether the graph was constructed or reloaded for sake of optionally calling a GC
        /// </remarks>
        private enum ConstructScheduleResult
        {
            None,
            Failure,
            ConstructedNewGraph,
            ReusedExistingGraph,
            ExitOnNewGraph
        }

        /// <summary>
        /// The steps needed to construct the Schedule.
        /// Note that <paramref name="engineSchedule" /> may be null even on successful return (depending on phase).
        /// </summary>
        [SuppressMessage("Microsoft.Maintainability", "CA1505:AvoidUnmaintainableCode")]
        private ConstructScheduleResult ConstructSchedule(
            LoggingContext loggingContext,
            int maxDegreeOfParallelism,
            CacheInitializationTask cacheInitializationTask,
            JournalState journalState,
            EngineState engineState,
            bool skipScrubbingOnCleanMachine,
            out EBPFDaemonTask eBPFDaemonTask,
            out IEngineSchedule engineSchedule,
            out RootFilter rootFilter)
        {
            Contract.Requires(maxDegreeOfParallelism > 0, "maxDegreeOfParallelism > 0");

            engineSchedule = null;
            rootFilter = null;
            bool enablePartialEvaluation = Configuration.FrontEnd.UsePartialEvaluation();

            bool reusedGraph = false;

            eBPFDaemonTask = null;

            if (Configuration.Engine.Phase == EnginePhases.None)
            {
                EndPhase(EnginePhases.None);
                return ConstructScheduleResult.None;
            }

            var cachedGraphIdToLoad = Configuration.Cache.CachedGraphIdToLoad;
            GraphFingerprint graphFingerprint;
            if (!string.IsNullOrEmpty(cachedGraphIdToLoad))
            {
                var parsed = Fingerprint.TryParse(cachedGraphIdToLoad, out var fingerprint);
                Contract.Assert(parsed);

                // the id is already validated by argument parsing.
                var compositeFingerprint = CompositeGraphFingerprint.Zero;
                compositeFingerprint.OverallFingerprint = new ContentFingerprint(fingerprint);

                graphFingerprint = new GraphFingerprint(compositeFingerprint, compositeFingerprint);
            }
            else
            {
                // The fingerprint needs to include the values that get evaluated.
                EvaluationFilter partialEvaluationData = EvaluationFilter.Empty;
                if (enablePartialEvaluation &&
                    !EngineSchedule.TryGetEvaluationFilter(
                        loggingContext,
                        Context,
                        m_initialCommandLineConfiguration,
                        Configuration,
                        out partialEvaluationData))
                {
                    Contract.Assume(loggingContext.ErrorWasLogged, "An error should have been logged during graph scheduling.");
                    return ConstructScheduleResult.Failure;
                }

                graphFingerprint = Configuration.Distribution.BuildRole != DistributedBuildRoles.Worker
                    ? GraphFingerprinter.TryComputeFingerprint(
                        loggingContext,
                        m_initialCommandLineConfiguration.Startup,
                        Configuration,
                        Context.PathTable,
                        // Get deserialized version of evaluation filter so that it no longer depends on path table.
                        partialEvaluationData.GetDeserializedFilter(),
                        FileContentTable,
                        m_commitId,
                        m_pipSpecificPropertiesConfig,
                        TestHooks)
                    : null;
            }

            var phase = Configuration.Engine.Phase;
            using GraphReuseResult reuseResult = phase.HasFlag(EnginePhases.Schedule)
                &&
                ((IsGraphCacheConsumptionAllowed() && graphFingerprint != null) ||
                 Configuration.Distribution.BuildRole == DistributedBuildRoles.Worker)
                ? AttemptToReuseGraph(
                    loggingContext,
                    maxDegreeOfParallelism,
                    graphFingerprint,
                    m_initialCommandLineConfiguration.Startup.Properties,
                    cacheInitializationTask,
                    journalState,
                    engineState)
                : null;

            if (reuseResult != null)
            {
                if (TestHooks != null)
                {
                    TestHooks.CaptureGraphReuseResult(reuseResult);
                }

                if (reuseResult.IsFullReuse)
                {
                    engineSchedule = reuseResult.EngineSchedule;
                    reusedGraph = true;

                    if (!ValidateSharedOpaqueDirectoriesRequireSandboxing(loggingContext, engineSchedule.PipTable))
                    {
                        return ConstructScheduleResult.Failure;
                    }
                }

                if (engineSchedule == null)
                {
                    if (Configuration.Distribution.BuildRole == DistributedBuildRoles.Worker)
                    {
                        Logger.Log.DistributionWorkerCouldNotLoadGraph(loggingContext);
                        return ConstructScheduleResult.Failure;
                    }

                    var cacheConfiguration = Configuration.Cache;
                    if (HasExplicitlyLoadedGraph(cacheConfiguration))
                    {
                        if (cacheConfiguration.CachedGraphPathToLoad.IsValid)
                        {
                            Logger.Log.PipGraphByPathFailure(loggingContext, cacheConfiguration.CachedGraphPathToLoad.ToString(Context.PathTable));
                            return ConstructScheduleResult.Failure;
                        }

                        if (!string.IsNullOrEmpty(cacheConfiguration.CachedGraphIdToLoad))
                        {
                            Logger.Log.PipGraphByIdFailure(loggingContext, cacheConfiguration.CachedGraphIdToLoad);
                            return ConstructScheduleResult.Failure;
                        }

                        Contract.Assert(false, "Unhandled explicit graph load");
                    }
                }

                m_enginePerformanceInfo.CacheInitializationDurationMs = (long)cacheInitializationTask.InitializationTime.TotalMilliseconds;
            }

            // Start EBPF daemon if needed. IF EBPF is not enabled, this will just return a completed task
            // We will await this task when the first pip is about to run, but in the meantime it can overlap with other work
            // Observe we do this here after the Context was maybe invalidated and a new one was loaded
            // We don't create an ebpf daemon for test instances of the Engine because BuildXL should have already started
            // the daemon.
            bool enableEBPF = Configuration.Sandbox.EnableEBPFLinuxSandbox;

            // The EBPF runner needs to have the right capabilities set. This requires sudo rights.
            if (OperatingSystemHelper.IsUnixOS && enableEBPF)
            {
                // Check that all required native libraries are installed before attempting anything else.
                if (!SandboxConnectionLinuxEBPF.TryValidateRequiredNativeLibraries(out string missingLibsError))
                {
                    Logger.Log.EBPFRequiredNativeLibrariesMissing(loggingContext, missingLibsError);
                    return ConstructScheduleResult.Failure;
                }

                if (!UnixBpfUtils.TryMountBpfFileSystemIfNeeded(
                    Configuration.Interactive,
                    out string mountFailure,
                    () => Logger.Log.EBPFBpfFileSystemSudoPrompt(loggingContext)))
                {
                    Logger.Log.CannotMountEBPFBpfFileSystem(loggingContext, mountFailure);
                    return ConstructScheduleResult.Failure;
                }

                if (!UnixGetCapUtils.TrySetEBPFCapabilitiesIfNeeded(
                    SandboxConnectionLinuxEBPF.EBPFRunner,
                    Configuration.Interactive,
                    out string failure,
                    () => Logger.Log.EBPFCapabilitiesSudoPrompt(loggingContext),
                    // Try to set the capabilities with up to 3 retries. We've seen occasional transient failures when setting capabilities.
                    retries: 3,
                    (retriesLeft, error) => Logger.Log.EBPFCapabilitiesRetrying(loggingContext, retriesLeft, error)))
                {
                    Logger.Log.CannotSetEBPFCapabilities(loggingContext, failure);
                    return ConstructScheduleResult.Failure;
                }
            }

            eBPFDaemonTask = EBPFDaemon.CreateEBPFDaemonTask(
                // TODO: remove the forced option when interpose can be retired.
                enableEBPF,
                Configuration.Layout.ObjectDirectory,
                Context.PathTable,
                loggingContext,
                // The max degree of parallelism is defined by the max number of processes that can run in parallel and require a sandbox. These are regular process
                // pips plus light pips.
                Configuration.Schedule.MaxLight + Configuration.Schedule.MaxProcesses,
                Configuration.Sandbox.LogObservedFileAccesses,
                Context.CancellationToken);

            if (Configuration.Engine.ExitOnNewGraph && !reusedGraph)
            {
                Logger.Log.ExitOnNewGraph(loggingContext);
                return ConstructScheduleResult.ExitOnNewGraph;
            }

            m_buildViewModel.SetContext(Context);

            try
            {
                if (engineSchedule == null)
                {
                    // We have established a graph cache miss, and may choose to save a graph for next time.
                    // We need an input tracker to accumulate all spec, config, assembly, etc. inputs which
                    // we use as part of constructing a new graph; the resulting assertions are
                    // used to validate re-use of this new graph on subsequent runs.
                    InputTracker inputTrackerForGraphConstruction;
                    if (Configuration.Engine.UnsafeEnableDynamicGraph)
                    {
                        // DYNAMIC-GRAPH: Frontend evaluation can observe files produced by pips that are
                        // already executing. Those paths legitimately transition from absent to present, which violates
                        // InputTracker's immutable graph-input model. Graph caching is disabled in this mode, so do not
                        // track construction inputs until the dynamic protocol has an explicit publication barrier.
                        inputTrackerForGraphConstruction = InputTracker.CreateDisabledTracker(loggingContext);
                    }
                    else if (graphFingerprint != null)
                    {
                        if (reuseResult?.InputChanges != null)
                        {
                            inputTrackerForGraphConstruction = InputTracker.ContinueExistingTrackerWithInputChanges(
                                loggingContext,
                                FileContentTable,
                                reuseResult.InputChanges,
                                graphFingerprint.ExactFingerprint);

                            // For instance, a spec is changed and it uses 'glob' instead of 'globR' and we should remove some tracked directories.
                            // Instead of modifying the set of directory fingerprints, let's retrack the directories by starting with an empty set.
                            inputTrackerForGraphConstruction.ClearDirectoryFingerprints();
                        }
                        else
                        {
                            inputTrackerForGraphConstruction = InputTracker.Create(
                                loggingContext,
                                FileContentTable,
                                journalState,
                                graphFingerprint.ExactFingerprint);
                        }
                    }
                    else
                    {
                        inputTrackerForGraphConstruction = InputTracker.CreateDisabledTracker(loggingContext);
                    }

                    // must not use previously created 'mountsTable' (in 'DoRun') because the context
                    // and its path table might have been invalidated/changed in the meantime
                    var mountsTable = MountsTable.CreateAndRegister(loggingContext, Context, Configuration, m_initialCommandLineConfiguration.Startup.Properties);

                    using (var frontEndEngineAbstraction = new FrontEndEngineImplementation(
                        loggingContext,
                        Context.PathTable,
                        Configuration,
                        m_initialCommandLineConfiguration.Startup,
                        mountsTable,
                        inputTrackerForGraphConstruction,
                        m_directoryTranslator,
                        () => FileContentTable,
                        Configuration.Logging.GetTimerUpdatePeriodInMs(),
                        reuseResult?.IsPartialReuse == true,
                        FrontEndController))
                    {
                        PipGraph newlyEvaluatedGraph;
                        if (TestHooks?.FrontEndEngineAbstraction != null)
                        {
                            TestHooks.FrontEndEngineAbstraction.Value = frontEndEngineAbstraction;
                        }

                        var sw = Stopwatch.StartNew();
                        // Create the evaluation filter
                        EvaluationFilter evaluationFilter;
                        if (enablePartialEvaluation)
                        {
                            if (!EngineSchedule.TryGetEvaluationFilter(
                                loggingContext,
                                Context,
                                m_initialCommandLineConfiguration,
                                Configuration,
                                out evaluationFilter))
                            {
                                Contract.Assume(loggingContext.ErrorWasLogged, "An error should have been logged during graph scheduling.");
                                return ConstructScheduleResult.Failure;
                            }
                        }
                        else
                        {
                            evaluationFilter = EvaluationFilter.Empty;
                        }

                        DynamicEngineSchedule dynamicEngineSchedule = null;
                        Func<IPipGraphBuilder, bool> onPipGraphBuilderCreated = null;
                        if (Configuration.Engine.UnsafeEnableDynamicGraph && phase.HasFlag(EnginePhases.Schedule))
                        {
                            // DYNAMIC-GRAPH: Start constructing the dynamic schedule as soon as the mutable
                            // graph is available, before frontend evaluation completes.
                            onPipGraphBuilderCreated = pipGraphBuilder =>
                            {
                                var dynamicGraph = pipGraphBuilder as IDynamicGraph;
                                // DYNAMIC-GRAPH: Dynamic mode requires the graph builder to expose live admissions.
                                Contract.Assert(dynamicGraph != null, "Dynamic graph mode requires a builder implementing IDynamicGraph.");

                                Possible<CacheInitializer> possibleCacheInitializer = cacheInitializationTask.GetAwaiter().GetResult();
                                if (!possibleCacheInitializer.Succeeded)
                                {
                                    Logger.Log.ErrorCacheInitializationForEngineScheduleConstruction(
                                        loggingContext,
                                        possibleCacheInitializer.Failure.Describe());
                                    return false;
                                }

                                dynamicEngineSchedule = DynamicEngineSchedule.Create(
                                    loggingContext,
                                    context: Context,
                                    cacheInitializer: possibleCacheInitializer.Result,
                                    configuration: Configuration,
                                    fileContentTable: FileContentTable,
                                    pipGraph: dynamicGraph,
                                    journalState: journalState,
                                    mountPathExpander: mountsTable.MountPathExpander,
                                    directoryMembershipFingerprinterRules: new DirectoryMembershipFingerprinterRuleSet(Configuration, Context.StringTable),
                                    performanceCollector: m_collector,
                                    directoryTranslator: m_directoryTranslator,
                                    maxDegreeOfParallelism: Configuration.FrontEnd.MaxFrontEndConcurrency(),
                                    tempCleaner: m_tempCleaner,
                                    buildEngineFingerprint: graphFingerprint?.ExactFingerprint.BuildEngineHash.ToString(),
                                    pipSpecificPropertiesConfig: m_pipSpecificPropertiesConfig,
                                    detoursListener: TestHooks?.DetoursListener);

                                if (dynamicEngineSchedule == null)
                                {
                                    return false;
                                }

                                dynamicEngineSchedule.Scheduler.SetProcessStartTime(m_processStartTimeUtc);

                                // DYNAMIC-GRAPH: Start before PopulateGraph so admitted pips can execute
                                // while frontends continue constructing and publishing the remaining graph.
                                if (phase.HasFlag(EnginePhases.Execute) &&
                                    !dynamicEngineSchedule.StartScheduler(
                                        loggingContext,
                                        m_initialCommandLineConfiguration,
                                        Configuration,
                                        m_enginePerformanceInfo))
                                {
                                    return false;
                                }

                                return true;
                            };
                        }

                        if (!ConstructAndEvaluateGraph(
                            loggingContext,
                            frontEndEngineAbstraction,
                            cacheInitializationTask,
                            mountsTable,
                            evaluationFilter,
                            reuseResult,
                            m_pipSpecificPropertiesConfig,
                            onPipGraphBuilderCreated,
                            out newlyEvaluatedGraph))
                        {
                            dynamicEngineSchedule?.Dispose();
                            Contract.Assume(loggingContext.ErrorWasLogged, "An error should have been logged during DScript graph construction.");
                            return ConstructScheduleResult.Failure;
                        }

                        if (!ValidateSharedOpaqueDirectoriesRequireSandboxing(loggingContext, newlyEvaluatedGraph.PipTable))
                        {
                            dynamicEngineSchedule?.Dispose();
                            return ConstructScheduleResult.Failure;
                        }

                        m_enginePerformanceInfo.GraphConstructionDurationMs = sw.ElapsedMilliseconds;

                        if (Configuration.Engine.LogStatistics)
                        {
                            BuildXL.Tracing.Logger.Log.Statistic(
                                loggingContext,
                                new BuildXL.Tracing.Statistic
                                {
                                    Name = "GraphConstruction.DurationMs",
                                    Value = m_enginePerformanceInfo.GraphConstructionDurationMs
                                });
                        }

                        if (!phase.HasFlag(EnginePhases.Schedule))
                        {
                            return reusedGraph ? ConstructScheduleResult.ReusedExistingGraph : ConstructScheduleResult.ConstructedNewGraph;
                        }

                        Contract.Assert(newlyEvaluatedGraph != null);

                        if (Configuration.Engine.UnsafeEnableDynamicGraph)
                        {
                            // DYNAMIC-GRAPH: The builder callback must have created the sole dynamic schedule.
                            Contract.Assert(dynamicEngineSchedule != null);
                            dynamicEngineSchedule.SetFinalizedPipGraph(newlyEvaluatedGraph);
                            engineSchedule = dynamicEngineSchedule;
                        }
                        else
                        {
                            // TODO: Shouldn't need to force the cache until the execution phase; this can be fixed when BuildXLScheduler is constructed only in the Execute phase.
                            Possible<CacheInitializer> possibleCacheInitializer = cacheInitializationTask.GetAwaiter().GetResult();
                            if (!possibleCacheInitializer.Succeeded)
                            {
                                // StorageCacheStartupError has been logged by CacheInitializer
                                Logger.Log.ErrorCacheInitializationForEngineScheduleConstruction(loggingContext, possibleCacheInitializer.Failure.Describe());
                                return ConstructScheduleResult.Failure;
                            }

                            CacheInitializer cacheInitializerForGraphConstruction = possibleCacheInitializer.Result;
                            engineSchedule = EngineSchedule.Create(
                                loggingContext,
                                context: Context,
                                cacheInitializer: cacheInitializerForGraphConstruction,
                                configuration: Configuration,
                                fileContentTable: FileContentTable,
                                pipGraph: newlyEvaluatedGraph,
                                journalState: journalState,
                                mountPathExpander: mountsTable.MountPathExpander,
                                directoryMembershipFingerprinterRules: new DirectoryMembershipFingerprinterRuleSet(Configuration, Context.StringTable),
                                performanceCollector: m_collector,
                                directoryTranslator: m_directoryTranslator,
                                maxDegreeOfParallelism: Configuration.FrontEnd.MaxFrontEndConcurrency(),
                                tempCleaner: m_tempCleaner,
                                buildEngineFingerprint: graphFingerprint?.ExactFingerprint.BuildEngineHash.ToString(),
                                pipSpecificPropertiesConfig: m_pipSpecificPropertiesConfig,
                                detoursListener: TestHooks?.DetoursListener);
                        }

                        if (engineSchedule == null)
                        {
                            Contract.Assert(loggingContext.ErrorWasLogged, "An error should have been logged during graph scheduling.");
                            return ConstructScheduleResult.Failure;
                        }

                        // Dispose engine state if and only if a new engine schedule is constructed from scratch.
                        engineState?.Dispose();

                        Contract.Assert(
                            !EngineState.IsUsable(engineState),
                            "Previous engine state must be unusable if a new engine schedule is constructed from scratch.");

                        var envVarsImpactingBuild = frontEndEngineAbstraction
                            .ComputeEnvironmentVariablesImpactingBuild()
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Value);
                        var mountsImpactingBuild = frontEndEngineAbstraction.ComputeEffectiveMounts();
                        var availableEnvVars = frontEndEngineAbstraction.GetAllEnvironmentVariables();

                        // Disable caching graph in the unit tests which do not set the app deployment.
                        // Disable caching graph when InputTracker is disabled.
                        if ((TestHooks == null || TestHooks.AppDeployment != null) && inputTrackerForGraphConstruction.IsEnabled)
                        {
                            // DYNAMIC-GRAPH: Graph caching is rejected for dynamic mode, so this remains a production-only path.
                            Contract.Assert(engineSchedule is EngineSchedule, "Dynamic graph mode disables graph caching.");
                            m_graphCacheContentCachePut = CacheEngineScheduleStateAsync(
                                loggingContext,
                                graphFingerprint,
                                (EngineSchedule)engineSchedule,
                                inputTrackerForGraphConstruction,
                                envVarsImpactingBuild,
                                mountsImpactingBuild,
                                availableEnvVars,
                                mountsTable.MountsByName);
                        }

                        if (IsDistributedOrchestrator)
                        {
                            // In a distributed build, we must synchronously wait for the graph to be placed in the content cache.
                            if (!m_graphCacheContentCachePut.GetAwaiter().GetResult())
                            {
                                Logger.Log.ErrorUnableToCacheGraphDistributedBuild(loggingContext);
                                return ConstructScheduleResult.Failure;
                            }
                        }
                    }
                }

                Contract.Assert(engineSchedule != null);

                // When constructing the graph above, we exit early if the schedule phase is not requested. But if we
                // didn't have to construct the engineSchedue, we wouldn't have early returned and still may not
                // have the schedule phase.
                if (!phase.HasFlag(EnginePhases.Schedule))
                {
                    return reusedGraph ? ConstructScheduleResult.ReusedExistingGraph : ConstructScheduleResult.ConstructedNewGraph;
                }

                // If the graph cache is a hit and engineState is not null and disposed, use the previous state to speed the scheduling process.
                SchedulerState previousSchedulerState = EngineState.IsUsable(engineState) ? engineState.SchedulerState : null;

                // Bail out if the build was canceled during graph construction
                if (engineSchedule.Scheduler.IsTerminating)
                {
                    return ConstructScheduleResult.Failure;
                }

                if (TestHooks != null)
                {
                    TestHooks.TempCleanerTempDirectory = m_tempCleaner.TempDirectory;
                }

                // Now that graph is constructed and saved, workers can be attached
                if (IsDistributedOrchestrator && phase.HasFlag(EnginePhases.Execute))
                {
                    // DYNAMIC-GRAPH: Distribution is rejected for dynamic mode, so this remains a production-only path.
                    Contract.Assert(engineSchedule is EngineSchedule, "Distribution is not supported in dynamic graph mode.");
                    m_orchestratorService.EnableDistribution((EngineSchedule)engineSchedule);
                }

                if (!engineSchedule.PrepareForBuild(
                        loggingContext,
                        m_initialCommandLineConfiguration,
                        Configuration,
                        previousSchedulerState,
                        ref rootFilter,
                        GetNonScrubbablePaths(),
                        m_enginePerformanceInfo,
                        skipScrubbingOnCleanMachine))
                {
                    MakeScheduleInfoAvailableToViewer(engineSchedule);
                    Contract.Assume(loggingContext.ErrorWasLogged, "An error should have been logged during graph scheduling.");
                    return ConstructScheduleResult.Failure;
                }
            }
            finally
            {
                if (phase.HasFlag(EnginePhases.Schedule))
                {
                    EndPhase(EnginePhases.Schedule);
                }
            }

            MakeScheduleInfoAvailableToViewer(engineSchedule);

            // DYNAMIC-GRAPH: EngineTestHooksData exposes only the concrete production Scheduler.
            if (TestHooks?.Scheduler != null && engineSchedule is EngineSchedule regularEngineSchedule)
            {
                TestHooks.Scheduler.Value = regularEngineSchedule.Scheduler;
            }

            // Need to thread through the process start time checking it from the currently running process is not
            // valid for server mode builds.
            engineSchedule.Scheduler.SetProcessStartTime(m_processStartTimeUtc);

            // We are done scheduling. Log configuration statistics used for scheduling.
            Logger.Log.ScheduleConstructedWithConfiguration(loggingContext, Configuration.GetStatistics().ResolverKinds);

            return reusedGraph ? ConstructScheduleResult.ReusedExistingGraph : ConstructScheduleResult.ConstructedNewGraph;
        }

        private bool ValidateSharedOpaqueDirectoriesRequireSandboxing(LoggingContext loggingContext, IPipTable pipTable)
        {
            if (Configuration.Sandbox.UnsafeSandboxConfiguration.SandboxKind == SandboxKind.None)
            {
                var producer = pipTable.Keys
                    .Where(pipId => pipTable.GetPipType(pipId) == PipType.SealDirectory)
                    .Select(pipId => pipTable.HydratePip(pipId, PipQueryContext.PipGraphPostValidation))
                    .OfType<SealDirectory>()
                    .FirstOrDefault(sealDirectory => sealDirectory.Directory.IsSharedOpaque);
                if (producer != null)
                {
                    var provenance = producer.Provenance?.Token;
                    Logger.Log.SharedOpaqueDirectoriesRequireSandboxing(
                        loggingContext,
                        producer.FormattedSemiStableHash,
                        producer.GetDescription(Context),
                        producer.Directory.Path.ToString(Context.PathTable),
                        provenance?.Path.ToString(Context.PathTable) ?? "<unknown>",
                        provenance?.Line ?? 0,
                        provenance?.Position ?? 0);
                    return false;
                }
            }

            return true;
        }

        private IReadOnlyList<string> GetNonScrubbablePaths()
        {
            return EngineSchedule.GetNonScrubbablePaths(Context.PathTable, Configuration, FrontEndController.GetNonScrubbablePaths(), m_tempCleaner);
        }

        private void LogFrontEndStats(LoggingContext loggingContext)
        {
            if (Configuration.FrontEnd.LogStatistics)
            {
                Logger.Log.FrontEndStatsBanner(loggingContext);

                var scriptStats = FrontEndController.LogStatistics(Configuration.FrontEnd.ShowSlowestElementsStatistics, Configuration.FrontEnd.ShowLargestFilesStatistics);

                m_enginePerformanceInfo.FrontEndIOWeight = scriptStats.IOWeight;
            }
        }

        private void MakeScheduleInfoAvailableToViewer(IEngineSchedule engineSchedule)
        {
            m_buildViewModel.SetSchedulerDetails(engineSchedule.Scheduler.RetrieveExecutingProcessPips);
        }

        private void WarnForVirusScan(LoggingContext loggingContext, ILayoutConfiguration layout)
        {
            DefenderChecker checker = DefenderChecker.Create();

            foreach (var path in new HashSet<AbsolutePath>(new[]
            {
                layout.CacheDirectory,
                layout.ObjectDirectory,
                layout.OutputDirectory,
                layout.SourceDirectory,
                layout.PrimaryConfigFile.GetParent(Context.PathTable),
            }))
            {
                string providedPath = path.ToString(Context.PathTable);

                // Translate to the original paths for the defender check
                string originalPath = m_translator != null ? m_translator.Translate(providedPath) : providedPath;

                if (checker.CheckStateForPath(originalPath) == MonitoringState.Enabled)
                {
                    Logger.Log.VirusScanEnabledForPath(loggingContext, providedPath);
                }
            }
        }

        #region Logging stats about the build

        private static void LogObjectPoolStats<T>(LoggingContext loggingContext, string poolName, ObjectPool<T> pool) where T : class
        {
            Logger.Log.ObjectPoolStats(
                loggingContext,
                poolName,
                pool.ObjectsInPool,
                pool.UseCount,
                pool.FactoryCalls,
                pool.OversizedObjectCount);
        }

        private static void LogObjectPoolStats<T>(LoggingContext loggingContext, string poolName, ArrayPool<T> pool)
        {
            Logger.Log.ObjectPoolStats(
                loggingContext,
                poolName,
                pool.ObjectsInPool,
                pool.UseCount,
                pool.FactoryCalls,
                pool.OversizedObjectCount);
        }

        private void LogStats(LoggingContext loggingContext, IEngineSchedule schedule, CacheInitializationTask cacheInitializationTask, ConstructScheduleResult constructScheduleResult)
        {
            if (!Configuration.Engine.LogStatistics)
            {
                return;
            }

            Logger.Log.StatsBanner(loggingContext);
            Logger.Log.GCStats(loggingContext, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));

            LogObjectPoolStats(loggingContext, "MemoryStream", Pools.MemoryStreamPool);
            LogObjectPoolStats(loggingContext, "StringBuilder", Pools.StringBuilderPool);
            LogObjectPoolStats(loggingContext, "List<string>", Pools.StringListPool);
            LogObjectPoolStats(loggingContext, "List<StringId>", Pools.StringIdListPool);
            LogObjectPoolStats(loggingContext, "List<FileArtifact>", Pools.FileArtifactListPool);
            LogObjectPoolStats(loggingContext, "List<FileArtifactWithAttributes>", Pools.FileArtifactWithAttributesListPool);
            LogObjectPoolStats(loggingContext, "List<DirectoryArtifact>", Pools.DirectoryArtifactListPool);
            LogObjectPoolStats(loggingContext, "List<AbsolutePath>", Pools.AbsolutePathListPool);
            LogObjectPoolStats(loggingContext, "List<PathAtom>", Pools.PathAtomListPool);
            LogObjectPoolStats(loggingContext, "List<IdentifierAtom>", Pools.IdentifierAtomListPool);
            LogObjectPoolStats(loggingContext, "HashSet<PathAtom>", Pools.PathAtomSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<string>", Pools.StringSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<FileArtifact>", Pools.FileArtifactSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<FileArtifactWithAttributes>", Pools.FileArtifactWithAttributesSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<DirectoryArtifact>", Pools.DirectoryArtifactSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<AbsolutePath>", Pools.AbsolutePathSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<HierarchicalNameId>", Pools.HierarchicalNameIdSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<RelativePath>", Pools.RelativePathSetPool);
            LogObjectPoolStats(loggingContext, "HashSet<(AbsolutePath, string)>", Pools.DirectoryMemberEntrySetPool);
            LogObjectPoolStats(loggingContext, "HashSet<StringId>", Pools.StringIdSetPool);
            LogObjectPoolStats(loggingContext, "char[]", Pools.CharArrayPool);
            LogObjectPoolStats(loggingContext, "byte[]", Pools.ByteArrayPool);
            if (schedule != null
                && constructScheduleResult != ConstructScheduleResult.Failure
                && constructScheduleResult != ConstructScheduleResult.None)
            {
                m_enginePerformanceInfo.SchedulerPerformanceInfo = schedule.LogStats(loggingContext, m_buildViewModel.BuildSummary);
            }

            foreach (var type in BuildXLWriterStats.Types.OrderByDescending(type => BuildXLWriterStats.GetBytes(type)))
            {
                var name = BuildXLWriterStats.GetName(type);
                var entries = BuildXLWriterStats.GetCount(type);
                var totalBytes = BuildXLWriterStats.GetBytes(type);
                Logger.Log.PipWriterStats(loggingContext, name, entries, totalBytes, entries == 0 ? 0 : (int)(totalBytes / entries));
            }

            PathTable pathTable = Context.PathTable;
            SymbolTable symbolTable = Context.SymbolTable;
            StringTable stringTable = Context.StringTable;
            TokenTextTable tokenTextTable = Context.TokenTextTable;

            Logger.Log.InterningStats(loggingContext, "PathTable", pathTable.Count, pathTable.SizeInBytes);
            Logger.Log.InterningStats(loggingContext, "SymbolTable", symbolTable.Count, symbolTable.SizeInBytes);
            Logger.Log.InterningStats(loggingContext, "StringTable", stringTable.Count, stringTable.SizeInBytes);
            Logger.Log.InterningStats(loggingContext, "TokenTextTable", tokenTextTable.Count, tokenTextTable.SizeInBytes);
            Logger.Log.ObjectCacheStats(loggingContext, "PathTable Expansion Cache", pathTable.CacheHits, pathTable.CacheMisses);
            Logger.Log.ObjectCacheStats(loggingContext, "SymbolTable Expansion Cache", symbolTable.CacheHits, symbolTable.CacheMisses);
            Logger.Log.ObjectCacheStats(loggingContext, "StringTable Expansion Cache", stringTable.CacheHits, stringTable.CacheMisses);
            Logger.Log.ObjectCacheStats(loggingContext, "TokenTextTable Expansion Cache", tokenTextTable.CacheHits, tokenTextTable.CacheMisses);

            Dictionary<string, long> tableSizeStats = new Dictionary<string, long>()
            {
                {"PathTableBytes", pathTable.SizeInBytes },
                {"SymbolTableBytes", symbolTable.SizeInBytes },
                {"StringTableBytes", stringTable.SizeInBytes },
                {"StringTableCount", stringTable.Count },
                {"StringTableLargeStringBytes", stringTable.LargeStringSize },
                {"StringTableLargeStringCount", stringTable.LargeStringCount },
                {"StringTableOverflowBufferStringCount", stringTable.OverflowedStringCount },
                {"TokenTextTableBytes", tokenTextTable.SizeInBytes },
            };

            BuildXL.Tracing.Logger.Log.BulkStatistic(loggingContext, tableSizeStats);

            // ReSharper disable once ReturnValueOfPureMethodIsNotUsed
            cacheInitializationTask?.GetAwaiter().GetResult().Then(
                cacheInitializer =>
                {
                    cacheInitializer.LogStats(loggingContext);
                    return Unit.Void;
                });
        }

        #endregion

        #region Graph Caching

        /// <summary>
        /// Determines whether the GraphCaching feature is allowed
        /// </summary>
        private bool IsGraphCacheConsumptionAllowed()
        {
            return
                Configuration.Cache.CacheGraph &&

                // If running a distributed build, coordinator node is responding for constructing and caching graph
                Configuration.Distribution.BuildRole != DistributedBuildRoles.Worker;
        }

        /// <summary>
        /// Determines whether the build has an explicitly specified graph to load
        /// </summary>
        private static bool HasExplicitlyLoadedGraph(ICacheConfiguration config)
        {
            Contract.Requires(config != null);

            return !string.IsNullOrEmpty(config.CachedGraphIdToLoad) ||
                   config.CachedGraphPathToLoad.IsValid;
        }

        /// <summary>
        /// Synchronously saves the schedule state to disk and returns a task that optionally puts it in the cache for use in a future run
        /// </summary>
        /// <remarks>
        /// Serializing the graph state to disk is synchronous since some of the serialization tasks are not thread-safe.
        /// TODO: a future optimization is to update serialization to be thread-safe and not block on it
        /// </remarks>
        private async Task<bool> CacheEngineScheduleStateAsync(
            LoggingContext loggingContext,
            GraphFingerprint graphFingerprint,
            EngineSchedule engineSchedule,
            InputTracker inputTracker,
            IReadOnlyDictionary<string, string> envVarsImpactingBuild,
            IReadOnlyDictionary<string, IMount> mountsImpactingBuild,
            IReadOnlyDictionary<string, string> availableEnvVars,
            IReadOnlyDictionary<string, IMount> availableMounts)
        {
            Contract.Requires(engineSchedule != null);
            Contract.Requires(inputTracker != null);

            GraphCacheSaveStatistics saveStats = default(GraphCacheSaveStatistics);
            using (var tb = TimedBlock<EmptyStruct, GraphCacheSaveStatistics>.Start(
                loggingContext,
                Statistics.GraphCacheSave,
                (context, emptyStruct) => Logger.Log.SerializingPipGraphStart(context),
                default(EmptyStruct),
                Logger.Log.SerializingPipGraphComplete,
                () => saveStats))
            {
                EngineSerializer serializer;

                try
                {
                    Stopwatch sw = Stopwatch.StartNew();

                    // Usually, we can use the graph fingerprint to create a correlation id that is going to be used to associate
                    // all related file that we are going to store; however, as part of some tests, no such graph fingerprint is available,
                    // and then we just create a unique id.
                    FileEnvelopeId correlationId = graphFingerprint == null
                        ? FileEnvelopeId.Create()
                        : new FileEnvelopeId(graphFingerprint.ExactFingerprint.OverallFingerprint.ToString());
                    serializer = CreateEngineSerializer(loggingContext, correlationId);

                    // Delete the PreviousInputs file before serializing anything because the files will not be in
                    // a usable state during serialization
                    FileUtilities.DeleteFile(serializer.PreviousInputsFinalized, tempDirectoryCleaner: m_tempCleaner);

                    // Task to save the previous inputs file to a temporary location while the graph is being serialized
                    //
                    // Adding the previous inputs file to the the list of file to serialize also means that the previous inputs file
                    // will be stored in the content cache as part of saving engine schedule to the content cache.
                    // The previous inputs file has to be stored to the content cache for the graph cache hit reason.
                    // Suppose that the previous input files was not stored to the content cache. Suppose further that
                    // BuildXL has a graph cache hit from the content cache (not from the engine cache), but since the previous inputs file
                    // is not stored to the content cache, the file is not materialized on disk. In the next build, BuildXL is unable
                    // to perform fast graph reuse check through the engine cache because that check relies on the previous inputs file.
                    // Thus, in that next build, BuildXL has to use the slow N-chain graph caching algorithm.
                    Task<EngineSerializer.SerializationResult> previousInputsTask = null;
                    if (!inputTracker.HasUncapturedInputs)
                    {
                        previousInputsTask = serializer.SerializeToFileAsync(
                            GraphCacheFile.PreviousInputs,
                            writer => inputTracker.WriteToFile(
                                writer,
                                Context.PathTable,
                                envVarsImpactingBuild,
                                mountsImpactingBuild,
                                serializer.PreviousInputsJournalCheckpoint),
                            overrideName: EngineSerializer.PreviousInputsIntermediateFile);
                    }

                    // We do not want to concurrently execute the serialization tasks and pips because pips can add new stuff to the PathTable, SymbolTable, and StringTable.
                    var success = engineSchedule.SaveToDiskAsync(
                        serializer,
                        Context,
                        Configuration.Engine.DirectedGraphMode).GetAwaiter().GetResult();
                    saveStats.SerializationMilliseconds = (int)sw.ElapsedMilliseconds;

                    // BuildXL should proceed immediately after we are done with saving files to disk. The rest can asynchronously happen with pip execution.
                    await Task.Yield();
                    m_executionLogGraphCopy = TryCreateHardlinksToScheduleFilesInSessionFolder(loggingContext, serializer);

                    // After await just above, the remainder is already scheduled in a thread pool so we do not need to wrap the statements below under a task.
                    if (success)
                    {
                        Context.EngineCounters.AddToCounter(EngineCounter.BytesSavedDueToCompression, serializer.BytesSavedDueToCompression);

                        // Workers need the graph in the content cache even when the orchestrator disables graph reuse.
                        if (Configuration.Cache.CacheGraph || IsDistributedOrchestrator)
                        {
                            AsyncOut<PipGraphCacheDescriptor> cachedGraphDescriptor = new AsyncOut<PipGraphCacheDescriptor>();
                            AsyncOut<ContentFingerprint> identifierFingerprint = new AsyncOut<ContentFingerprint>();
                            success &= await engineSchedule.TrySaveToCacheAsync(
                                serializer,
                                inputTracker,
                                tb.LoggingContext,
                                m_rootTranslator,
                                envVarsImpactingBuild,
                                mountsImpactingBuild,
                                availableEnvVars,
                                availableMounts,
                                cachedGraphDescriptor,
                                identifierFingerprint);

                            if (success)
                            {
                                Logger.Log.PipGraphIdentfier(tb.LoggingContext, identifierFingerprint.Value.ToString());
                            }

                            if (success && Configuration.Distribution.BuildRole.IsOrchestrator())
                            {
                                m_orchestratorService.CachedGraphDescriptor = cachedGraphDescriptor.Value;
                            }
                        }

                        // Move the previous inputs file to its final location if graph serialization was successful.
                        // previousInputsTask is null when the write was intentionally skipped (see above).
                        if (previousInputsTask != null && (await previousInputsTask).Success)
                        {
                            success &= serializer.FinalizePreviousInputsFile();
                            m_previousInputFilesCopy = TryCreateHardlinksToPreviousInputFilesInSessionFolder(loggingContext, serializer);
                        }
                    }

                    saveStats.SerializedFileSizeBytes = serializer.BytesSerialized;
                    saveStats.Success = success;
                }
                catch (BuildXLException ex)
                {
                    Logger.Log.FailedToSerializePipGraph(tb.LoggingContext, ex.LogEventMessage);
                    saveStats.Success = false;
                }

                return saveStats.Success;
            }
        }

        private async Task TryCreateHardlinksToScheduleFilesInSessionFolder(
            LoggingContext loggingContext,
            EngineSerializer serializer)
        {
            if (Configuration.Logging.LogExecution)
            {
                string logsDirectory = Configuration.Logging.LogsDirectory.ToString(Context.PathTable);

                // When logs are uploaded to Azure DevOps, put the graph files in a Graph folder next to the logs directory and upload
                // them now: they do not change for the rest of the build.
                string destinationFolder = LogsArtifact.Name != null
                    ? LogsArtifact.GetEarlyUploadFolder(logsDirectory, "Graph")
                    : Configuration.Logging.EngineCacheLogDirectory.ToString(Context.PathTable);

                Directory.CreateDirectory(destinationFolder);
                await EngineSchedule.DuplicateScheduleFiles(loggingContext, serializer, destinationFolder);

                if (LogsArtifact.Name != null)
                {
                    LogsArtifact.UploadEarly(destinationFolder, Directory.EnumerateFiles(destinationFolder), "Graph");
                }
            }
        }

        private async Task TryCreateHardlinksToPreviousInputFilesInSessionFolder(
            LoggingContext loggingContext,
            EngineSerializer serializer)
        {
            if (Configuration.Logging.LogExecution)
            {
                await EngineSchedule.DuplicatePreviousInputFiles(
                    loggingContext,
                    serializer,
                    Configuration.Logging.EngineCacheLogDirectory.ToString(Context.PathTable));
            }
        }

        private EngineSerializer CreateEngineSerializer(LoggingContext loggingContext, FileEnvelopeId? correlationId = null)
        {
            var location = Configuration.Cache.CachedGraphPathToLoad;
            if (!location.IsValid)
            {
                location = Configuration.Layout.EngineCacheDirectory;
            }

            return new EngineSerializer(loggingContext, location.ToString(Context.PathTable), correlationId, Configuration.Engine.CompressGraphFiles);
        }

        private InputTracker.MatchResult CheckIfAvailableInputsToGraphMatchPreviousRun(
            LoggingContext loggingContext,
            EngineSerializer serializer,
            GraphFingerprint graphFingerprint,
            IBuildParameters availableEnvironmentVariables,
            MountsTable mainConfigAvailableMounts,
            JournalState journalState,
            int maxDegreeOfParallelism)
        {
            return InputTracker.CheckIfAvailableInputsMatchPreviousRun(
                loggingContext,
                serializer,
                changeTrackingStatePath: serializer.PreviousInputsJournalCheckpoint,
                fileContentTable: FileContentTable,
                graphFingerprint: graphFingerprint,
                availableEnvironmentVariables: availableEnvironmentVariables,
                mainConfigAvailableMounts: mainConfigAvailableMounts,
                journalState: journalState,
                timeLimitForJournalScanning:
                    Configuration.Engine.ScanChangeJournalTimeLimitInSec < 0
                        ? (TimeSpan?)null
                        : TimeSpan.FromSeconds(Configuration.Engine.ScanChangeJournalTimeLimitInSec),
                maxDegreeOfParallelism: maxDegreeOfParallelism,
                configuration: Configuration,
                checkAllPossiblyChangedPaths: m_rememberAllChangedTrackedInputs);
        }

        #endregion
    }

    /// <summary>
    /// Class that represents the result of running the engine.
    /// </summary>
    public sealed class BuildXLEngineResult
    {
        /// <summary>
        /// Whether the engine is successfully ran.
        /// </summary>
        public readonly bool IsSuccess;

        /// <summary>
        /// Performance
        /// </summary>
        public readonly EnginePerformanceInfo EnginePerformanceInfo;

        /// <summary>
        /// The state that represents the engine context, carried between BuildXL builds if the BuildXL server is alive.
        /// </summary>
        public readonly EngineState EngineState;

        /// <summary>
        /// The state that represents the previous engine context. This state can refer to the same instancee as <see cref="EngineState"/>.
        /// </summary>
        public readonly EngineState PreviousEngineState;

        /// <summary>
        /// If true and <see cref="PreviousEngineState"/> is non-null, then <see cref="PreviousEngineState"/> should be disposed.
        /// </summary>
        private readonly bool m_shouldDisposePreviousEngineState;

        private BuildXLEngineResult(
            bool success,
            EngineState engineState,
            EngineState previousEngineState,
            EnginePerformanceInfo enginePerformanceInfo,
            bool shouldDisposePreviousEngineState)
        {
            IsSuccess = success;
            EngineState = engineState;
            PreviousEngineState = previousEngineState;
            EnginePerformanceInfo = enginePerformanceInfo;
            m_shouldDisposePreviousEngineState = shouldDisposePreviousEngineState;
        }

        /// <summary>
        /// Create a failed EngineResult with a given <see cref="EngineState" />
        /// </summary>
        /// <remarks>
        /// Although the previous engine state can be usable when failure occurrs, that engine state is simply thrown away.
        /// This avoids any complication when failure occurs after the previous engine state has been disposed, e.g., failure
        /// in saving file content table.
        /// </remarks>
        public static BuildXLEngineResult Failed(EngineState engineState)
        {
            return Create(false, null, previousState: engineState, newState: null, shouldDisposePreviousEngineState: true);
        }

        /// <summary>
        /// Create a succesful EngineResult when the engine didn't run. This is possible when distributed workers are early-released
        /// before completing the attachment process.
        /// </summary>
        /// <remarks>
        /// We don't preserve the engine state, considering that the engine didn't quite run, but this is unimportant in distributed workers anyway.
        /// </remarks>
        public static BuildXLEngineResult SuccessNotRun(EngineState engineState)
        {
            return Create(true, null, previousState: engineState, newState: null, shouldDisposePreviousEngineState: true);
        }

        /// <summary>
        /// Create a EngineResult with a given <see cref="EngineState" /> and success,
        /// </summary>
        public static BuildXLEngineResult Create(
            bool success,
            EnginePerformanceInfo perfInfo,
            EngineState previousState,
            EngineState newState,
            bool shouldDisposePreviousEngineState)
        {
            return new BuildXLEngineResult(success, newState, previousState, perfInfo, shouldDisposePreviousEngineState);
        }

        /// <summary>
        /// Disposes <see cref="PreviousEngineState"/> if requested, and verify that engine state has the correct transition.
        /// </summary>
        public void DisposePreviousEngineStateIfRequestedAndVerifyEngineStateTransition()
        {
            if (m_shouldDisposePreviousEngineState)
            {
                // This ensures that previous engine state becomes unusable.
                PreviousEngineState?.Dispose();
            }

            // Veerify that engine state has transitioned to a correct state.
            Contract.Assert(EngineState.CorrectEngineStateTransition(PreviousEngineState, EngineState, out var message), message);
        }
    }

    /// <summary>
    /// Performance info about the engine run
    /// </summary>
    public sealed class EnginePerformanceInfo
    {
        /// <nodoc/>
        public SchedulerPerformanceInfo SchedulerPerformanceInfo;

        /// <nodoc/>
        public long GraphConstructionDurationMs;

        /// <nodoc/>
        public long GraphCacheCheckDurationMs;

        /// <nodoc/>
        public bool GraphCacheCheckJournalEnabled;

        /// <nodoc/>
        public long GraphReloadDurationMs;

        /// <nodoc/>
        public long ScrubbingDurationMs;

        /// <nodoc/>
        public long SchedulerInitDurationMs;

        /// <nodoc/>
        public long ExecutePhaseDurationMs;

        /// <nodoc/>
        public long CacheInitializationDurationMs;

        /// <summary>
        /// Weight of IO time to CPU time during frontend evaluation
        /// </summary>
        public double FrontEndIOWeight;

        /// <nodoc/>
        public LimitingResourcePercentages LimitingResourcePercentages;
    }
}