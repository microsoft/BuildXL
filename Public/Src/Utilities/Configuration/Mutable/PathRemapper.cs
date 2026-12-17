// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Linq;
using BuildXL.Utilities.Configuration.Resolvers;
using BuildXL.Utilities.Configuration.Resolvers.Mutable;
using BuildXL.Utilities.Core;

namespace BuildXL.Utilities.Configuration.Mutable
{
    /// <summary>
    /// Class that deals with mapping paths from one pathtable to the other
    /// </summary>
    /// <remarks>
    /// This is needed for updating the configuration object.
    /// In certain cases we load a pathtable from disc and not build a fresh one.
    /// This is not the ideal way to handle this, but it is a quick workaround that keeps us going for now.
    /// </remarks>
    public sealed class PathRemapper
    {
        private readonly PathTable m_oldPathTable;
        private readonly PathTable m_newPathTable;
        private readonly SymbolTable m_oldSymbolTable;
        private readonly SymbolTable m_newSymbolTable;
        private readonly Func<string, string> m_pathStringRemapper;
        private readonly Func<string, string> m_pathAtomStringRemapper;

        /// <summary>
        /// Default constructor which will not remap any paths and just return the ones passed in
        /// </summary>
        public PathRemapper()
        {
        }

        /// <summary>
        /// Constructor in which each path gets mapped from the old path table to the new pathtable.
        /// </summary>
        /// <remarks>
        /// Symbols are remapped only when both symbol tables are provided.
        /// </remarks>
        public PathRemapper(
            PathTable oldPathTable,
            PathTable newPathTable,
            Func<string, string> pathStringRemapper = null,
            Func<string, string> pathAtomStringRemapper = null,
            SymbolTable oldSymbolTable = null,
            SymbolTable newSymbolTable = null)
        {
            Contract.Requires(oldPathTable != null);
            Contract.Requires(newPathTable != null);
            Contract.Requires((oldSymbolTable == null) == (newSymbolTable == null));

            m_oldPathTable = oldPathTable;
            m_newPathTable = newPathTable;
            m_oldSymbolTable = oldSymbolTable;
            m_newSymbolTable = newSymbolTable;

            m_pathStringRemapper = pathStringRemapper;
            m_pathAtomStringRemapper = pathAtomStringRemapper;
        }

        /// <nodoc />
        public FullSymbol Remap(FullSymbol symbol)
        {
            if (m_oldSymbolTable == null || !symbol.IsValid)
            {
                return symbol;
            }

            return FullSymbol.Create(m_newSymbolTable, symbol.ToString(m_oldSymbolTable));
        }

        /// <nodoc />
        public PathAtom Remap(PathAtom pathAtom)
        {
            if (m_oldPathTable == null || !pathAtom.IsValid)
            {
                return pathAtom;
            }

            var pathAtomString = pathAtom.ToString(m_oldPathTable.StringTable);

            if (m_pathAtomStringRemapper != null)
            {
                pathAtomString = m_pathAtomStringRemapper(pathAtomString);
            }

            return PathAtom.Create(m_newPathTable.StringTable, pathAtomString);
        }

        /// <nodoc />
        public RelativePath Remap(RelativePath relativePath)
        {
            if (m_oldPathTable == null || !relativePath.IsValid)
            {
                return relativePath;
            }

            return RelativePath.Create(relativePath.GetAtoms().Select(Remap).ToArray());
        }

        /// <nodoc />
        public AbsolutePath Remap(AbsolutePath path)
        {
            if (m_oldPathTable == null || !path.IsValid)
            {
                return path;
            }

            var pathString = path.ToString(m_oldPathTable);

            if (m_pathStringRemapper != null)
            {
                pathString = m_pathStringRemapper(pathString);
            }

            return AbsolutePath.Create(m_newPathTable, pathString);
        }

        /// <nodoc />
        public AbsolutePath? Remap(AbsolutePath? path)
        {
            return path.HasValue ? (AbsolutePath?)Remap(path.Value) : null;
        }

        /// <nodoc />
        public List<AbsolutePath> Remap(IReadOnlyList<AbsolutePath> paths)
        {
            return m_oldPathTable == null ? new List<AbsolutePath>(paths) : new List<AbsolutePath>(paths.Select(Remap));
        }

        /// <nodoc />
        public List<DirectoryArtifact> Remap(IReadOnlyList<DirectoryArtifact> paths)
        {
            return m_oldPathTable == null ? new List<DirectoryArtifact>(paths) : new List<DirectoryArtifact>(paths.Select(Remap));
        }

        /// <nodoc />
        public List<FileArtifact> Remap(IReadOnlyList<FileArtifact> files)
        {
            return files == null ? null : new List<FileArtifact>(files.Select(Remap));
        }

        /// <nodoc />
        public List<RelativePath> Remap(IReadOnlyList<RelativePath> relativePaths)
        {
            return relativePaths == null ? null : new List<RelativePath>(relativePaths.Select(Remap));
        }

        /// <nodoc />
        public List<PathAtom> Remap(IReadOnlyList<PathAtom> pathAtoms)
        {
            return pathAtoms == null ? null : new List<PathAtom>(pathAtoms.Select(Remap));
        }

