// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BuildXL.Utilities.Configuration.Resolvers;
using BuildXL.Utilities.Configuration.Resolvers.Mutable;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <summary>
    /// Resolver settings for a JavaScript-based front-end.
    /// </summary>
    public class JavaScriptResolverSettings : UntrackingResolverSettings, IJavaScriptResolverSettings
    {
        /// <nodoc/>
        public JavaScriptResolverSettings()
        {
            // We allow the source directory to be writable by default
            AllowWritableSourceDirectory = true;
            // Request full reparse point resolution for all JS based resolvers
            RequestFullReparsePointResolving = true;
        }

        /// <nodoc/>
        public JavaScriptResolverSettings(
            IJavaScriptResolverSettings resolverSettings,
            PathRemapper pathRemapper)
            : base(resolverSettings, resolverSettings, pathRemapper)
        {
            Root = pathRemapper.Remap(resolverSettings.Root);
            ModuleName = resolverSettings.ModuleName;
            Environment = pathRemapper.Remap(resolverSettings.Environment);
            KeepProjectGraphFile = resolverSettings.KeepProjectGraphFile;
            NodeExeLocation = pathRemapper.Remap(resolverSettings.NodeExeLocation);
            AdditionalOutputDirectories = pathRemapper.Remap(resolverSettings.AdditionalOutputDirectories);
            Execute = resolverSettings.Execute;
            CustomCommands = resolverSettings.CustomCommands?.Select(customCommand => customCommand == null ? null : new ExtraArgumentsJavaScript(customCommand, pathRemapper)).ToList();
            Exports = resolverSettings.Exports?.Select(export => export == null ? null : new JavaScriptExport(export, pathRemapper)).ToList();
            WritingToStandardErrorFailsExecution = resolverSettings.WritingToStandardErrorFailsExecution;
            DoubleWritePolicy = resolverSettings.DoubleWritePolicy;
            CustomScheduling = resolverSettings.CustomScheduling;
            CustomScripts = resolverSettings.CustomScripts;
            SuccessExitCodes = resolverSettings.SuccessExitCodes;
            RetryExitCodes = resolverSettings.RetryExitCodes;
            ProcessRetries = resolverSettings.ProcessRetries;
            UncacheableExitCodes = resolverSettings.UncacheableExitCodes;
            AdditionalDependencies = resolverSettings.AdditionalDependencies?.Select(additionalDependency => new JavaScriptDependency(additionalDependency, pathRemapper))?.ToList();
            NestedProcessTerminationTimeoutMs = resolverSettings.NestedProcessTerminationTimeoutMs;
            EnforceSourceReadsUnderPackageRoots = resolverSettings.EnforceSourceReadsUnderPackageRoots;
            AdditionalSourceReadsScopes = resolverSettings.AdditionalSourceReadsScopes?.Select(scope => scope?.GetValue() switch
            {
                DirectoryArtifact directory => new DiscriminatingUnion<DirectoryArtifact, string, IJavaScriptScopeWithSelector>(pathRemapper.Remap(directory)),
                IJavaScriptScopeWithSelector scopeWithSelector => new DiscriminatingUnion<DirectoryArtifact, string, IJavaScriptScopeWithSelector>(new JavaScriptScopeWithSelector(scopeWithSelector, pathRemapper)),
                _ => scope,
            }).ToList();
            BlockWritesUnderNodeModules = resolverSettings.BlockWritesUnderNodeModules;
            Timeouts = resolverSettings.Timeouts;
            ErrorRegex = resolverSettings.ErrorRegex;
            WarningRegex = resolverSettings.WarningRegex;
            RetryAttemptEnvironmentVariable = resolverSettings.RetryAttemptEnvironmentVariable;
            EnableProjectGraphVerboseLogging = resolverSettings.EnableProjectGraphVerboseLogging;
        }

        /// <inheritdoc/>
        public AbsolutePath Root { get; set; }

        /// <inheritdoc/>
        public string ModuleName { get; set; }

        /// <inheritdoc/>
        public IReadOnlyDictionary<string, EnvironmentData> Environment { get; set; }

        /// <inheritdoc/>
        public bool? KeepProjectGraphFile { get; set; }

        /// <inheritdoc/>
        public DiscriminatingUnion<FileArtifact, IReadOnlyList<DirectoryArtifact>> NodeExeLocation { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<AbsolutePath, RelativePath>> AdditionalOutputDirectories { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<string, IJavaScriptCommand, IJavaScriptCommandGroupWithDependencies, IJavaScriptCommandGroup>> Execute { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<IExtraArgumentsJavaScript> CustomCommands { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<IJavaScriptExport> Exports { get; set; }

        /// <inheritdoc/>
        public bool? WritingToStandardErrorFailsExecution { get; set; }

        /// <inheritdoc/>
        public bool? BlockWritesUnderNodeModules { get; set; }

        /// <inheritdoc />
        public RewritePolicy? DoubleWritePolicy { get; set; }

        /// <inheritdoc />
        public ICustomSchedulingCallback CustomScheduling { get; set; }

        /// <inheritdoc />
        public object CustomScripts { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<int> SuccessExitCodes { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<int> RetryExitCodes { get; set; }

        /// <inheritdoc/>
        public int? ProcessRetries { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<IJavaScriptDependency> AdditionalDependencies { get; set; }

        /// <inheritdoc/>
        public int? NestedProcessTerminationTimeoutMs { get; set; }

        /// <inheritdoc/>
        public bool? EnforceSourceReadsUnderPackageRoots { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<DirectoryArtifact, string, IJavaScriptScopeWithSelector>> AdditionalSourceReadsScopes { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<int> UncacheableExitCodes { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<IJavaScriptProjectTimeout> Timeouts { get; set; }

        /// <inheritdoc/>
        public string WarningRegex { get; set; }

        /// <inheritdoc/>
        public string ErrorRegex { get; set; }

        /// <inheritdoc/>
        public string RetryAttemptEnvironmentVariable { get; set; }

        /// <inheritdoc/>
        public bool? EnableProjectGraphVerboseLogging { get; set; }
}
}
