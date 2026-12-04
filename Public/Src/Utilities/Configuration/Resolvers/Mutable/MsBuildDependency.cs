// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <inheritdoc/>
    public class MsBuildDependency : IMsBuildDependency
    {
        /// <nodoc />
        public MsBuildDependency()
        { }

        /// <nodoc />
        public MsBuildDependency(IMsBuildDependency template, PathRemapper pathRemapper)
        {
            Dependencies = template.Dependencies?.Select(dependency => Remap(dependency, pathRemapper)).ToList();
            Dependents = template.Dependents;
        }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<ILazyEval, FileArtifact, DirectoryArtifact>> Dependencies { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<string, IMsBuildProjectSimpleSelector, IMsBuildProjectRegexSelector>> Dependents { get; set; }

        private static DiscriminatingUnion<ILazyEval, FileArtifact, DirectoryArtifact> Remap(
            DiscriminatingUnion<ILazyEval, FileArtifact, DirectoryArtifact> dependency,
            PathRemapper pathRemapper)
        {
            switch (dependency?.GetValue())
            {
                case FileArtifact fileArtifact:
                    return new DiscriminatingUnion<ILazyEval, FileArtifact, DirectoryArtifact>(pathRemapper.Remap(fileArtifact));
                case DirectoryArtifact directoryArtifact:
                    return new DiscriminatingUnion<ILazyEval, FileArtifact, DirectoryArtifact>(pathRemapper.Remap(directoryArtifact));
                default:
                    return dependency;
            }
        }
    }
}
