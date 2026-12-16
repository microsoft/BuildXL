// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BuildXL.FrontEnd.MsBuild.Serialization;
using BuildXL.FrontEnd.Utilities;
using BuildXL.FrontEnd.Utilities.GenericProjectGraphResolver;
using BuildXL.FrontEnd.Workspaces.Core;
using BuildXL.Native.IO;
using BuildXL.Processes;
using BuildXL.Utilities;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using Newtonsoft.Json;
using TypeScript.Net.DScript;
using TypeScript.Net.Types;
using static BuildXL.Utilities.Core.FormattableStringEx;

namespace BuildXL.FrontEnd.MsBuild
{

    /// <summary>
    /// Workspace resolver using the MsBuild static graph API
    /// </summary>
    public class MsBuildWorkspaceResolver : ProjectGraphWorkspaceResolverBase<ProjectGraphResult, MsBuildResolverSettings>
    {
        internal const string MsBuildResolverName = "MsBuild";

        /// <summary>
        /// Set of well known locations that are used to identify a candidate entry point to parse, if a specific one is not provided
        /// </summary>
        private static readonly HashSet<string> s_wellKnownEntryPointExtensions = new(StringComparer.OrdinalIgnoreCase) { "proj", "sln" };

        /// <summary>
        /// Keep in sync with the BuildXL deployment spec that places the tool
        /// </summary>
        private RelativePath RelativePathToGraphConstructionTool =>
            RelativePath.Create(Context.StringTable, GetRelativePathToGraphConstructionTool(
                ResolverSettings.ShouldRunDotNetCoreMSBuild()));

        internal static string GetRelativePathToGraphConstructionTool(bool useDotNetCore)
        {
            var frameworkFolder  = useDotNetCore ? "dotnetcore" : "net472";

            return $@"tools\MsBuildGraphBuilder\{frameworkFolder}\ProjectGraphBuilder.exe";
        }

        /// <inheritdoc/>
        public MsBuildWorkspaceResolver() => Name = MsBuildResolverName;

        /// <inheritdoc/>
        public override string Kind => KnownResolverKind.MsBuildResolverKind;

        /// <summary>
        /// The name of the built-in export that contains all the scheduled project instances
        /// </summary>
        internal const string AllProjectsExportName = "all";

        /// <summary>
        /// The path of the virtual DScript spec that declares the module's exports.
        /// </summary>
        public AbsolutePath ExportsFile { get; private set; }

        /// <summary>
        /// The path of the virtual DScript spec that holds the lazy expressions of the additional dependencies. It is only part of the module if there are any.
        /// </summary>
        public AbsolutePath LazyEvaluationsFile { get; private set; }

        /// <summary>
        /// Mapping between the lazy expressions specified in the resolver configuration and their corresponding statements in <see cref="LazyEvaluationsFile"/>
        /// </summary>
        public IReadOnlyDictionary<IVariableStatement, ILazyEval> LazyEvaluationStatementMapping { get; private set; }

        /// <summary>
        /// The additional dependencies that apply to each project instance
        /// </summary>
        /// <remarks>
        /// Lazy expressions can only be evaluated after the workspace is constructed, so the resolver turns these dependencies into inputs of each project instance.
        /// </remarks>
        public IReadOnlyDictionary<ProjectWithPredictions<AbsolutePath>, IReadOnlyCollection<IMsBuildDependency>> AdditionalDependenciesPerProject { get; private set; } =
            CollectionUtilities.EmptyDictionary<ProjectWithPredictions<AbsolutePath>, IReadOnlyCollection<IMsBuildDependency>>();

        /// <summary>
        /// Creates empty source files for all MSBuild projects, with the exception of the special 'exports' file, where
        /// all required top-level exports go, and the 'lazy evaluations' file, where the expressions of the additional dependencies go
        /// </summary>
        protected override SourceFile DoCreateSourceFile(AbsolutePath path)
        {
            if (path == LazyEvaluationsFile)
            {
                return CreateLazyEvaluationsFile(path);
            }

            var sourceFile = SourceFile.Create(path.ToString(Context.PathTable));

            // We consider all files to be DScript files, even though the extension might not be '.proj'
            // And additionally, we consider them to be external modules, so exported stuff is interpreted appropriately
            // by the type checker
            sourceFile.OverrideIsScriptFile = true;
            sourceFile.ExternalModuleIndicator = sourceFile;

            // If we need to generate the exports file, add all specified export symbols
            PopulateExportsFileIfNeeded(path, sourceFile);

            return sourceFile;
        }

