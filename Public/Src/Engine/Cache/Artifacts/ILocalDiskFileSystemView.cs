// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using BuildXL.Native.IO;
using BuildXL.Utilities.Core;

namespace BuildXL.Engine.Cache.Artifacts
{
    /// <summary>
    /// Provides existence / enumeration tracking for local file system
    /// </summary>
    public interface ILocalDiskFileSystemView : ILocalDiskFileSystemExistenceView
    {
        /// <summary>
        /// Tries to enumerate a directory and track membership.
        /// </summary>
        Possible<PathExistence> TryEnumerateDirectoryAndTrackMembership(
            AbsolutePath path,
            Action<string, FileAttributes> handleEntry,
            Func<string, FileAttributes, bool> shouldIncludeEntry);
    }
}
