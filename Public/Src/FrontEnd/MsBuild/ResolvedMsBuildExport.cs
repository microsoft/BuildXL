// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using BuildXL.Utilities.Core;
using ProjectWithPredictions = BuildXL.FrontEnd.MsBuild.Serialization.ProjectWithPredictions<BuildXL.Utilities.Core.AbsolutePath>;

namespace BuildXL.FrontEnd.MsBuild
{
    /// <summary>
    /// A value that is exposed to other resolvers to consume
    /// </summary>
    public readonly struct ResolvedMsBuildExport
    {
        /// <nodoc/>
        public ResolvedMsBuildExport(FullSymbol fullSymbol, IReadOnlyList<ProjectWithPredictions> exportedProjects)
        {
            Contract.RequiresNotNull(exportedProjects);

            FullSymbol = fullSymbol;
            ExportedProjects = exportedProjects;
        }

        /// <summary>
        /// Symbol to be exposed to other resolvers
        /// </summary>
        public FullSymbol FullSymbol { get; }

        /// <summary>
        /// The project instances that are part of <see cref="FullSymbol"/>
        /// </summary>
        /// <remarks>
        /// A project instance is identified by its path and global properties, so this collection spans all the qualifiers requested for the build.
        /// </remarks>
        public IReadOnlyList<ProjectWithPredictions> ExportedProjects { get; }
    }
}