        private void PopulateExportsFileIfNeeded(AbsolutePath path, SourceFile sourceFile)
        {
            if (path != ExportsFile)
            {
                return;
            }

            // By forcing the default qualifier declaration to be in the exports file, we save us the work
            // to register all specs as corresponding uninstantiated modules (since otherwise the default qualifier
            // is placed on a random spec in the module, and we have to account for that randomness).
            // Exported values are not qualifier dependent: the project instances of all the requested qualifiers are exposed, each of them labeled
            // with the qualifier it was scheduled for.
            sourceFile.AddDefaultQualifierDeclaration();

            // For each exported symbol, add a top-level value with type Map<Path, MsBuildProjectInstance[]>.
            // The initializer value is defined as 'undefined', but that's not really important
            // since the evaluation of these symbols is customized in the resolver
            int pos = 1;
            foreach (var export in ComputedProjectGraph.Result.Exports)
            {
                // The type nodes need pos and end set, otherwise the type checker believes they are missing nodes
                var keyType = new TypeReferenceNode("Path");
                keyType.TypeName.Pos = pos;
                keyType.TypeName.End = pos + 1;

                var instanceType = new TypeReferenceNode("MsBuildProjectInstance");
                instanceType.TypeName.Pos = pos;
                instanceType.TypeName.End = pos + 1;

                var valueType = new ArrayTypeNode { ElementType = instanceType, Pos = pos, End = pos + 1 };

                var mapType = new TypeReferenceNode("Map");
                mapType.TypeName.Pos = pos;
                mapType.TypeName.End = pos + 1;
                mapType.TypeArguments = NodeArray.Create<ITypeNode>(keyType, valueType);

                // Each symbol is added at position (start,end) = (n, n+1), with n starting in 1 for the first symbol
                FrontEndUtilities.AddExportToSourceFile(
                    sourceFile,
                    export.FullSymbol.ToString(Context.SymbolTable),
                    mapType,
                    pos,
                    pos + 1);
                pos += 2;
            }

            // As if all declarations happened on the same line
            sourceFile.SetLineMap(new[] { 0, Math.Max(pos - 2, 2) });
        }

        /// <summary>
        /// The type that the lazy expressions of the additional dependencies are checked against: a file, a directory, or an array of them
        /// </summary>
        /// <remarks>
        /// The expected type that the configuration conversion infers for each lazy expression is not used, because for 'additionalDependencies'
        /// the type checker resolves to the declaration of the JavaScript resolvers, which does not allow arrays.
        /// </remarks>
        private const string LazyEvaluationType = "File | StaticDirectory | (File | StaticDirectory)[]";

        /// <summary>
        /// Creates a source file with a declaration for each lazy expression of the additional dependencies.
        /// The expressions are validated by the type checker as part of the workspace, and evaluated by the resolver afterwards.
        /// </summary>
        private SourceFile CreateLazyEvaluationsFile(AbsolutePath path)
        {
            var lazyEvaluations = GetLazyEvaluations().ToArray();

            // For each lazy expression, add a variable declaration with the shape
            // const lazyN : expectedType = (lazyExpression);
            // In this way we validate the provided expression is legit and compatible with the expected type
            var sb = new StringBuilder();
            for (int i = 0; i < lazyEvaluations.Length; i++)
            {
                sb.AppendLine(CreateLazyEvaluationDeclaration(i, lazyEvaluations[i].Expression));
            }

            if (!FrontEndUtilities.TryParseSourceFile(Context, path, sb.ToString(), out var sourceFile))
            {
                // The parse errors make the workspace fail to be constructed, so there is nothing to map
                return sourceFile;
            }

            // All the statements of the file are variable declarations, one for each lazy expression
            var statementMapping = new Dictionary<IVariableStatement, ILazyEval>(lazyEvaluations.Length);
            for (int i = 0; i < lazyEvaluations.Length; i++)
            {
                statementMapping[(IVariableStatement)sourceFile.Statements[i]] = lazyEvaluations[i];
            }

            LazyEvaluationStatementMapping = statementMapping;

            return sourceFile;
        }

        /// <summary>
        /// The declaration of the lazy evaluations file for the lazy expression at the given index
        /// </summary>
        /// <remarks>
        /// The parentheses keep the expression from ending the declaration early (e.g. with a trailing ';'). The new line before the closing one
        /// keeps a trailing line comment in the expression from commenting it out.
        /// </remarks>
        private static string CreateLazyEvaluationDeclaration(int index, string expression) => $"const lazy{index} : {LazyEvaluationType} = ({expression}\n);";

        /// <summary>
        /// Whether a lazy expression of the additional dependencies is a single expression, so it becomes exactly one declaration of the lazy evaluations file
        /// </summary>
        internal static bool IsSingleExpression(BuildXL.FrontEnd.Sdk.FrontEndContext context, AbsolutePath path, string expression)
        {
            // A single statement can still declare more than one variable (e.g. "a), other = (b"), and only the first one is evaluated
            return FrontEndUtilities.TryParseSourceFile(context, path, CreateLazyEvaluationDeclaration(0, expression), out var sourceFile)
                && sourceFile.Statements.Count == 1
                && sourceFile.Statements[0] is IVariableStatement variableStatement
                && variableStatement.DeclarationList.Declarations.Count == 1;
        }

        /// <summary>
        /// All the lazy expressions of the additional dependencies, in declaration order
        /// </summary>
        private IEnumerable<ILazyEval> GetLazyEvaluations() => (ResolverSettings.AdditionalDependencies ?? CollectionUtilities.EmptyArray<IMsBuildDependency>())
            .SelectMany(additionalDependency => additionalDependency.Dependencies)
            .Select(dependency => dependency.GetValue())
            .OfType<ILazyEval>();

