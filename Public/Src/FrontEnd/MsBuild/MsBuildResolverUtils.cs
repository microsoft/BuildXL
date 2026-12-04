// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Linq;
using BuildXL.FrontEnd.MsBuild.Serialization;
using BuildXL.FrontEnd.Sdk;
using BuildXL.Utilities.Core;

namespace BuildXL.FrontEnd.MsBuild
{
    /// <nodoc/>
    public class MsBuildResolverUtils
    {
        /// <summary>
        /// Encodes a qualifier as MSBuild global properties
        /// </summary>
        public static GlobalProperties CreateQualifierAsGlobalProperties(QualifierId qualifierId, FrontEndContext context, bool injectGraphBuildProperty = false)
        {
            var stringTable = context.StringTable;
            var qualifier = context.QualifierTable.GetQualifier(qualifierId);
            var dictionary = qualifier.Keys.ToDictionary(
                    key => key.ToString(stringTable),
                    key =>
                    {
                        qualifier.TryGetValue(stringTable, key, out StringId value);
                        return value.ToString(stringTable);
                    });

            if (injectGraphBuildProperty)
            {
                dictionary[PipConstructor.s_isGraphBuildProperty] = "true";
            }

            return new GlobalProperties(dictionary);
        }

        /// <summary>
        /// Creates a qualifier ID from the given global properties.
        /// </summary>
        public static QualifierId CreateQualifierIdFromGlobalProperties(GlobalProperties globalProperties, FrontEndContext context, bool removeGraphBuildProperty = false)
        {
            var qualifierTable = context.QualifierTable;
            return qualifierTable.CreateQualifier(
                globalProperties
                    .Where(kv => !removeGraphBuildProperty || kv.Key != PipConstructor.s_isGraphBuildProperty)
                    .Select(kvp => new Tuple<string, string>(kvp.Key, kvp.Value))
                    .ToArray());
        }

        /// <summary>
        /// Returns the name of a project, which is the file name of the project without its extension
        /// </summary>
        public static string GetProjectName(AbsolutePath projectPath, PathTable pathTable)
        {
            return projectPath.GetName(pathTable).RemoveExtension(pathTable.StringTable).ToString(pathTable.StringTable);
        }

        /// <summary>
        /// Returns the path of a project relative to <paramref name="root"/> using '/' as the path separator.
        /// Projects that are not under <paramref name="root"/> are identified by their full path.
        /// </summary>
        public static string GetRelativeProjectPath(AbsolutePath root, AbsolutePath projectPath, PathTable pathTable)
        {
            return root.TryGetRelative(pathTable, projectPath, out RelativePath relativePath)
                ? relativePath.ToString(pathTable.StringTable, PathFormat.Script)
                : projectPath.ToString(pathTable, PathFormat.Script);
        }
    }
}
