// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <inheritdoc/>
    public class ExtraArgumentsJavaScript : IExtraArgumentsJavaScript
    {
        /// <nodoc />
        public ExtraArgumentsJavaScript()
        {}

        /// <nodoc />
        public ExtraArgumentsJavaScript(IExtraArgumentsJavaScript template, PathRemapper pathRemapper)
        {
            Command = template.Command;
            ExtraArguments = template.ExtraArguments?.GetValue() switch
            {
                JavaScriptArgument argument => new(pathRemapper.Remap(argument)),
                IReadOnlyList<JavaScriptArgument> arguments => new(arguments.Select(pathRemapper.Remap).ToList()),
                _ => template.ExtraArguments,
            };
        }
        /// <inheritdoc/>
        public string Command { get; set; }

        /// <inheritdoc/>
        public DiscriminatingUnion<JavaScriptArgument, IReadOnlyList<JavaScriptArgument>> ExtraArguments { get; set; }
    }
}
