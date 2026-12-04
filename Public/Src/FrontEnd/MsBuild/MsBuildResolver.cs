// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.FrontEnd.MsBuild.Serialization;
using BuildXL.FrontEnd.Script;
using BuildXL.FrontEnd.Script.Ambients.Map;
using BuildXL.FrontEnd.Script.Declarations;
using BuildXL.FrontEnd.Script.Evaluator;
using BuildXL.FrontEnd.Script.Values;
using BuildXL.FrontEnd.Sdk;
using BuildXL.FrontEnd.Sdk.Evaluation;
using BuildXL.FrontEnd.Sdk.Mutable;
using BuildXL.FrontEnd.Sdk.Workspaces;
using BuildXL.FrontEnd.Utilities;
using BuildXL.FrontEnd.Utilities.GenericProjectGraphResolver;
using BuildXL.FrontEnd.Workspaces.Core;
using BuildXL.Pips;
using BuildXL.Pips.Builders;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Instrumentation.Common;
using static BuildXL.Utilities.Core.FormattableStringEx;
using ProjectWithPredictions = BuildXL.FrontEnd.MsBuild.Serialization.ProjectWithPredictions<BuildXL.Utilities.Core.AbsolutePath>;

namespace BuildXL.FrontEnd.MsBuild
{
    /// <summary>
    /// Resolver for static graph MsBuild based builds.
    /// </summary>
    public class MsBuildResolver : IResolver
    {
        private readonly string m_frontEndName;
        private readonly FrontEndContext m_context;
        private readonly FrontEndHost m_host;

        private MsBuildWorkspaceResolver m_msBuildWorkspaceResolver;
        private IMsBuildResolverSettings m_msBuildResolverSettings;

        private ModuleDefinition ModuleDefinition => m_msBuildWorkspaceResolver.ComputedProjectGraph.Result.ModuleDefinition;

        private IReadOnlyCollection<ResolvedMsBuildExport> Exports => m_msBuildWorkspaceResolver.ComputedProjectGraph.Result.Exports;

        // A project instance is identified by its path and global properties. The same instance can be scheduled for different qualifiers, so we keep track of both.
        private readonly ConcurrentDictionary<(ProjectWithPredictions project, QualifierId qualifierId), ProcessOutputs> m_scheduledProcessOutputs = new();
        private readonly ConcurrentDictionary<(ModuleDefinition, QualifierId), Lazy<Task<bool>>> m_evaluatedModules = new();

        private readonly Script.Tracing.Logger m_logger = Script.Tracing.Logger.CreateLogger(preserveLogEvents: true);

        // The inputs added by the additional dependencies to each project instance. Lazy expressions are qualifier agnostic, so they are evaluated once,
        // with the scheduler of the first evaluation that needs them. The value is null if the evaluation failed.
        private Lazy<IReadOnlyDictionary<ProjectWithPredictions, IReadOnlyCollection<FileOrDirectoryArtifact>>> m_additionalInputs;

        /// <nodoc />
        public string Name { get; private set; }

        /// <nodoc/>
        public MsBuildResolver(
            FrontEndHost host,
            FrontEndContext context,
            string frontEndName)
        {
            Contract.Requires(!string.IsNullOrEmpty(frontEndName));

            m_frontEndName = frontEndName;
            m_context = context;
            m_host = host;
        }

        /// <inheritdoc/>
        public Task<bool> InitResolverAsync(IResolverSettings resolverSettings, object workspaceResolver)
        {
            Name = resolverSettings.Name;
            m_msBuildResolverSettings = resolverSettings as IMsBuildResolverSettings;
            Contract.Assert(
                m_msBuildResolverSettings != null,
                $"Wrong type for resolver settings, expected {nameof(IMsBuildResolverSettings)} but got {nameof(resolverSettings.GetType)}");

            m_msBuildWorkspaceResolver = workspaceResolver as MsBuildWorkspaceResolver;
            Contract.Assert(m_msBuildWorkspaceResolver != null, $"Wrong type for resolver, expected {nameof(MsBuildWorkspaceResolver)} but got {nameof(workspaceResolver.GetType)}");

            return !ValidateResolverSettings(m_msBuildResolverSettings) ? Task.FromResult(false) : Task.FromResult(true);
        }