        /// <nodoc />
        public List<DiscriminatingUnion<DirectoryArtifact, RelativePath>> Remap(IReadOnlyList<DiscriminatingUnion<DirectoryArtifact, RelativePath>> unions)
        {
            return unions?.Select(union => union?.GetValue() switch
            {
                DirectoryArtifact directory => new DiscriminatingUnion<DirectoryArtifact, RelativePath>(Remap(directory)),
                RelativePath relativePath => new DiscriminatingUnion<DirectoryArtifact, RelativePath>(Remap(relativePath)),
                _ => union,
            }).ToList();
        }

        /// <nodoc />
        public List<DiscriminatingUnion<AbsolutePath, RelativePath>> Remap(IReadOnlyList<DiscriminatingUnion<AbsolutePath, RelativePath>> unions)
        {
            return unions?.Select(union => union?.GetValue() switch
            {
                AbsolutePath path => new DiscriminatingUnion<AbsolutePath, RelativePath>(Remap(path)),
                RelativePath relativePath => new DiscriminatingUnion<AbsolutePath, RelativePath>(Remap(relativePath)),
                _ => union,
            }).ToList();
        }

        /// <nodoc />
        public List<DiscriminatingUnion<PathAtom, IBreakawayChildProcess>> Remap(IReadOnlyList<DiscriminatingUnion<PathAtom, IBreakawayChildProcess>> unions)
        {
            return unions?.Select(union => union?.GetValue() switch
            {
                PathAtom processName => new DiscriminatingUnion<PathAtom, IBreakawayChildProcess>(Remap(processName)),
                IBreakawayChildProcess process => new DiscriminatingUnion<PathAtom, IBreakawayChildProcess>(new BreakawayChildProcess(process, this)),
                _ => union,
            }).ToList();
        }

        /// <nodoc />
        public Dictionary<string, EnvironmentData> Remap(IReadOnlyDictionary<string, EnvironmentData> environment)
        {
            return environment?.ToDictionary(kvp => kvp.Key, kvp => Remap(kvp.Value));
        }

        /// <nodoc />
        public EnvironmentData Remap(EnvironmentData data)
        {
            return data?.GetValue() switch
            {
                AbsolutePath path => new EnvironmentData(Remap(path)),
                PathAtom atom => new EnvironmentData(Remap(atom)),
                RelativePath relativePath => new EnvironmentData(Remap(relativePath)),
                DirectoryArtifact directory => new EnvironmentData(Remap(directory)),
                ICompoundEnvironmentData compound => new EnvironmentData(new CompoundEnvironmentData
                {
                    Separator = compound.Separator,
                    Contents = compound.Contents?.Select(Remap).ToList(),
                }),
                _ => data,
            };
        }

        /// <nodoc />
        public JavaScriptArgument Remap(JavaScriptArgument argument)
        {
            object remapped = argument?.GetValue() switch
            {
                AbsolutePath path => Remap(path),
                RelativePath relativePath => Remap(relativePath),
                PathAtom atom => Remap(atom),
                _ => null,
            };

            if (remapped == null)
            {
                return argument;
            }

            var result = new JavaScriptArgument();
            result.TrySetValue(remapped);
            return result;
        }

        /// <nodoc />
        public FileArtifact Remap(FileArtifact file)
        {
            return m_oldPathTable == null || !file.IsValid ? file : FileArtifact.CreateSourceFile(Remap(file.Path));
        }

        /// <nodoc />
        public DirectoryArtifact Remap(DirectoryArtifact directory)
        {
            return m_oldPathTable == null || !directory.IsValid ? directory : new DirectoryArtifact(Remap(directory.Path), directory.PartialSealId, directory.IsSharedOpaque);
        }

        /// <nodoc />
        public FileArtifact? Remap(FileArtifact? file)
        {
            return file.HasValue ? (FileArtifact?)Remap(file.Value) : null;
        }

        /// <nodoc />
        public DirectoryArtifact? Remap(DirectoryArtifact? directory)
        {
            return directory.HasValue ? (DirectoryArtifact?)Remap(directory.Value) : null;
        }

        /// <nodoc />
        public DiscriminatingUnion<FileArtifact, PathAtom> Remap(DiscriminatingUnion<FileArtifact, PathAtom> fileUnion)
        {
            DiscriminatingUnion<FileArtifact, PathAtom> remappedPath = null;

            if (fileUnion != null)
            {
                var fileValue = fileUnion.GetValue();
                remappedPath = new DiscriminatingUnion<FileArtifact, PathAtom>();

                if (fileValue is FileArtifact file)
                {
                    remappedPath.SetValue(Remap(file));
                }
                else if (fileValue is PathAtom pathAtom)
                {
                    remappedPath.SetValue(Remap(pathAtom));
                }
            }

            return remappedPath;
        }

        /// <nodoc />
        public DiscriminatingUnion<FileArtifact, IReadOnlyList<DirectoryArtifact>> Remap(DiscriminatingUnion<FileArtifact, IReadOnlyList<DirectoryArtifact>> fileUnion)
        {
            DiscriminatingUnion<FileArtifact, IReadOnlyList<DirectoryArtifact>> remappedPath = null;

            if (fileUnion != null)
            {
                var fileValue = fileUnion.GetValue();
                remappedPath = new DiscriminatingUnion<FileArtifact, IReadOnlyList<DirectoryArtifact>>();

                if (fileValue is FileArtifact file)
                {
                    remappedPath.SetValue(Remap(file));
                }
                else if (fileValue is IReadOnlyList<DirectoryArtifact> searchDirectories)
                {
                    remappedPath.SetValue(Remap(searchDirectories));
                }
            }

            return remappedPath;
        }
    }
}