        /// <summary>
        /// Collects the additional dependencies that apply to each project instance
        /// </summary>
        private bool TryResolveAdditionalDependencies(ProjectGraphWithPredictions<AbsolutePath> projectGraph)
        {
            if (ResolverSettings.AdditionalDependencies == null)
            {
                return true;
            }

            var projectSelector = new MsBuildProjectSelector(projectGraph.ProjectNodes, ResolverSettings.RootTraversal, Context.PathTable);
            var dependenciesPerProject = new Dictionary<ProjectWithPredictions<AbsolutePath>, HashSet<IMsBuildDependency>>();

            foreach (var additionalDependency in ResolverSettings.AdditionalDependencies)
            {
                foreach (var dependent in additionalDependency.Dependents)
                {
                    if (!projectSelector.TryGetMatches(dependent, out var selectedProjects, out var failure))
                    {
                        Tracing.Logger.Log.InvalidRegexInProjectSelector(
                            Context.LoggingContext,
                            ResolverSettings.Location(Context.PathTable),
                            dependent.GetValue().ToString(),
                            failure);

                        return false;
                    }

                    foreach (var selectedProject in selectedProjects)
                    {
                        if (!selectedProject.CanBeScheduled())
                        {
                            // The project has no targets to execute, so no pip will be scheduled for it
                            continue;
                        }

                        if (!dependenciesPerProject.TryGetValue(selectedProject, out var dependencies))
                        {
                            dependencies = new HashSet<IMsBuildDependency>();
                            dependenciesPerProject.Add(selectedProject, dependencies);
                        }

                        dependencies.Add(additionalDependency);
                    }
                }
            }

            AdditionalDependenciesPerProject = dependenciesPerProject.ToDictionary(
                kvp => kvp.Key,
                kvp => (IReadOnlyCollection<IMsBuildDependency>)kvp.Value);

            return true;
        }

        /// <summary>
        /// Collects all the project instances that need to be part of the specified exports
        /// </summary>
        private bool TryResolveExports(ProjectGraphWithPredictions<AbsolutePath> projectGraph, out IReadOnlyCollection<ResolvedMsBuildExport> resolvedExports)
        {
            var exports = new List<ResolvedMsBuildExport>();
            resolvedExports = exports;

            // Add a baked-in 'all' symbol, with all the project instances that can be scheduled
            exports.Add(new ResolvedMsBuildExport(
                FullSymbol.Create(Context.SymbolTable, AllProjectsExportName),
                projectGraph.ProjectNodes.Where(project => project.CanBeScheduled()).ToList()));

            if (ResolverSettings.Exports == null)
            {
                return true;
            }

            var projectSelector = new MsBuildProjectSelector(projectGraph.ProjectNodes, ResolverSettings.RootTraversal, Context.PathTable);

            foreach (var export in ResolverSettings.Exports)
            {
                var projectsForSymbol = new List<ProjectWithPredictions<AbsolutePath>>();
                var alreadyAdded = new HashSet<ProjectWithPredictions<AbsolutePath>>();

                foreach (var selector in export.Content)
                {
                    if (!projectSelector.TryGetMatches(selector, out var selectedProjects, out var failure))
                    {
                        Tracing.Logger.Log.InvalidRegexInProjectSelector(
                            Context.LoggingContext,
                            ResolverSettings.Location(Context.PathTable),
                            selector.GetValue().ToString(),
                            failure);

                        return false;
                    }

                    // AllowEmpty should default to false. Skip flagging an empty selection as an error if the export explicitly allows it.
                    if (export.AllowEmpty != true && selectedProjects.Count == 0)
                    {
                        Tracing.Logger.Log.SpecifiedProjectForExportDoesNotExist(
                            Context.LoggingContext,
                            ResolverSettings.Location(Context.PathTable),
                            export.SymbolName.ToString(Context.SymbolTable),
                            selector.GetValue().ToString());

                        return false;
                    }

                    foreach (var selectedProject in selectedProjects)
                    {
                        if (!selectedProject.CanBeScheduled())
                        {
                            // The project is there but it has no targets to execute, so no pip is going to be scheduled for it.
                            // Just log an informational message here
                            Tracing.Logger.Log.RequestedExportIsNotPresent(
                                Context.LoggingContext,
                                ResolverSettings.Location(Context.PathTable),
                                export.SymbolName.ToString(Context.SymbolTable),
                                selectedProject.FullPath.ToString(Context.PathTable));

                            continue;
                        }

                        // Several selectors may select the same project instance
                        if (alreadyAdded.Add(selectedProject))
                        {
                            projectsForSymbol.Add(selectedProject);
                        }
                    }
                }

                exports.Add(new ResolvedMsBuildExport(export.SymbolName, projectsForSymbol));
            }

            return true;
        }

