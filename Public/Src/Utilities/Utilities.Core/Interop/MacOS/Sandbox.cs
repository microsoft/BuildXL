// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.ContractsLight;
using BuildXL.Utilities.Core;
using static BuildXL.Interop.Dispatch;

#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

namespace BuildXL.Interop.Unix
{
    /// <summary>
    /// Path normalization for Unix sandbox manifests.
    /// </summary>
    public static class Sandbox
    {
        public static int NormalizePathAndReturnHash(byte[] pPath, byte[] normalizedPath)
        {
            Contract.Requires(pPath.Length == normalizedPath.Length);

            if (IsMacOS)
            {
                return NormalizeMacPathAndReturnHash(pPath, normalizedPath);
            }

            return Impl_Linux.NormalizePathAndReturnHash(pPath, normalizedPath);
        }

#if NETCOREAPP
        public static int NormalizePathAndReturnHash(ReadOnlySpan<byte> pPath, Span<byte> normalizedPath)
        {
            Contract.Requires(pPath.Length == normalizedPath.Length);

            if (IsMacOS)
            {
                return NormalizeMacPathAndReturnHash(pPath, normalizedPath);
            }
            else
            {
                return Impl_Linux.NormalizePathAndReturnHash(pPath, normalizedPath);
            }
        }
#endif

        // On macOS, the FAM is written and read by managed BuildXL code, so no native reader
        // requires this specific encoding or hash. Preserve historical native conventions
        // for consistency with the FAM format shared with other platforms; path encoding
        // and case handling remain platform-specific.
#if NETCOREAPP
        private static int NormalizeMacPathAndReturnHash(ReadOnlySpan<byte> path, Span<byte> normalizedPath)
#else
        private static int NormalizeMacPathAndReturnHash(byte[] path, byte[] normalizedPath)
#endif
        {
            // Match the former native NormalizeAndHashPath: utf8proc_toupper was applied to
            // signed UTF-8 bytes, uppercasing ASCII only. Hashing sign-extended each byte to a WORD.
            unchecked
            {
                uint hash = (uint)HashCodeHelper.Fnv1Basis32;
                int i = 0;
                for (; i < path.Length && path[i] != 0; i++)
                {
                    byte value = path[i];
                    normalizedPath[i] = value >= (byte)'a' && value <= (byte)'z'
                        ? (byte)(value - ('a' - 'A'))
                        : value;
                    ushort word = (ushort)(sbyte)normalizedPath[i];
                    hash = (hash * (uint)HashCodeHelper.Fnv1Prime32) ^ (byte)word;
                    hash = (hash * (uint)HashCodeHelper.Fnv1Prime32) ^ (byte)(word >> 8);
                }

                Contract.Assert(i < normalizedPath.Length);
                normalizedPath[i] = 0;
                return (int)hash;
            }
        }

        /// <summary>
        /// Callback the SandboxConnection uses to report any unrecoverable failure back to
        /// the scheduler (which, in response, should then terminate the build).
        /// </summary>
        /// <param name="status">Error code indicating what failure happened</param>
        /// <param name="description">Arbitrary description</param>
        public delegate void ManagedFailureCallback(int status, string description);
    }
}

#pragma warning restore CS1591