// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;

namespace BuildXL.Scheduler
{
    internal static class PipPerformanceDimensions
    {
        internal static Dictionary<string, string> Collect(IEnumerable<string> tags, ISet<string> allowedKeys)
        {
            var dimensions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string tag in tags)
            {
                AddTag(ref dimensions, tag, allowedKeys);
            }

            return dimensions;
        }

        internal static void AddTag(ref Dictionary<string, string> dimensions, string tag, ISet<string> allowedKeys)
        {
            int separator = tag.IndexOf(':');
            if (separator <= 0)
            {
                return;
            }

            string key = tag.Substring(0, separator);
            if (!allowedKeys.Contains(key))
            {
                return;
            }

            string value = tag.Substring(separator + 1);
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            {
                return;
            }

            if (dimensions == null)
            {
                dimensions = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            if (!dimensions.TryGetValue(key, out string existing))
            {
                dimensions.Add(key, value);
            }
            else if (!string.Equals(existing, value, StringComparison.Ordinal))
            {
                // A conflicting value permanently disqualifies this key for the record.
                dimensions[key] = null;
            }
        }

        internal static KeyValuePair<string, string>[] ToEntries(Dictionary<string, string> dimensions)
        {
            if (dimensions == null || dimensions.Count == 0)
            {
                return null;
            }

            int count = 0;
            foreach (var entry in dimensions)
            {
                if (entry.Value != null)
                {
                    count++;
                }
            }

            if (count == 0)
            {
                return null;
            }

            var entries = new KeyValuePair<string, string>[count];
            int index = 0;
            foreach (var entry in dimensions)
            {
                if (entry.Value != null)
                {
                    entries[index++] = entry;
                }
            }

            return entries;
        }
    }
}
