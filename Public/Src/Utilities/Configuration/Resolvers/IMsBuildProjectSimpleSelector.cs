// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;

namespace BuildXL.Utilities.Configuration
{
    /// <summary>
    /// Selects the instances of the MSBuild projects with a given name that execute any of the given targets
    /// </summary>
    public interface IMsBuildProjectSimpleSelector
    {
        /// <summary>
        /// The name of the project, that is, the file name of the project without its extension. The comparison is case insensitive
        /// </summary>
        string ProjectName { get; }

        /// <summary>
        /// A project instance is selected when it executes any of these targets. The comparison is case insensitive
        /// </summary>
        IReadOnlyList<string> Targets { get; }
    }
}
