// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration
{
    /// <summary>
    /// An MsBuildDependency configures all dependents to depend on all specified dependencies
    /// </summary>
    public interface IMsBuildDependency
    {
        /// <summary>
        /// The <see cref="ILazyEval"/> component represents either a FileArtifact or a StaticDirectory (see DScript definition Public\Sdk\Public\Prelude\Prelude.Configuration.Resolvers.dsc)
        /// </summary>
        IReadOnlyList<DiscriminatingUnion<ILazyEval, FileArtifact, DirectoryArtifact>> Dependencies { get; }

        /// <summary>
        /// The projects that get <see cref="Dependencies"/> as inputs
        /// </summary>
        IReadOnlyList<DiscriminatingUnion<string, IMsBuildProjectSimpleSelector, IMsBuildProjectRegexSelector>> Dependents { get; }
    }
}
