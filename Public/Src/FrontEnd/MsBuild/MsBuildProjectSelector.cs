// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Linq;
using System.Text.RegularExpressions;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Core;
using ProjectWithPredictions = BuildXL.FrontEnd.MsBuild.Serialization.ProjectWithPredictions<BuildXL.Utilities.Core.AbsolutePath>;

namespace BuildXL.FrontEnd.MsBuild
{
    /// <summary>
    /// Provides facilities for selecting MSBuild project instances based on their name, their path and the targets they execute
    /// </summary>
    internal sealed class MsBuildProjectSelector
    {
        // Per instance, so compiled regular expressions go away with the selector after graph construction
        private readonly ConcurrentDictionary<string, Regex> m_regexCache = new();

        private readonly struct SelectableProject
        {
            public SelectableProject(ProjectWithPredictions project, string name, string relativePath)
            {
                Project = project;
                Name = name;
                RelativePath = relativePath;
            }

            public ProjectWithPredictions Project { get; }

            public string Name { get; }

            public string RelativePath { get; }
        }

        private readonly List<SelectableProject> m_projects;

        /// <summary>
        /// Map from project name to all the project instances with that name
        /// Speeds up searches by name, which are the most common ones
        /// </summary>
        private readonly Dictionary<string, List<SelectableProject>> m_nameToProjects = new(StringComparer.OrdinalIgnoreCase);

        /// <nodoc/>
        public MsBuildProjectSelector(IEnumerable<ProjectWithPredictions> allProjects, AbsolutePath root, PathTable pathTable)
        {
            Contract.RequiresNotNull(allProjects);
            Contract.RequiresNotNull(pathTable);

            m_projects = allProjects
                .Select(project => new SelectableProject(
                    project,
                    MsBuildResolverUtils.GetProjectName(project.FullPath, pathTable),
                    MsBuildResolverUtils.GetRelativeProjectPath(root, project.FullPath, pathTable)))
                .ToList();

            foreach (var project in m_projects)
            {
                if (!m_nameToProjects.TryGetValue(project.Name, out var sameName))
                {
                    sameName = new List<SelectableProject>();
                    m_nameToProjects.Add(project.Name, sameName);
                }

                sameName.Add(project);
            }
        }

        /// <summary>
        /// Validates that the given pattern is a well-formed regular expression
        /// </summary>
        public static bool TryValidateRegex(string pattern, out string failure)
        {
            try
            {
                CreateRegex(pattern);
                failure = string.Empty;
                return true;
            }
            catch (ArgumentException e)
            {
                failure = e.Message;
                return false;
            }
        }

        /// <summary>
        /// Returns all the project instances that the actual selector in the discriminating union specifies
        /// </summary>
        public bool TryGetMatches(
            DiscriminatingUnion<string, IMsBuildProjectSimpleSelector, IMsBuildProjectRegexSelector> selector,
            out IReadOnlyList<ProjectWithPredictions> matches,
            out string failure)
        {
            failure = string.Empty;
            try
            {
                switch (selector.GetValue())
                {
                    case string projectName:
                        // Only the name needs to match
                        matches = GetProjectsByName(projectName).Select(candidate => candidate.Project).ToList();
                        return true;
                    case IMsBuildProjectSimpleSelector simpleSelector:
                        // Match name and targets
                        matches = GetProjectsByName(simpleSelector.ProjectName)
                            .Where(candidate => IsTargetMatch(simpleSelector, candidate.Project))
                            .Select(candidate => candidate.Project)
                            .ToList();
                        return true;
                    case IMsBuildProjectRegexSelector regexSelector:
                    {
                        // Every specified regular expression has to match
                        var nameRegex = string.IsNullOrEmpty(regexSelector.ProjectNameRegex) ? null : GetRegex(regexSelector.ProjectNameRegex);
                        var pathRegex = string.IsNullOrEmpty(regexSelector.ProjectPathRegex) ? null : GetRegex(regexSelector.ProjectPathRegex);
                        var targetRegex = string.IsNullOrEmpty(regexSelector.TargetRegex) ? null : GetRegex(regexSelector.TargetRegex);

                        matches = m_projects
                            .Where(candidate =>
                                (nameRegex == null || nameRegex.IsMatch(candidate.Name)) &&
                                (pathRegex == null || pathRegex.IsMatch(candidate.RelativePath)) &&
                                (targetRegex == null || candidate.Project.PredictedTargetsToExecute.Targets.Any(target => targetRegex.IsMatch(target))))
                            .Select(candidate => candidate.Project)
                            .ToList();
                        return true;
                    }
                    default:
                        Contract.Assert(false, $"Unexpected type {selector.GetValue().GetType()}");
                        matches = Array.Empty<ProjectWithPredictions>();
                        return false;
                }
            }
            catch (ArgumentException e)
            {
                matches = Array.Empty<ProjectWithPredictions>();
                failure = e.Message;
                return false;
            }
        }

        private IReadOnlyList<SelectableProject> GetProjectsByName(string projectName)
        {
            if (projectName != null && m_nameToProjects.TryGetValue(projectName, out var projects))
            {
                return projects;
            }

            return Array.Empty<SelectableProject>();
        }

        /// <summary>
        /// Returns true if the project instance executes any of the targets in the selector
        /// </summary>
        private static bool IsTargetMatch(IMsBuildProjectSimpleSelector simpleSelector, ProjectWithPredictions project)
        {
            return simpleSelector.Targets == null ||
                project.PredictedTargetsToExecute.Targets.Any(target => simpleSelector.Targets.Contains(target, StringComparer.OrdinalIgnoreCase));
        }

        private Regex GetRegex(string pattern) => m_regexCache.GetOrAdd(pattern, CreateRegex);

        private static Regex CreateRegex(string pattern)
        {
            // Case insensitive, like name selectors, since MSBuild project names, paths (on Windows) and targets are case insensitive
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
