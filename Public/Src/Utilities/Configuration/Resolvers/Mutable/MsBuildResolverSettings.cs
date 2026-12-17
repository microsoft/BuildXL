// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BuildXL.Utilities.Configuration.Resolvers;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <summary>
    /// Resolver settings for the MSBuild front-end.
    /// </summary>
    public class MsBuildResolverSettings : ResolverSettings, IMsBuildResolverSettings
    {
        private AbsolutePath m_rootTraversal;

        /// <nodoc/>
        public MsBuildResolverSettings()
        {
            // We allow the source directory to be writable by default
            AllowWritableSourceDirectory = true;
            // We want changes under program files to be tracked
        }

        /// <nodoc/>
        public MsBuildResolverSettings(
            IMsBuildResolverSettings resolverSettings,
            PathRemapper pathRemapper)
            : base(resolverSettings, pathRemapper)
        {
            Root = pathRemapper.Remap(resolverSettings.Root);
            RootTraversal = pathRemapper.Remap(resolverSettings.RootTraversal);
            ModuleName = resolverSettings.ModuleName;
            AdditionalOutputDirectories = pathRemapper.Remap(resolverSettings.AdditionalOutputDirectories);
            UntrackedDirectoryScopes = pathRemapper.Remap(resolverSettings.UntrackedDirectoryScopes);
            UntrackedFiles = pathRemapper.Remap(resolverSettings.UntrackedFiles);
            UntrackedDirectories = pathRemapper.Remap(resolverSettings.UntrackedDirectories);
            UntrackedGlobalDirectoryScopes = pathRemapper.Remap(resolverSettings.UntrackedGlobalDirectoryScopes);
            MsBuildSearchLocations = resolverSettings.MsBuildSearchLocations == null ? null : pathRemapper.Remap(resolverSettings.MsBuildSearchLocations);
            FileNameEntryPoints = pathRemapper.Remap(resolverSettings.FileNameEntryPoints);
            InitialTargets = resolverSettings.InitialTargets;
            Environment = pathRemapper.Remap(resolverSettings.Environment);
            GlobalProperties = resolverSettings.GlobalProperties;
            LogVerbosity = resolverSettings.LogVerbosity;
            EnableAzureDevOpsTestResultsPublishing = resolverSettings.EnableAzureDevOpsTestResultsPublishing;
            EnableBinLogTracing = resolverSettings.EnableBinLogTracing;
            EnableEngineTracing = resolverSettings.EnableEngineTracing;
            KeepProjectGraphFile = resolverSettings.KeepProjectGraphFile;
            EnableTransitiveProjectReferences = resolverSettings.EnableTransitiveProjectReferences;
            UseLegacyProjectIsolation = resolverSettings.UseLegacyProjectIsolation;
            DoubleWritePolicy = resolverSettings.DoubleWritePolicy;
            AllowProjectsToNotSpecifyTargetProtocol = resolverSettings.AllowProjectsToNotSpecifyTargetProtocol;
            MsBuildRuntime = resolverSettings.MsBuildRuntime;
            DotNetSearchLocations = resolverSettings.DotNetSearchLocations == null ? null : pathRemapper.Remap(resolverSettings.DotNetSearchLocations);
            UseManagedSharedCompilation = resolverSettings.UseManagedSharedCompilation;
            ChildProcessesToBreakawayFromSandbox = pathRemapper.Remap(resolverSettings.ChildProcessesToBreakawayFromSandbox);
            AllowedSurvivingChildProcesses = pathRemapper.Remap(resolverSettings.AllowedSurvivingChildProcesses);
            EnableProjectGraphVerboseLogging = resolverSettings.EnableProjectGraphVerboseLogging;
            Exports = resolverSettings.Exports?.Select(export => export == null ? null : new MsBuildExport(export, pathRemapper)).ToList();
            AdditionalDependencies = resolverSettings.AdditionalDependencies?.Select(additionalDependency => new MsBuildDependency(additionalDependency, pathRemapper)).ToList();
        }

        /// <inheritdoc/>
        public AbsolutePath Root { get; set; }

        /// <inheritdoc/>
        public AbsolutePath RootTraversal
        {
            // If RootTraversal is not set, we use the value of Root
            get => m_rootTraversal != AbsolutePath.Invalid ? m_rootTraversal : Root;
            set => m_rootTraversal = value;
        }

        /// <inheritdoc/>
        public string ModuleName { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<AbsolutePath, RelativePath>> AdditionalOutputDirectories { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<DirectoryArtifact, RelativePath>> UntrackedDirectoryScopes { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<FileArtifact> UntrackedFiles { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<DirectoryArtifact, RelativePath>> UntrackedDirectories { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DirectoryArtifact> MsBuildSearchLocations { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<RelativePath> FileNameEntryPoints { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<string> InitialTargets { get; set; }

        /// <inheritdoc/>
        public IReadOnlyDictionary<string, EnvironmentData> Environment { get; set; }

        /// <inheritdoc/>
        public IReadOnlyDictionary<string, string> GlobalProperties { get; set; }

        /// <inheritdoc/>
        public string LogVerbosity { get; set; }

        /// <inheritdoc/>
        public bool? EnableAzureDevOpsTestResultsPublishing { get; set; }

        /// <inheritdoc/>
        public bool? EnableBinLogTracing { get; set; }

        /// <inheritdoc/>
        public bool? EnableEngineTracing { get; set; }

        /// <inheritdoc/>
        public bool? KeepProjectGraphFile { get; set; }

        /// <inheritdoc/>
        public bool? EnableTransitiveProjectReferences { get; set; }

        /// <inheritdoc/>
        public bool? UseLegacyProjectIsolation { get; set; }

        /// <inheritdoc/>
        public RewritePolicy? DoubleWritePolicy { get; set; }

        /// <inheritdoc/>
        public bool? AllowProjectsToNotSpecifyTargetProtocol { get; set; }

        /// <inheritdoc/>
        public string MsBuildRuntime { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DirectoryArtifact> DotNetSearchLocations { get; set; }

        /// <inheritdoc/>
        public bool? UseManagedSharedCompilation { get; set; }

        /// <inheritdoc />
        public IReadOnlyList<RelativePath> UntrackedGlobalDirectoryScopes { get; set; }

        /// <inheritdoc />
        public IReadOnlyList<DiscriminatingUnion<PathAtom, IBreakawayChildProcess>> ChildProcessesToBreakawayFromSandbox { get; set; }

        /// <inheritdoc />
        public IReadOnlyList<PathAtom> AllowedSurvivingChildProcesses { get; set; }

        /// <inheritdoc />
        public bool? EnableProjectGraphVerboseLogging { get; set; }

        /// <inheritdoc />
        public IReadOnlyList<IMsBuildExport> Exports { get; set; }

        /// <inheritdoc />
        public IReadOnlyList<IMsBuildDependency> AdditionalDependencies { get; set; }
    }
}
