// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <inheritdoc/>
    public class MsBuildProjectRegexSelector : IMsBuildProjectRegexSelector
    {
        /// <nodoc />
        public MsBuildProjectRegexSelector()
        {
        }

        /// <nodoc />
        public MsBuildProjectRegexSelector(IMsBuildProjectRegexSelector template)
        {
            ProjectNameRegex = template.ProjectNameRegex;
            ProjectPathRegex = template.ProjectPathRegex;
            TargetRegex = template.TargetRegex;
        }

        /// <inheritdoc/>
        public string ProjectNameRegex { get; set; }

        /// <inheritdoc/>
        public string ProjectPathRegex { get; set; }

        /// <inheritdoc/>
        public string TargetRegex { get; set; }

        /// <inheritdoc/>
        public override string ToString() => $"Project name regex '{ProjectNameRegex}', project path regex '{ProjectPathRegex}' and target regex '{TargetRegex}'";
    }
}