        private bool ValidateResolverSettings(IMsBuildResolverSettings msBuildResolverSettings)
        {
            var pathToFile = msBuildResolverSettings.File.ToString(m_context.PathTable);

            if (!msBuildResolverSettings.Root.IsValid)
            {
                Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), "The root must be specified.");
                return false;
            }

            if (string.IsNullOrEmpty(msBuildResolverSettings.ModuleName))
            {
                Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), "The module name must not be empty.");
                return false;
            }

            if (!OperatingSystemHelper.IsWindowsOS && msBuildResolverSettings.MsBuildRuntime == "FullFramework")
            {
                Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), "The full framework version of MSBuild ('FullFramework') is not available on non-Windows operating systems. Use the .NET Core version instead by setting 'msBuildRuntime' to 'DotNetCore', or leave it unspecified (the .NET Core version is the default on non-Windows operating systems).");
                return false;
            }

            if (msBuildResolverSettings.Exports != null)
            {
                var symbolNames = new HashSet<FullSymbol>();
                // 'all' is the built-in export, and the generated exports spec declares 'qualifier'
                var reservedSymbols = new[] { MsBuildWorkspaceResolver.AllProjectsExportName, BuildXL.FrontEnd.Script.Constants.Names.CurrentQualifier }
                    .Select(name => FullSymbol.Create(m_context.SymbolTable, name))
                    .ToHashSet();

                foreach (var msBuildExport in msBuildResolverSettings.Exports)
                {
                    if (!msBuildExport.SymbolName.IsValid)
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), "Symbol name is undefined.");
                        return false;
                    }

                    var symbolName = msBuildExport.SymbolName.ToString(m_context.SymbolTable);

                    // Namespaces are not supported: the exports file declares each symbol as a top-level value, so it has to be a plain name
                    if (msBuildExport.SymbolName.GetParent(m_context.SymbolTable).IsValid)
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"Symbol name '{symbolName}' must be a plain name. Namespaces are not supported.");
                        return false;
                    }

                    // The export symbol cannot be one of the reserved ones
                    if (reservedSymbols.Contains(msBuildExport.SymbolName))
                    {
                        Tracing.Logger.Log.SpecifiedExportIsAReservedName(m_context.LoggingContext, Location.FromFile(pathToFile), symbolName);
                        return false;
                    }

                    if (!symbolNames.Add(msBuildExport.SymbolName))
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"Duplicate symbol name '{symbolName}'.");
                        return false;
                    }

                    if (msBuildExport.Content == null)
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"Content for MSBuild export '{symbolName}' must be defined.");
                        return false;
                    }

                    foreach (var selector in msBuildExport.Content)
                    {
                        if (!ValidateProjectSelector(selector, pathToFile, $"the content of MSBuild export '{symbolName}'"))
                        {
                            return false;
                        }
                    }
                }
            }

            if (msBuildResolverSettings.AdditionalDependencies != null)
            {
                foreach (var additionalDependency in msBuildResolverSettings.AdditionalDependencies)
                {
                    if (additionalDependency.Dependencies == null)
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), "Dependencies for an MSBuild additional dependency must be defined.");
                        return false;
                    }

                    if (additionalDependency.Dependents == null)
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), "Dependents for an MSBuild additional dependency must be defined.");
                        return false;
                    }

                    foreach (var lazyEvaluation in additionalDependency.Dependencies.Select(dependency => dependency?.GetValue()).OfType<ILazyEval>())
                    {
                        if (!MsBuildWorkspaceResolver.IsSingleExpression(m_context, msBuildResolverSettings.File, lazyEvaluation.Expression))
                        {
                            Tracing.Logger.Log.InvalidResolverSettings(
                                m_context.LoggingContext,
                                Location.FromFile(pathToFile),
                                $"The MSBuild additional dependency expression '{lazyEvaluation.Expression}' is not a single valid expression. Check for a trailing ';' or unbalanced parentheses.");
                            return false;
                        }
                    }

                    foreach (var dependent in additionalDependency.Dependents)
                    {
                        if (!ValidateProjectSelector(dependent, pathToFile, "the dependents of an MSBuild additional dependency"))
                        {
                            return false;
                        }
                    }
                }
            }

            // Global property keys for MSBuild are case insensitive, but unfortunately we don't have maps with explicit comparers in DScript. 
            // So we need to validate that there are no two property keys that differ only in casing.
            if (msBuildResolverSettings.GlobalProperties != null)
            {
                var globalKeys = msBuildResolverSettings.GlobalProperties.Keys;

                // Store all keys in a case insensitive dictionary. If any of them get collapsed, there are keys that only differ in case
                var caseInsensitiveKeys = new HashSet<string>(globalKeys, StringComparer.OrdinalIgnoreCase);
                if (caseInsensitiveKeys.Count == globalKeys.Count())
                {
                    return true;
                }

                // So there are some keys that only differ in case. Each case insensitive key that is not in the original set of keys is problematic
                var problematicKeys = globalKeys.Except(caseInsensitiveKeys);

                Tracing.Logger.Log.InvalidResolverSettings(
                    m_context.LoggingContext,
                    Location.FromFile(pathToFile), 
                    $"Global property key(s) '{string.Join(", ", problematicKeys)}' specified multiple times with casing differences only. MSBuild global property keys are case insensitive.");

                return false;
            }

            return true;
        }

        private bool ValidateProjectSelector(DiscriminatingUnion<string, IMsBuildProjectSimpleSelector, IMsBuildProjectRegexSelector> selector, string pathToFile, string usage)
        {
            switch (selector.GetValue())
            {
                case string projectName:
                {
                    if (string.IsNullOrEmpty(projectName))
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"A project name in {usage} is empty.");
                        return false;
                    }

                    break;
                }
                case IMsBuildProjectSimpleSelector simpleSelector:
                {
                    if (string.IsNullOrEmpty(simpleSelector.ProjectName))
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"A project selector in {usage} must specify 'projectName'.");
                        return false;
                    }

                    if (simpleSelector.Targets == null)
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"The project selector for '{simpleSelector.ProjectName}' in {usage} must specify 'targets'.");
                        return false;
                    }

                    foreach (var target in simpleSelector.Targets)
                    {
                        if (string.IsNullOrEmpty(target))
                        {
                            Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"The project selector for '{simpleSelector.ProjectName}' in {usage} has an empty target name.");
                            return false;
                        }
                    }

                    break;
                }
                case IMsBuildProjectRegexSelector regexSelector:
                {
                    if (string.IsNullOrEmpty(regexSelector.ProjectNameRegex) && string.IsNullOrEmpty(regexSelector.ProjectPathRegex))
                    {
                        Tracing.Logger.Log.InvalidResolverSettings(m_context.LoggingContext, Location.FromFile(pathToFile), $"A regular expression project selector in {usage} must specify 'projectNameRegex' or 'projectPathRegex'.");
                        return false;
                    }

                    foreach (var pattern in new[] { regexSelector.ProjectNameRegex, regexSelector.ProjectPathRegex, regexSelector.TargetRegex }.Where(pattern => !string.IsNullOrEmpty(pattern)))
                    {
                        if (!MsBuildProjectSelector.TryValidateRegex(pattern, out var failure))
                        {
                            Tracing.Logger.Log.InvalidRegexInProjectSelector(m_context.LoggingContext, Location.FromFile(pathToFile), pattern, failure);
                            return false;
                        }
                    }

                    break;
                }
            }

            return true;
        }

        /// <inheritdoc/>
        public void LogStatistics()
        {
        }

        /// <inheritdoc/>
        public async Task<bool?> TryConvertModuleToEvaluationAsync(IModuleRegistry moduleRegistry, ParsedModule module, IWorkspace workspace)
        {
            // This resolver owns only one module.
            if (!module.Definition.Equals(ModuleDefinition))
            {
                return null;
            }

            var package = CreatePackage(module.Definition);

            // The exports file is the only spec with registered values: for each exported symbol, an evaluation callback collects the outputs of the project instances that are part of it.
            // Project files do not expose any value on their own.
            var exportsFile = m_msBuildWorkspaceResolver.ExportsFile;
            var exportsFileModule = ModuleLiteral.CreateFileModule(
                exportsFile,
                moduleRegistry,
                package,
                module.Specs[exportsFile].LineMap);

            // The position of each symbol is a contract with the generated ast in the workspace resolver: each symbol is declared at (n, n+1), with n starting in 1 for the first symbol
            int pos = 1;
            foreach (var export in Exports)
            {
                FrontEndUtilities.AddEvaluationCallbackToFileModule(
                    exportsFileModule,
                    (context, moduleLiteral, evaluationStackFrame) => CollectProjectOutputsAsync(export, context, moduleLiteral),
                    export.FullSymbol,
                    pos);

                pos += 2;
            }

            var moduleInfo = new UninstantiatedModuleInfo(
                // We can register an empty one since we have the module populated properly
                new SourceFile(
                    exportsFile,
                    new Declaration[]
                    {
                    }),
                exportsFileModule,
                m_context.QualifierTable.EmptyQualifierSpaceId);

            moduleRegistry.AddUninstantiatedModuleInfo(moduleInfo);

            // The lazy expressions of the additional dependencies are regular DScript, so the normal AST conversion applies
            var lazyEvaluationsFile = m_msBuildWorkspaceResolver.LazyEvaluationsFile;
            if (lazyEvaluationsFile.IsValid)
            {
                var conversionResult = await FrontEndUtilities.RunAstConversionAsync(m_host, m_context, m_logger, new BuildXL.FrontEnd.Core.FrontEndStatistics(), package, lazyEvaluationsFile);
                if (!conversionResult.Success)
                {
                    // The conversion has logged the errors
                    return false;
                }

                moduleRegistry.AddUninstantiatedModuleInfo(new UninstantiatedModuleInfo(
                    conversionResult.SourceFile,
                    conversionResult.Module,
                    conversionResult.QualifierSpaceId.IsValid ? conversionResult.QualifierSpaceId : m_context.QualifierTable.EmptyQualifierSpaceId));
            }

            return true;
        }

        private async Task<EvaluationResult> CollectProjectOutputsAsync(ResolvedMsBuildExport export, Context context, ModuleLiteral moduleLiteral)
        {
            // Exported values are not qualifier dependent: they expose the project instances of all the qualifiers requested for the build. So make sure all of them are scheduled
            // before collecting their outputs. These are the very same qualifiers that top-level evaluation schedules (and scheduling is deduplicated per qualifier), which means
            // that referencing an export never schedules anything that the build wouldn't schedule anyway.
            // TODO: we don't really need to evaluate all the specs in the module, we could evaluate a partial graph here.
            var evaluationResults = await Task.WhenAll(m_host.QualifiersToEvaluate.Select(qualifierId => EvaluateAllFilesAsync(ModuleDefinition, qualifierId, context.EvaluationScheduler)));
            if (!evaluationResults.All(success => success))
            {
                return EvaluationResult.Error;
            }

            return CollectProjectOutputs(export, context, moduleLiteral);
        }

        /// <summary>
        /// Builds a Map&lt;Path, MsBuildProjectInstance[]&gt;, from project file path to the scheduled instances of that project that are part of the export
        /// </summary>
        /// <remarks>
        /// CODESYNC: Public\Sdk\Public\Prelude\Prelude.Configuration.Resolvers.dsc (MsBuildProjectInstance)
        /// The order of the result is deterministic since the pips that consume it (e.g. the ones that upload outputs to a drop) may include it in their fingerprint.
        /// </remarks>
        private EvaluationResult CollectProjectOutputs(ResolvedMsBuildExport export, Context context, ModuleLiteral moduleLiteral)
        {
            var exportsFile = m_msBuildWorkspaceResolver.ExportsFile;
            var stringTable = m_context.StringTable;

            // Get the AmbientTransformerBase instance to create TransformerExecuteResult object literals
            var moduleRegistry = (ModuleRegistry)context.ModuleRegistry;
            var ambientTransformer = moduleRegistry.PredefinedTypes.AmbientTransformer;

            // The same project instance can be part of the export for each of the requested qualifiers
            var scheduledInstances = new List<(string name, string path, string qualifier, string globalProperties, ProjectWithPredictions project, QualifierId qualifierId, ProcessOutputs outputs)>();
            foreach (var project in export.ExportedProjects)
            {
                var isScheduled = false;
                foreach (var qualifierId in m_host.QualifiersToEvaluate)
                {
                    if (!m_scheduledProcessOutputs.TryGetValue((project, qualifierId), out var processOutputs))
                    {
                        continue;
                    }

                    isScheduled = true;
                    scheduledInstances.Add((
                        MsBuildResolverUtils.GetProjectName(project.FullPath, m_context.PathTable),
                        project.FullPath.ToString(m_context.PathTable, PathFormat.Script),
                        ToCanonicalString(MsBuildResolverUtils.CreateQualifierAsGlobalProperties(qualifierId, m_context)),
                        ToCanonicalString(GetVisibleGlobalProperties(project)),
                        project,
                        qualifierId,
                        processOutputs));
                }

                if (!isScheduled)
                {
                    // The project is part of the export, but no pip was scheduled for it for any of the requested qualifiers
                    Tracing.Logger.Log.RequestedExportIsNotPresent(
                        m_context.LoggingContext,
                        m_msBuildResolverSettings.Location(m_context.PathTable),
                        export.FullSymbol.ToString(m_context.SymbolTable),
                        project.FullPath.ToString(m_context.PathTable));
                }
            }

            // Pips are scheduled concurrently. Sort the instances so the result does not depend on the order in which that happened
            var sortedInstances = scheduledInstances
                .OrderBy(instance => instance.path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(instance => instance.path, StringComparer.Ordinal)
                .ThenBy(instance => instance.qualifier, StringComparer.Ordinal)
                .ThenBy(instance => instance.globalProperties, StringComparer.Ordinal);

            // Keyed by the path of the project file, which, unlike the project name, identifies a single project
            var instancesPerPath = OrderedMap.Empty;
            foreach (var instancesOfSameProject in sortedInstances.GroupBy(instance => instance.project.FullPath))
            {
                var projectInstances = instancesOfSameProject.Select(instance =>
                {
                    var outputs = ambientTransformer.CreateExecuteResult(context, moduleLiteral, instance.outputs, exportsFile);
                    var targets = instance.project.PredictedTargetsToExecute.Targets.Select(target => new EvaluationResult(target)).ToArray();

                    return new EvaluationResult(ObjectLiteral.Create(
                        new List<Binding>
                        {
                            new Binding(StringId.Create(stringTable, "name"), new EvaluationResult(instance.name), location: default),
                            new Binding(StringId.Create(stringTable, "path"), new EvaluationResult(instance.project.FullPath), location: default),
                            new Binding(StringId.Create(stringTable, "requestedQualifier"), ToStringMap(MsBuildResolverUtils.CreateQualifierAsGlobalProperties(instance.qualifierId, m_context)), location: default),
                            new Binding(StringId.Create(stringTable, "globalProperties"), ToStringMap(GetVisibleGlobalProperties(instance.project)), location: default),
                            new Binding(StringId.Create(stringTable, "targets"), new EvaluationResult(new EvaluatedArrayLiteral(targets, default, exportsFile)), location: default),
                            new Binding(StringId.Create(stringTable, "outputs"), new EvaluationResult(outputs), location: default),
                        },
                        default,
                        exportsFile));
                }).ToArray();

                instancesPerPath = instancesPerPath.Add(
                    EvaluationResult.Create(instancesOfSameProject.Key),
                    new EvaluationResult(new EvaluatedArrayLiteral(projectInstances, default, exportsFile)));
            }

            return new EvaluationResult(instancesPerPath);
        }

        /// <summary>
        /// The global properties of the project instance, without the one MSBuild adds to every project of a graph build
        /// </summary>
        private static IEnumerable<KeyValuePair<string, string>> GetVisibleGlobalProperties(ProjectWithPredictions project)
        {
            return project.GlobalProperties.Where(property => !property.Key.Equals(PipConstructor.s_isGraphBuildProperty, StringComparison.OrdinalIgnoreCase));
        }

        private static string ToCanonicalString(IEnumerable<KeyValuePair<string, string>> properties)
        {
            return string.Join(";", properties.OrderBy(property => property.Key, StringComparer.OrdinalIgnoreCase).Select(property => $"{property.Key}={property.Value}"));
        }

        private static EvaluationResult ToStringMap(IEnumerable<KeyValuePair<string, string>> properties)
        {
            // MSBuild property names are case insensitive
            var map = OrderedMap.EmptyCaseInsensitive;
            foreach (var property in properties.OrderBy(property => property.Key, StringComparer.OrdinalIgnoreCase))
            {
                map = map.Add(new EvaluationResult(property.Key), new EvaluationResult(property.Value));
            }

            return new EvaluationResult(map);
        }

        private Package CreatePackage(ModuleDefinition moduleDefinition)
        {
            var moduleDescriptor = moduleDefinition.Descriptor;

            var packageId = PackageId.Create(StringId.Create(m_context.StringTable, moduleDescriptor.Name));
            var packageDescriptor = new PackageDescriptor
            {
                Name = moduleDescriptor.Name,
                Main = moduleDefinition.MainFile,
                NameResolutionSemantics = NameResolutionSemantics.ImplicitProjectReferences,
                Publisher = null,
                Version = moduleDescriptor.Version,
                Projects = new List<AbsolutePath>(moduleDefinition.Specs),
                ScrubDirectories = new List<AbsolutePath>(moduleDefinition.ScrubDirectories)
            };

            return Package.Create(packageId, moduleDefinition.ModuleConfigFile, packageDescriptor, moduleId: moduleDescriptor.Id);
        }

        /// <inheritdoc/>
        public async Task<bool?> TryEvaluateModuleAsync(IEvaluationScheduler scheduler, ModuleDefinition iModule, QualifierId qualifierId)
        {
            if (!iModule.Equals(ModuleDefinition))
            {
                return null;
            }

            var module = (ModuleDefinition)iModule;
            return await EvaluateAllFilesAsync(module, qualifierId, scheduler);
        }

        /// <inheritdoc/>
        public void NotifyEvaluationFinished()
        {
            // Nothing to do.
        }

        private Task<bool> EvaluateAllFilesAsync(ModuleDefinition module, QualifierId qualifierId, IEvaluationScheduler scheduler)
        {
            // Dedupe per (module, qualifier) pair, i.e., only happens one at a time, and only happens once.
            return m_evaluatedModules.GetOrAdd(
                (module, qualifierId),
                new Lazy<Task<bool>>(() => EvaluateAllFilesNoDedupeAsync(module, qualifierId, scheduler), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        }

        private async Task<bool> EvaluateAllFilesNoDedupeAsync(ModuleDefinition module, QualifierId qualifierId, IEvaluationScheduler scheduler)
        {
            // TODO: consider revisiting this and keeping track of individually evaluated projects, so partial
            // evaluation is possible
            Contract.Assert(m_msBuildWorkspaceResolver.ComputedProjectGraph.Succeeded);

            IReadOnlySet<AbsolutePath> evaluationGoals = module.Specs;

            ProjectGraphResult result = m_msBuildWorkspaceResolver.ComputedProjectGraph.Result;

            GlobalProperties qualifier = MsBuildResolverUtils.CreateQualifierAsGlobalProperties(qualifierId, m_context);

            IReadOnlySet<ProjectWithPredictions> filteredBuildFiles = result.ProjectGraph.ProjectNodes
                .Where(project => evaluationGoals.Contains(project.FullPath))
                .Where(project => ProjectMatchesQualifier(project, qualifier))
                .ToReadOnlySet();

            var additionalInputs = LazyInitializer.EnsureInitialized(
                ref m_additionalInputs,
                () => new(() => EvaluateAdditionalDependencies(scheduler), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            if (additionalInputs == null)
            {
                // The error has been logged
                return false;
            }

            var pipConstructor = new PipConstructor(
                m_context, 
                m_host, 
                result.ModuleDefinition, 
                m_msBuildResolverSettings, 
                result.MsBuildLocation, 
                result.DotNetExeLocation, 
                m_frontEndName, 
                m_msBuildWorkspaceResolver.TrackedEnvironmentVariables, 
                m_msBuildWorkspaceResolver.UserDefinedPassthroughEnvironmentVariables,
                filteredBuildFiles,
                additionalInputs);

            var graphConstructor = new ProjectGraphToPipGraphConstructor<ProjectWithPredictions>(pipConstructor, m_host.Configuration.FrontEnd.MaxFrontEndConcurrency());
            var maybeScheduleResult = await graphConstructor.TrySchedulePipsForFilesAsync(filteredBuildFiles, qualifierId);

            if (maybeScheduleResult.Succeeded)
            {
                foreach (var kvp in maybeScheduleResult.Result.ScheduledProcessOutputs)
                {
                    m_scheduledProcessOutputs.TryAdd((kvp.Key, qualifierId), kvp.Value);
                }
            }
            else
            {
                if (maybeScheduleResult.Failure is CycleInProjectsFailure<ProjectWithPredictions> cycleFailure)
                {
                    var cycleDescription = string.Join(" -> ", cycleFailure.Cycle.Select(project => project.FullPath.ToString(m_context.PathTable)));
                    Tracing.Logger.Log.CycleInBuildTargets(m_context.LoggingContext, cycleDescription);
                }
                // Else, error has already been logged by the pip constructor
            }

            return maybeScheduleResult.Succeeded;
        }

        /// <summary>
        /// Evaluates the lazy expressions of the additional dependencies and returns the files and directories that are inputs of each project instance
        /// </summary>
        /// <returns>Null if the evaluation of the lazy expressions fails, after logging the error</returns>
        private IReadOnlyDictionary<ProjectWithPredictions, IReadOnlyCollection<FileOrDirectoryArtifact>> EvaluateAdditionalDependencies(IEvaluationScheduler scheduler)
        {
            var usedLazyEvaluations = new HashSet<ILazyEval>(
                m_msBuildWorkspaceResolver.AdditionalDependenciesPerProject.Values
                    .SelectMany(additionalDependencies => additionalDependencies)
                    .SelectMany(additionalDependency => additionalDependency.Dependencies)
                    .Select(dependency => dependency.GetValue())
                    .OfType<ILazyEval>());

            IReadOnlyDictionary<ILazyEval, EvaluationResult> evaluatedLazyEvaluations = CollectionUtilities.EmptyDictionary<ILazyEval, EvaluationResult>();
            if (usedLazyEvaluations.Count > 0 && m_msBuildWorkspaceResolver.LazyEvaluationsFile.IsValid && !TryEvaluateLazyEvaluations(usedLazyEvaluations, scheduler, out evaluatedLazyEvaluations))
            {
                return null;
            }

            // An expression that evaluates to undefined is ignored, but that is rarely what the user intended
            foreach (var evaluation in evaluatedLazyEvaluations.Where(evaluation => evaluation.Value.IsUndefined))
            {
                Tracing.Logger.Log.AdditionalDependencyEvaluatedToUndefined(
                    m_context.LoggingContext,
                    m_msBuildResolverSettings.Location(m_context.PathTable),
                    evaluation.Key.Expression);
            }

            var inputsPerProject = new Dictionary<ProjectWithPredictions, IReadOnlyCollection<FileOrDirectoryArtifact>>();
            foreach (var projectAndDependencies in m_msBuildWorkspaceResolver.AdditionalDependenciesPerProject)
            {
                var inputs = new HashSet<FileOrDirectoryArtifact>();
                foreach (var dependency in projectAndDependencies.Value.SelectMany(additionalDependency => additionalDependency.Dependencies))
                {
                    var value = dependency.GetValue();
                    if (value is ILazyEval lazyEvaluation)
                    {
                        value = evaluatedLazyEvaluations[lazyEvaluation].Value;
                    }

                    // A lazy expression can also evaluate to an array of files and directories, like the exports of other resolvers
                    var items = value is ArrayLiteral array ? array.Values.Select(element => element.Value) : new[] { value };
                    foreach (var item in items)
                    {
                        if (!TryAddAdditionalInput(item, inputs))
                        {
                            return null;
                        }
                    }
                }

                inputsPerProject.Add(projectAndDependencies.Key, inputs);
            }

            return inputsPerProject;
        }

        /// <summary>
        /// Adds the file or directory that an additional dependency evaluated to
        /// </summary>
        /// <returns>False if the value is not a file or a directory, after logging the error</returns>
        private bool TryAddAdditionalInput(object value, HashSet<FileOrDirectoryArtifact> inputs)
        {
            switch (value)
            {
                case FileArtifact file:
                    inputs.Add(FileOrDirectoryArtifact.Create(file));
                    return true;
                case DirectoryArtifact directory:
                    inputs.Add(FileOrDirectoryArtifact.Create(directory));
                    return true;
                case StaticDirectory staticDirectory:
                    inputs.Add(FileOrDirectoryArtifact.Create(staticDirectory.Root));
                    return true;
                // Expressions that evaluate to undefined are ignored
                case UndefinedValue:
                    return true;
                default:
                    // The type checker only lets files, static directories and arrays of them through, unless the expression is typed as 'any'
                    Tracing.Logger.Log.InvalidResolverSettings(
                        m_context.LoggingContext,
                        m_msBuildResolverSettings.Location(m_context.PathTable),
                        $"An MSBuild additional dependency evaluated to a value of type '{value.GetType().Name}'. Only files, static directories and arrays of them are allowed.");
                    return false;
            }
        }

        /// <summary>
        /// Evaluates the lazy expressions declared in the lazy evaluations file of the workspace resolver
        /// </summary>
        /// <remarks>
        /// CODESYNC: JavaScriptResolver.TryEvaluateLazyEvals. The lazy evaluations file is always evaluated with the empty qualifier.
        /// </remarks>
        private bool TryEvaluateLazyEvaluations(HashSet<ILazyEval> lazyEvaluationsToEvaluate, IEvaluationScheduler scheduler, out IReadOnlyDictionary<ILazyEval, EvaluationResult> result)
        {
            var moduleRegistry = (ModuleRegistry)m_host.ModuleRegistry;
            var lazyEvaluationsFile = m_msBuildWorkspaceResolver.LazyEvaluationsFile;

            var lazyEvaluationsModule = moduleRegistry
                .GetUninstantiatedModuleInfoByPath(lazyEvaluationsFile)
                .FileModuleLiteral
                .InstantiateFileModuleLiteral(moduleRegistry, QualifierValue.CreateEmpty(m_context.QualifierTable));

            using (var contextTree = new ContextTree(
                m_host,
                m_context,
                m_logger,
                new EvaluationStatistics(),
                new QualifierValueCache(),
                isBeingDebugged: false,
                decorator: null,
                lazyEvaluationsModule,
                new EvaluatorConfiguration(trackMethodInvocations: false, cycleDetectorStartupDelay: BuildXL.Utilities.TimeSpanUtilities.MillisecondsToTimeSpan(10)),
                scheduler,
                FileType.Project))
            {
                var evaluatedLazyEvaluations = new Dictionary<ILazyEval, EvaluationResult>();
                result = evaluatedLazyEvaluations;

                foreach (var statementAndLazyEvaluation in m_msBuildWorkspaceResolver.LazyEvaluationStatementMapping)
                {
                    // Skip expressions whose dependents did not match any project in the graph
                    if (!lazyEvaluationsToEvaluate.Contains(statementAndLazyEvaluation.Value))
                    {
                        continue;
                    }

                    var declaration = statementAndLazyEvaluation.Key.DeclarationList.Declarations[0];

                    // The entry should be there because the workspace resolver declared it in the lazy evaluations file
                    var success = lazyEvaluationsModule.TryGetResolvedEntry(
                        moduleRegistry,
                        new FilePosition(declaration.Pos, lazyEvaluationsFile),
                        out var lazyEvaluationEntry,
                        out _);
                    Contract.Assert(success);

                    // Literals (like 'undefined' or a file literal) are constant expressions and not thunks
                    if (lazyEvaluationEntry.ConstantExpression != null)
                    {
                        evaluatedLazyEvaluations[statementAndLazyEvaluation.Value] = EvaluationResult.Create(lazyEvaluationEntry.ConstantExpression.Value);
                        continue;
                    }

                    Contract.AssertNotNull(lazyEvaluationEntry.Thunk);

                    var lazyName = FullSymbol.Create(m_context.SymbolTable, SymbolAtom.Create(m_context.StringTable, declaration.Name.GetUnescapedText()));
                    var sourceFile = TypeScript.Net.Types.NodeStructureExtensions.GetSourceFile(statementAndLazyEvaluation.Key);
                    var lineAndColumn = TypeScript.Net.Utilities.LineInfoExtensions.GetLineAndColumnBy(declaration.Pos, sourceFile, skipTrivia: false);
                    var factory = new Thunk.MutableContextFactory(
                        lazyEvaluationEntry.Thunk,
                        lazyName,
                        lazyEvaluationsModule,
                        templateValue: null,
                        TypeScript.Net.Utilities.LineInfo.FromLineAndPosition(lineAndColumn.Line, lineAndColumn.Character));

                    var evaluationResult = lazyEvaluationEntry.Thunk.Evaluate(contextTree.RootContext, lazyEvaluationsModule, EvaluationStackFrame.Empty(), ref factory);
                    if (evaluationResult.IsErrorValue)
                    {
                        // The evaluator has logged the error
                        return false;
                    }

                    evaluatedLazyEvaluations[statementAndLazyEvaluation.Value] = evaluationResult;
                }

                return true;
            }
        }

        private static bool ProjectMatchesQualifier(ProjectWithPredictions project, GlobalProperties qualifier)
        {
            return qualifier.All(kvp =>
                    // The project properties should contain all qualifier keys
                    project.GlobalProperties.TryGetValue(kvp.Key, out string value) &&
                    // The values should be the same. Not that values are case sensitive.
                    kvp.Value.Equals(value, StringComparison.Ordinal));
        }
    }
}
