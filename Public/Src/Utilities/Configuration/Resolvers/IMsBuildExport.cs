// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration
{
    /// <summary>
    /// A value that the MSBuild resolver exposes to other resolvers.
    /// </summary>
    /// <remarks>
    /// A symbol name must be specified (for now, no namespaces are allowed, just a plain name, e.g. 'outputs').
    /// The resolver exposes a 'symbolName : Map&lt;Path, MsBuildProjectInstance[]&gt;' value. Each key is the path of a project file
    /// and each value contains all the scheduled instances of that project that are selected by <see cref="Content"/>.
    /// A project instance is identified by its path, the qualifier it was scheduled for and its global properties, and it carries
    /// the outputs of the pip that builds it. Since MSBuild distinguishes project instances by their global properties, the exposed value
    /// contains the instances of all the qualifiers requested for the build.
    /// A project can be just a project name, in which case all the instances of the projects with that name are exposed regardless of the targets they
    /// execute, or it can be a <see cref="IMsBuildProjectSimpleSelector"/> or <see cref="IMsBuildProjectRegexSelector"/> where the executed targets
    /// can be specified as well.
    /// </remarks>
    public interface IMsBuildExport
    {
        /// <nodoc/>
        FullSymbol SymbolName { get; }

        /// <nodoc/>
        IReadOnlyList<DiscriminatingUnion<string, IMsBuildProjectSimpleSelector, IMsBuildProjectRegexSelector>> Content { get; }

        /// <summary>
        /// When true, the selectors under <see cref="Content"/> are allowed to not match any project. When false, a selector that doesn't match any project will cause a failure.
        /// </summary>
        /// <remarks>
        /// Defaults to false
        /// </remarks>
        bool? AllowEmpty { get; }
    }
}
