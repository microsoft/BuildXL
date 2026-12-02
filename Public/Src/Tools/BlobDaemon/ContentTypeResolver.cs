// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BuildXL.Ipc.Common;
using BuildXL.Ipc.Interfaces;

namespace Tool.BlobDaemon
{
    /// <summary>
    /// Resolves the Content-Type to set on an uploaded blob from a map of file-extension to Content-Type.
    /// A file is matched by the longest extension suffix of its name (so '.tar.gz' wins over '.gz'). Each suffix is
    /// looked up with its exact casing first and then case-insensitively, on all platforms.
    /// When no entry matches, <see cref="Resolve"/> returns null (the file is still uploaded, just without a Content-Type).
    /// </summary>
    public sealed class ContentTypeResolver
    {
        private readonly Dictionary<string, string> m_exactCaseMappings;
        private readonly Dictionary<string, string> m_caseInsensitiveMappings;

        /// <summary>
        /// Creates a resolver from extension to Content-Type mappings, in the order they were specified. Conflicting
        /// mappings are resolved in favor of the last one listed. An extension listed more than once uses its last
        /// mapping. Extensions that differ only by case (e.g. '.ext' and '.EXT') conflict only for files that match
        /// none of them exactly (e.g. 'file.Ext'); those files get the last one listed.
        /// </summary>
        public ContentTypeResolver(IEnumerable<KeyValuePair<string, string>> contentTypeByExtension)
        {
            m_exactCaseMappings = new Dictionary<string, string>(StringComparer.Ordinal);
            m_caseInsensitiveMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in contentTypeByExtension)
            {
                m_exactCaseMappings[entry.Key] = entry.Value;

                // Lowercased only so the logged keys look uniform; lookups ignore case anyway.
                m_caseInsensitiveMappings[entry.Key.ToLowerInvariant()] = entry.Value;
            }
        }

        /// <summary>
        /// Returns the Content-Type for the file, or null if no extension entry matches.
        /// </summary>
        public string Resolve(string filePath)
        {
            if (m_exactCaseMappings.Count == 0)
            {
                return null;
            }

            var fileName = Path.GetFileName(filePath);

            // Iterate the '.' positions left-to-right: the leftmost dot yields the longest suffix, so the first
            // matching suffix is the longest match.
            for (int i = fileName.IndexOf('.'); i >= 0; i = fileName.IndexOf('.', i + 1))
            {
                var suffix = fileName.Substring(i);
                if (m_exactCaseMappings.TryGetValue(suffix, out var contentType)
                    || m_caseInsensitiveMappings.TryGetValue(suffix, out contentType))
                {
                    return contentType;
                }
            }

            return null;
        }

        /// <summary>
        /// Logs the mappings <see cref="Resolve"/> uses: the exact-case mappings, and the case-insensitive mappings
        /// used for files whose extension matches none of them exactly.
        /// </summary>
        internal void LogMappings(IIpcLogger logger)
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            logger.Info($"Content-Type mappings (exact case): {JsonSerializer.Serialize(m_exactCaseMappings, options)}");
            logger.Info($"Content-Type mappings (case-insensitive, used when no exact-case match): {JsonSerializer.Serialize(m_caseInsensitiveMappings, options)}");
        }
    }
}
