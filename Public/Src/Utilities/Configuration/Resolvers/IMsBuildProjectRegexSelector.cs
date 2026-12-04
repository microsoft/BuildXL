// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BuildXL.Utilities.Configuration
{
    /// <summary>
    /// Selects a set of MSBuild project instances using regular expressions for the project name, the project path and the executed targets
    /// </summary>
    /// <remarks>
    /// At least one of <see cref="ProjectNameRegex"/> and <see cref="ProjectPathRegex"/> must be specified. When several regular expressions
    /// are specified, a project instance is selected only if all of them match. Regular expressions are matched case insensitively.
    /// </remarks>
    public interface IMsBuildProjectRegexSelector
    {
        /// <summary>
        /// Regular expression matched against the project name, that is, the file name of the project without its extension
        /// </summary>
        string ProjectNameRegex { get; }

        /// <summary>
        /// Regular expression matched against the path of the project file relative to the root traversal of the resolver (which defaults to its root), using '/' as the path separator
        /// </summary>
        string ProjectPathRegex { get; }

        /// <summary>
        /// Regular expression that has to match at least one of the targets executed by the project instance. If not specified, all targets are accepted
        /// </summary>
        string TargetRegex { get; }
    }
}
