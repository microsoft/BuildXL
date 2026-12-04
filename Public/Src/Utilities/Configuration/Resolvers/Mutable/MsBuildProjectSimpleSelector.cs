// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <inheritdoc/>
    public class MsBuildProjectSimpleSelector : IMsBuildProjectSimpleSelector
    {
        /// <nodoc />
        public MsBuildProjectSimpleSelector()
        {
            ProjectName = string.Empty;
            Targets = new List<string>();
        }

        /// <nodoc />
        public MsBuildProjectSimpleSelector(IMsBuildProjectSimpleSelector template)
        {
            ProjectName = template.ProjectName;
            Targets = template.Targets ?? new List<string>();
        }

        /// <inheritdoc/>
        public string ProjectName { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<string> Targets { get; set; }

        /// <inheritdoc/>
        public override string ToString() => $"Project name '{ProjectName}' with targets in '[{string.Join(",", Targets)}]'";
    }
}