        /// <inheritdoc/>
        protected override async Task<Possible<ProjectGraphResult>> TryComputeBuildGraphAsync()
        {
            // Get the locations where the MsBuild assemblies should be searched
            // We no longer search for the MsBuild location using %PATH% because the MsBuild graph builder will use Microsoft build locator to find MsBuild location
            // if none is specified explicitly.
            IEnumerable<AbsolutePath> msBuildSearchLocations = ResolverSettings.MsBuildSearchLocations != null && ResolverSettings.MsBuildSearchLocations.Count > 0
                ? ResolverSettings.MsBuildSearchLocations.Select(d => d.Path)
                : Enumerable.Empty<AbsolutePath>();

            if (!TryRetrieveParsingEntryPoint(out IEnumerable<AbsolutePath> parsingEntryPoints))
            {
                // Errors should have been logged
                return new MsBuildGraphConstructionFailure(ResolverSettings, Context.PathTable);
            }

            // If we should run the dotnet core version of MSBuild, let's retrieve the locations where dotnet.exe
            // should be found
            IEnumerable<AbsolutePath> dotNetSearchLocations = null;
            if (ResolverSettings.ShouldRunDotNetCoreMSBuild())
            {
                if (!TryRetrieveDotNetSearchLocations(out dotNetSearchLocations))
                {
                    // Errors should have been logged
                    return new MsBuildGraphConstructionFailure(ResolverSettings, Context.PathTable);
                }
            }

            BuildParameters.IBuildParameters buildParameters = RetrieveBuildParameters();

            return await TryComputeBuildGraphAsync(msBuildSearchLocations, dotNetSearchLocations, parsingEntryPoints, buildParameters);
        }

        private bool TryRetrieveParsingEntryPoint(out IEnumerable<AbsolutePath> parsingEntryPoints)
        {
            if (ResolverSettings.FileNameEntryPoints?.Count > 0)
            {
                parsingEntryPoints = ResolverSettings.FileNameEntryPoints.Select(entryPoint => ResolverSettings.RootTraversal.Combine(Context.PathTable, entryPoint));
                return true;
            }

            // Retrieve all files directly under the root traversal whose extensions end with any of the well known entry point extensions
            List<AbsolutePath> filesInRootTraversal = Host
                .Engine
                .EnumerateFiles(ResolverSettings.RootTraversal, recursive: false)
                .Where(file => s_wellKnownEntryPointExtensions
                                    .Any(extension => file
                                        .GetName(Context.PathTable)
                                        .GetExtension(Context.StringTable)
                                        .ToString(Context.StringTable)
                                        .EndsWith(extension, StringComparison.OrdinalIgnoreCase))).ToList();

            // If there is a single element, that's the one
            if (filesInRootTraversal.Count == 1)
            {
                parsingEntryPoints = filesInRootTraversal;
                return true;
            }

            // Otherwise, we don't really know where to start, and the user should specify that more precisely

            if (filesInRootTraversal.Count == 0)
            {
                Tracing.Logger.Log.CannotFindParsingEntryPoint(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), ResolverSettings.RootTraversal.ToString(Context.PathTable));
            }
            else
            {
                Tracing.Logger.Log.TooManyParsingEntryPointCandidates(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), ResolverSettings.RootTraversal.ToString(Context.PathTable));
            }

