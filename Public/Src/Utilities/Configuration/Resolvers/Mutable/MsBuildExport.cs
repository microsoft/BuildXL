// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <inheritdoc/>
    public class MsBuildExport : IMsBuildExport
    {
        /// <nodoc />
        public MsBuildExport()
        {
        }

        /// <nodoc />
        public MsBuildExport(IMsBuildExport template, PathRemapper pathRemapper)
        {
            SymbolName = pathRemapper.Remap(template.SymbolName);
            Content = template.Content;
            AllowEmpty = template.AllowEmpty;
        }

        /// <inheritdoc/>
        public FullSymbol SymbolName { get; set; }

        /// <inheritdoc/>
        public IReadOnlyList<DiscriminatingUnion<string, IMsBuildProjectSimpleSelector, IMsBuildProjectRegexSelector>> Content { get; set; }

        /// <inheritdoc/>
        public bool? AllowEmpty { get; set; }
    }
}