            parsingEntryPoints = null;
            return false;

        }

        private async Task<Possible<ProjectGraphResult>> TryComputeBuildGraphAsync(
            IEnumerable<AbsolutePath> msBuildSearchLocations,
            IEnumerable<AbsolutePath> dotnetSearchLocations,
            IEnumerable<AbsolutePath> parsingEntryPoints,
            BuildParameters.IBuildParameters buildParameters)
        {
            // We create a unique output file on the obj folder associated with the current front end, and using a GUID as the file name
            AbsolutePath outputDirectory = Host.GetFolderForFrontEnd(Name);
            AbsolutePath outputFile = outputDirectory.Combine(Context.PathTable, Guid.NewGuid().ToString());
            
            // We create a unique response file that will contain the tool arguments
            AbsolutePath responseFile = outputDirectory.Combine(Context.PathTable, Guid.NewGuid().ToString());

            // Make sure the directories are there
            FileUtilities.CreateDirectory(outputDirectory.ToString(Context.PathTable));

            Possible<ProjectGraphWithPredictionsResult<AbsolutePath>> maybeProjectGraphResult = await ComputeBuildGraphAsync(
                responseFile,
                parsingEntryPoints,
                outputFile,
                msBuildSearchLocations,
                dotnetSearchLocations,
                buildParameters);

            if (!maybeProjectGraphResult.Succeeded)
            {
                // A more specific error has been logged already
                return maybeProjectGraphResult.Failure;
            }

            var projectGraphResult = maybeProjectGraphResult.Result;

            if (ResolverSettings.KeepProjectGraphFile != true)
            {
                DeleteGraphBuilderRelatedFiles(outputFile, responseFile);
            }
            else
            {
                // Graph-related files are requested to be left on disk. Let's print a message with their location.
                Tracing.Logger.Log.GraphBuilderFilesAreNotRemoved(Context.LoggingContext, outputFile.ToString(Context.PathTable), responseFile.ToString(Context.PathTable));
            }

            if (!projectGraphResult.Succeeded)
            {
                var failure = projectGraphResult.Failure;
                Tracing.Logger.Log.ProjectGraphConstructionError(Context.LoggingContext, failure.HasLocation ? failure.Location : ResolverSettings.Location(Context.PathTable), failure.Message);

                return new MsBuildGraphConstructionFailure(ResolverSettings, Context.PathTable);
            }

            ProjectGraphWithPredictions<AbsolutePath> projectGraph = projectGraphResult.Result;

            if (!TryResolveExports(projectGraph, out var exports))
            {
                // Specific error should have been logged
                return new MsBuildGraphConstructionFailure(ResolverSettings, Context.PathTable);
            }

            if (!TryResolveAdditionalDependencies(projectGraph))
            {
                // Specific error should have been logged
                return new MsBuildGraphConstructionFailure(ResolverSettings, Context.PathTable);
            }

            // The module contains all project files that are part of the graph
            var projectFiles = new HashSet<AbsolutePath>();
            foreach (ProjectWithPredictions<AbsolutePath> node in projectGraph.ProjectNodes)
            {
                projectFiles.Add(node.FullPath);
            }

            // Keep the virtual spec in the frontend output area, separate from source specs.
            // Hash the original module name so distinct names that sanitize to the same filename stay distinct.
            var exportsFileName = PipConstructionUtilities.ComputeSha256(ResolverSettings.ModuleName) + ".dsc";
            ExportsFile = Configuration.Layout.FrontEndDirectory
                .Combine(Context.PathTable, "MsBuildExports")
                .Combine(Context.PathTable, exportsFileName);
            projectFiles.Add(ExportsFile);

            // The lazy evaluations spec is only added when there are lazy expressions, so other builds are not affected.
            // It is placed under the root of the resolver, so relative paths in the expressions are relative to it.
            if (GetLazyEvaluations().Any())
            {
                LazyEvaluationsFile = ResolverSettings.Root.Combine(Context.PathTable, $"lazyEvals.{PipConstructionUtilities.ComputeSha256(ResolverSettings.ModuleName)}.dsc");
                projectFiles.Add(LazyEvaluationsFile);
            }

            var moduleDescriptor = ModuleDescriptor.CreateWithUniqueId(Context.StringTable, ResolverSettings.ModuleName, this);
            var moduleDefinition = ModuleDefinition.CreateModuleDefinitionWithImplicitReferences(
                moduleDescriptor,
                ResolverSettings.RootTraversal,
                ResolverSettings.File,
                projectFiles,
                allowedModuleDependencies: null, // no module policies
                cyclicalFriendModules: null, // no allowlist of cycles
                mounts: null,
                scrubDirectories: null);

            return new ProjectGraphResult(projectGraph, moduleDefinition, projectGraphResult.PathToMsBuild, projectGraphResult.PathToDotNetExe, exports);
        }

        private void DeleteGraphBuilderRelatedFiles(AbsolutePath outputFile, AbsolutePath responseFile)
        {
            // Remove the file with the serialized graph and the response file, so we leave no garbage behind
            // If there is a problem deleting these file, unlikely to happen (the process that created it should be gone by now), log as a warning and move on, this is not
            // a blocking problem

            try
            {
                FileUtilities.DeleteFile(outputFile.ToString(Context.PathTable));
            }
            catch (BuildXLException ex)
            {
                Tracing.Logger.Log.CannotDeleteSerializedGraphFile(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), outputFile.ToString(Context.PathTable), ex.Message);
            }

            try
            {
                FileUtilities.DeleteFile(responseFile.ToString(Context.PathTable));
            }
            catch (BuildXLException ex)
            {
                Tracing.Logger.Log.CannotDeleteResponseFile(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), responseFile.ToString(Context.PathTable), ex.Message);
            }
        }

        /// <summary>
        /// Retrieves a list of search locations for dotnet.exe
        /// </summary>
        /// <remarks>
        /// First inspects the resolver configuration to check if these are defined explicitly. Otherwise, uses PATH environment variable.
        /// </remarks>
        private bool TryRetrieveDotNetSearchLocations(out IEnumerable<AbsolutePath> searchLocations) =>
            FrontEndUtilities.TryRetrieveExecutableSearchLocations(
                Name,
                Context,
                Host.Engine,
                ResolverSettings.DotNetSearchLocations?.SelectList(directoryLocation => directoryLocation.Path),
                out searchLocations,
                () => Tracing.Logger.Log.NoSearchLocationsSpecified(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), "dotnetSearchLocations"),
                paths => Tracing.Logger.Log.CannotParseBuildParameterPath(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), paths));

        private async Task<Possible<ProjectGraphWithPredictionsResult<AbsolutePath>>> ComputeBuildGraphAsync(
            AbsolutePath responseFile,
            IEnumerable<AbsolutePath> projectEntryPoints,
            AbsolutePath outputFile,
            IEnumerable<AbsolutePath> msBuidSearchLocations,
            IEnumerable<AbsolutePath> dotnetSearchLocations,
            BuildParameters.IBuildParameters buildParameters)
        {
            AbsolutePath dotnetExeLocation = AbsolutePath.Invalid;
            AbsolutePath runtimeConfigFile = AbsolutePath.Invalid;
            if (ResolverSettings.ShouldRunDotNetCoreMSBuild())
            {
                if (!TryFindDotNetExe(dotnetSearchLocations, out dotnetExeLocation, out string failure))
                {
                    return ProjectGraphWithPredictionsResult<AbsolutePath>.CreateFailure(
                        GraphConstructionError.CreateFailureWithoutLocation(failure),
                        CollectionUtilities.EmptyDictionary<string, AbsolutePath>(), AbsolutePath.Invalid);
                }

                // By default we use the runtime config file located next to the graph construction tool executable
                AbsolutePath defaultRuntimeConfigFile = Configuration.Layout.BuildEngineDirectory
                    .Combine(Context.PathTable, RelativePathToGraphConstructionTool)
                    .GetParent(Context.PathTable)
                    .Combine(Context.PathTable, "ProjectGraphBuilder.runtimeconfig.json");

                if (!TryFindMsBuildRuntimeConfig(
                    Context.PathTable,
                    msBuidSearchLocations,
                    defaultRuntimeConfigFile,
                    path => Host.Engine.FileExists(path),
                    out runtimeConfigFile,
                    out failure))
                {
                    return ProjectGraphWithPredictionsResult<AbsolutePath>.CreateFailure(
                        GraphConstructionError.CreateFailureWithoutLocation(failure),
                        CollectionUtilities.EmptyDictionary<string, AbsolutePath>(), AbsolutePath.Invalid);
                }
            }

            SandboxedProcessResult result = await RunMsBuildGraphBuilderAsync(responseFile, projectEntryPoints, outputFile, msBuidSearchLocations, dotnetExeLocation, runtimeConfigFile, buildParameters);

            string standardError = result.StandardError.ReadValueAsync().GetAwaiter().GetResult();

            if (result.ExitCode != 0)
            {
                // In case of a cancellation, the tool may have exited with a non-zero
                // code, but that's expected
                if (!Context.CancellationToken.IsCancellationRequested)
                {
                    // This should never happen! Report the standard error and exit gracefully
                    Tracing.Logger.Log.GraphConstructionInternalError(
                        Context.LoggingContext,
                        ResolverSettings.Location(Context.PathTable),
                        standardError);
                }

                return new MsBuildGraphConstructionFailure(ResolverSettings, Context.PathTable);
            }

            // If the tool exited gracefully, but standard error is not empty, that
            // is interpreted as a warning. We propagate that to the BuildXL log
            if (!string.IsNullOrEmpty(standardError))
            {
                Tracing.Logger.Log.GraphConstructionFinishedSuccessfullyButWithWarnings(
                    Context.LoggingContext,
                    ResolverSettings.Location(Context.PathTable),
                    standardError);
            }

            TrackFilesAndEnvironment(result.AllUnexpectedFileAccesses.Union(result.ExplicitlyReportedFileAccesses), outputFile.GetParent(Context.PathTable));
            JsonSerializer serializer = ConstructProjectGraphSerializer(ProjectGraphSerializationSettings.Settings);

            using (var sr = new StreamReader(outputFile.ToString(Context.PathTable)))
            using (var reader = new JsonTextReader(sr))
            {
                var projectGraphWithPredictionsResult = serializer.Deserialize<ProjectGraphWithPredictionsResult<AbsolutePath>>(reader);

                // A successfully constructed graph should always have a valid path to MsBuild
                Contract.Assert(!projectGraphWithPredictionsResult.Succeeded || projectGraphWithPredictionsResult.PathToMsBuild.IsValid);
                // A successfully constructed graph should always have at least one project node
                Contract.Assert(!projectGraphWithPredictionsResult.Succeeded || projectGraphWithPredictionsResult.Result.ProjectNodes.Length > 0);
                // A failed construction should always have a failure set
                Contract.Assert(projectGraphWithPredictionsResult.Succeeded || projectGraphWithPredictionsResult.Failure != null);

                // Let's log the paths to the used MsBuild assemblies, just for debugging purposes
                Tracing.Logger.Log.GraphConstructionToolCompleted(
                    Context.LoggingContext, ResolverSettings.Location(Context.PathTable),
                    string.Join(",\n", projectGraphWithPredictionsResult.MsBuildAssemblyPaths.Select(kvp => I($"[{kvp.Key}]:{kvp.Value.ToString(Context.PathTable)}"))),
                    projectGraphWithPredictionsResult.PathToMsBuild.ToString(Context.PathTable));

                return ResolverSettings.ShouldRunDotNetCoreMSBuild() ? projectGraphWithPredictionsResult.WithPathToDotNetExe(dotnetExeLocation) : projectGraphWithPredictionsResult;
            }
        }

        private bool TryFindDotNetExe(IEnumerable<AbsolutePath> dotnetSearchLocations, out AbsolutePath dotnetExeLocation, out string failure)
        {
            dotnetExeLocation = AbsolutePath.Invalid;
            failure = string.Empty;

            string dotnet = OperatingSystemHelper.IsWindowsOS ? "dotnet.exe" : "dotnet";

            foreach (AbsolutePath location in dotnetSearchLocations)
            {
                AbsolutePath dotnetExeCandidate = location.Combine(Context.PathTable, dotnet);
                if (Host.Engine.FileExists(dotnetExeCandidate))
                {
                    dotnetExeLocation = dotnetExeCandidate;
                    return true;
                }
            }

            string searchLocationsStr = string.Join(", ", dotnetSearchLocations.Select(location => location.ToString(Context.PathTable)));
            failure = $"Cannot find {dotnet}. This is required because the dotnet core version of MSBuild was specified to run. Searched locations: [{searchLocationsStr}]";
            return false;
        }

        /// <summary>
        /// Finds the runtime configuration used to launch the framework-dependent DotNetCore graph builder.
        /// Passing MSBuild.runtimeconfig.json to dotnet exec --runtimeconfig selects the runtime required by the
        /// chosen MSBuild before any assemblies are loaded, avoiding conflicts with the graph builder's default runtime.
        /// When no MSBuild search locations are configured, uses the graph builder's own runtime configuration instead.
        /// </summary>
        internal static bool TryFindMsBuildRuntimeConfig(
            PathTable pathTable,
            IEnumerable<AbsolutePath> msBuildSearchLocations,
            AbsolutePath defaultRuntimeConfigFile,
            Func<AbsolutePath, bool> fileExists,
            out AbsolutePath runtimeConfigFile,
            out string failure)
        {
            runtimeConfigFile = AbsolutePath.Invalid;
            failure = string.Empty;
            var searchLocations = msBuildSearchLocations.ToList();

            if (searchLocations.Count == 0)
            {
                // Preserve MSBuildLocator's default discovery when no toolset was explicitly selected.
                runtimeConfigFile = defaultRuntimeConfigFile;
            }
            else
            {
                foreach (AbsolutePath location in searchLocations)
                {
                    if (fileExists(location.Combine(pathTable, "MSBuild.dll")))
                    {
                        runtimeConfigFile = location.Combine(pathTable, "MSBuild.runtimeconfig.json");
                        break;
                    }
                }
            }

            if (!runtimeConfigFile.IsValid)
            {
                failure = $"Cannot find MSBuild.dll in the configured DotNetCore MSBuild search locations: [{string.Join(", ", searchLocations.Select(path => path.ToString(pathTable)))}].";
                return false;
            }

            if (!fileExists(runtimeConfigFile))
            {
                failure = $"Cannot find the runtime configuration '{runtimeConfigFile.ToString(pathTable)}' required to launch the DotNetCore MSBuild graph builder.";
                return false;
            }

            return true;
        }

        internal static string GetGraphConstructionToolArguments(
            bool useDotNetCore,
            string graphConstructionToolPath,
            string responseFilePath,
            string runtimeConfigFilePath) =>
            useDotNetCore
                ? I($"exec --runtimeconfig \"{runtimeConfigFilePath}\" \"{graphConstructionToolPath}\" \"{responseFilePath}\"")
                : I($"\"{responseFilePath}\"");

        private Task<SandboxedProcessResult> RunMsBuildGraphBuilderAsync(
            AbsolutePath responseFile,
            IEnumerable<AbsolutePath> projectEntryPoints,
            AbsolutePath outputFile,
            IEnumerable<AbsolutePath> msBuildSearchLocations,
            AbsolutePath dotnetExeLocation,
            AbsolutePath runtimeConfigFile,
            BuildParameters.IBuildParameters buildParameters)
        {
            Contract.Assert(!ResolverSettings.ShouldRunDotNetCoreMSBuild() || dotnetExeLocation.IsValid);
            Contract.Assert(!ResolverSettings.ShouldRunDotNetCoreMSBuild() || runtimeConfigFile.IsValid);

            AbsolutePath toolDirectory = Configuration.Layout.BuildEngineDirectory.Combine(Context.PathTable, RelativePathToGraphConstructionTool).GetParent(Context.PathTable);
            string outputDirectory = outputFile.GetParent(Context.PathTable).ToString(Context.PathTable);
            string outputFileString = outputFile.ToString(Context.PathTable);
            IReadOnlyCollection<string> entryPointTargets = ResolverSettings.InitialTargets ?? CollectionUtilities.EmptyArray<string>();

            var requestedQualifiers = Host.QualifiersToEvaluate.Select(qualifierId => MsBuildResolverUtils.CreateQualifierAsGlobalProperties(qualifierId, Context)).ToList();

            var arguments = new MSBuildGraphBuilderArguments(
                projectEntryPoints.Select(entryPoint => entryPoint.ToString(Context.PathTable)).ToList(),
                outputFileString,
                new GlobalProperties(ResolverSettings.GlobalProperties ?? CollectionUtilities.EmptyDictionary<string, string>()),
                msBuildSearchLocations.Select(location => location.ToString(Context.PathTable)).ToList(),
                entryPointTargets,
                requestedQualifiers,
                ResolverSettings.AllowProjectsToNotSpecifyTargetProtocol == true,
                ResolverSettings.ShouldRunDotNetCoreMSBuild(),
                ResolverSettings.UseLegacyProjectIsolation == true);

            var responseFilePath = responseFile.ToString(Context.PathTable);
            SerializeResponseFile(responseFilePath, arguments);

            string graphConstructionToolPath = Configuration.Layout.BuildEngineDirectory.Combine(Context.PathTable, RelativePathToGraphConstructionTool).ToString(Context.PathTable);
            bool useDotNetCore = ResolverSettings.ShouldRunDotNetCoreMSBuild();
            string pathToTool = useDotNetCore ? dotnetExeLocation.ToString(Context.PathTable) : graphConstructionToolPath;
            string toolArguments = GetGraphConstructionToolArguments(
                useDotNetCore,
                graphConstructionToolPath,
                responseFilePath,
                useDotNetCore ? runtimeConfigFile.ToString(Context.PathTable) : null);

            Tracing.Logger.Log.LaunchingGraphConstructionTool(Context.LoggingContext, ResolverSettings.Location(Context.PathTable), arguments.ToString(), pathToTool);

            // Just being defensive, make sure there is not an old output file lingering around
            File.Delete(outputFileString);

            return FrontEndUtilities.RunSandboxedToolAsync(
                Context,
                pathToTool,
                buildStorageDirectory: outputDirectory,
                fileAccessManifest: GenerateFileAccessManifest(toolDirectory, outputFile),
                arguments: toolArguments,
                workingDirectory: Configuration.Layout.SourceDirectory.ToString(Context.PathTable),
                description: "MsBuild graph builder",
                buildParameters,
                beforeLaunch: () => ConnectToServerPipeAndLogProgress(outputFileString),
                useEBPFLinuxSandbox: Configuration.Sandbox.EnableEBPFLinuxSandbox,
                ebpfRingBufferSizeMultiplier: Configuration.Sandbox.EBPFRingBufferSizeMultiplier,
                sandboxKind: Configuration.Sandbox.UnsafeSandboxConfiguration.SandboxKind);
        }

        private void SerializeResponseFile(string responseFile, MSBuildGraphBuilderArguments arguments)
        {
            var serializer = JsonSerializer.Create(ProjectGraphSerializationSettings.Settings);
            using (var sw = new StreamWriter(responseFile))
            using (var writer = new JsonTextWriter(sw))
            {
                serializer.Serialize(sw, arguments);
            }
        }

        private void ConnectToServerPipeAndLogProgress(string outputFileString)
        {
            // We start a dedicated thread that listens to the graph construction progress process pipe and redirects all messages
            // to BuildXL logging. The thread terminates then the pip is closed or the user requests a cancellation.
            Analysis.IgnoreResult(
                Task.Factory.StartNew(
                        () =>
                        {
                            try
                            {
                                // The name of the pipe is the filename of the output file
                                using (var pipeClient = new NamedPipeClientStream(
                                    ".",
                                    Path.GetFileName(outputFileString),
                                    PipeDirection.In,
                                    PipeOptions.Asynchronous))
                                using (var reader = new StreamReader(pipeClient, Encoding.UTF8))
                                {
                                    // Let's give the client a 5 second timeout to connect to the graph construction process
                                    pipeClient.Connect(5000);
                                    // We try to read from the pipe while the stream is not flagged to be finished and there is
                                    // no user cancellation
                                    while (!Context.CancellationToken.IsCancellationRequested && !reader.EndOfStream)
                                    {
                                        var line = reader.ReadLine();
                                        if (line != null)
                                        {
                                            Tracing.Logger.Log.ReportGraphConstructionProgress(Context.LoggingContext, line);
                                        }
                                    }
                                }
                            }
                            // In case of a timeout or an unexpected exception, we just log warnings. This only prevents
                            // progress to be reported, but the graph construction process itself may continue to run
                            catch (TimeoutException)
                            {
                                Tracing.Logger.Log.CannotGetProgressFromGraphConstructionDueToTimeout(Context.LoggingContext);
                            }
                            catch (Exception ex) when (ex is IOException || ex is ArgumentException)
                            {
                                Tracing.Logger.Log.CannotGetProgressFromGraphConstructionDueToUnexpectedException(Context.LoggingContext, ex.Message);
                            }
                        }
                    )
                );
        }

        private FileAccessManifest GenerateFileAccessManifest(AbsolutePath toolDirectory, AbsolutePath outputFile)
        {
            // We make no attempt at understanding what the graph generation process is going to do
            // We just configure the manifest to not fail on unexpected accesses, so they can be collected
            // later if needed
            var fileAccessManifest = new FileAccessManifest(Context.PathTable)
            {
                FailUnexpectedFileAccesses = false,
                ReportFileAccesses = true,
                MonitorNtCreateFile = true,
                MonitorZwCreateOpenQueryFile = true,
                MonitorChildProcesses = true,
            };

            // The following folders only exist on Windows.
            if (OperatingSystemHelper.IsWindowsOS) {
                fileAccessManifest.AddScope(
                    AbsolutePath.Create(Context.PathTable, SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.Windows)),
                    FileAccessPolicy.MaskAll,
                    FileAccessPolicy.AllowAllButSymlinkCreation);
            
                fileAccessManifest.AddScope(
                    AbsolutePath.Create(Context.PathTable, SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.InternetCache)),
                    FileAccessPolicy.MaskAll,
                    FileAccessPolicy.AllowAllButSymlinkCreation);

                fileAccessManifest.AddScope(
                    AbsolutePath.Create(Context.PathTable, SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.History)),
                    FileAccessPolicy.MaskAll,
                    FileAccessPolicy.AllowAllButSymlinkCreation);
            }
            
            fileAccessManifest.AddScope(toolDirectory, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadAlways);
            fileAccessManifest.AddPath(outputFile, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowWrite);

            return fileAccessManifest;
        }
    }
}
