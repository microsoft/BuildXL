// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BuildXL.Native.IO;
using BuildXL.Native.Processes;
using BuildXL.Processes;
using BuildXL.Utilities.Core;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Processes
{
    public sealed class FileAccessManifestSerializationTests : XunitBuildXLTest
    {
        public FileAccessManifestSerializationTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [TheoryIfSupported(requiresMacOperatingSystem: true)]
        [InlineData("", "", -2128831035)]
        [InlineData("/tmp/Mixed.Name", "/TMP/MIXED.NAME", -1238686858)]
        [InlineData("/tmp/pr\u00f3j\u00e9ct-\u65e5\u672c.dll", "/TMP/PR\u00f3J\u00e9CT-\u65e5\u672c.DLL", -367965466)]
        public void MacNormalizationPreservesNativeManifestEncoding(string path, string normalized, int expectedHash)
        {
            // Golden hashes from the historical native UTF-8 byte normalization and WORD folding.
            Assert.Equal(expectedHash, ProcessUtilities.NormalizeAndHashPath(path, out byte[] bytes));
            Assert.Equal(Encoding.UTF8.GetBytes(normalized + '\0'), bytes);
#if NETCOREAPP
            byte[] inPlace = Encoding.UTF8.GetBytes(path + '\0');
            Assert.Equal(expectedHash, global::BuildXL.Interop.Unix.Sandbox.NormalizePathAndReturnHash(inPlace.AsSpan(), inPlace.AsSpan()));
            Assert.Equal(bytes, inPlace);
#endif
        }

        [Theory]
        [InlineData(0)]
        [InlineData(17)]
        public void CompactManifestMatchesNativeWireLayoutAndPolicies(int headerLength)
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var volume = AbsolutePath.Create(pathTable, Path.GetPathRoot(A("c", "manifest")));
            var leaf = volume.Combine(pathTable, "prójéct-日本.dll");
            var sibling = volume.Combine(pathTable, "prójéct-日本.fll");
            const FileAccessPolicy rootPolicy = FileAccessPolicy.AllowReadIfNonexistent;
            const FileAccessPolicy cone = rootPolicy | FileAccessPolicy.AllowRead;
            const FileAccessPolicy exact = rootPolicy | FileAccessPolicy.AllowWrite | FileAccessPolicy.ReportAccess;
            manifest.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, rootPolicy);
            manifest.AddScope(volume, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            manifest.AddPaths(new[] { leaf }, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            manifest.AddPath(leaf, ~FileAccessPolicy.AllowRead, FileAccessPolicy.AllowWrite, new Usn(1234));
            manifest.AddPath(sibling, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowWrite);

            // Golden native layout: synthetic root -> volume -> two colliding leaves. Only fragment encoding,
            // hashes and path-table IDs vary by platform; every policy, offset, and USN is prescribed here.
            using var golden = new MemoryStream();
            using var writer = new BinaryWriter(golden);
#if DEBUG
            const int fixedHeader = 32;
#else
            const int fixedHeader = 28;
#endif
            int volumeHash = ProcessUtilities.NormalizeAndHashPath(volume.GetName(pathTable).ToString(pathTable.StringTable), out byte[] volumeBytes);
            int leafHash = ProcessUtilities.NormalizeAndHashPath(leaf.GetName(pathTable).ToString(pathTable.StringTable), out byte[] leafBytes);
            int siblingHash = ProcessUtilities.NormalizeAndHashPath(sibling.GetName(pathTable).ToString(pathTable.StringTable), out byte[] siblingBytes);
            XAssert.AreEqual(leafHash & 1, siblingHash & 1);
            int leafOffset = fixedHeader + 8 + ((volumeBytes.Length + 3) & ~3);
            int siblingOffset = leafOffset + fixedHeader + ((leafBytes.Length + 3) & ~3);
            var buckets = new int[2];
            buckets[leafHash & 1] = leafOffset | 1; // Chain start.
            buckets[(leafHash & 1) ^ 1] = siblingOffset;
            Record(0, rootPolicy, rootPolicy, AbsolutePath.Invalid, ulong.MaxValue, new byte[4], fixedHeader + 8);
            Record(volumeHash, cone, cone, volume, ulong.MaxValue, volumeBytes, buckets);
            Record(leafHash, cone, exact, leaf, 1234, leafBytes);
            Record(siblingHash, cone, cone | FileAccessPolicy.AllowWrite, sibling, ulong.MaxValue, siblingBytes);
            byte[] expected = golden.ToArray();
            XAssert.IsTrue(expected.SequenceEqual(manifest.GetManifestTreeBytes()));
            string[] description = manifest.Describe().ToArray();
            XAssert.AreEqual(4, description.Length);
            XAssert.IsTrue(description.Any(line => line.Contains("日本")));
            CheckPolicies(manifest);

            byte[] headerBytes = Enumerable.Range(0, headerLength + 5).Select(i => (byte)(i + 1)).ToArray();
            var header = new ArraySegment<byte>(headerBytes, 5, headerLength);
            var seal = (Action<FileAccessManifest, ArraySegment<byte>>)typeof(FileAccessManifest)
                .GetMethod("SealManifestTree", BindingFlags.Instance | BindingFlags.NonPublic)
                .CreateDelegate(typeof(Action<FileAccessManifest, ArraySegment<byte>>));
            seal(manifest, header);
            XAssert.IsFalse(manifest.IsNormalizedFragmentCacheAllocated);
            XAssert.IsTrue(expected.SequenceEqual(manifest.GetManifestTreeBytes()));
            CheckPolicies(manifest);
            using var stream = new MemoryStream();
            manifest.Serialize(stream);
            stream.Position = 0;
            var deserialized = FileAccessManifest.Deserialize(stream);
            XAssert.IsTrue(expected.SequenceEqual(deserialized.GetManifestTreeBytes()));
            XAssert.IsTrue(description.SequenceEqual(deserialized.Describe()));
            CheckPolicies(deserialized);
            XAssert.IsFalse(deserialized.IsSealedPathIndexAllocated);

            void Record(int hash, FileAccessPolicy conePolicy, FileAccessPolicy nodePolicy, AbsolutePath path, ulong usn, byte[] fragment, params int[] childOffsets)
            {
#if DEBUG
                writer.Write(0xF00DCAFEU);
#endif
                writer.Write(hash);
                writer.Write((uint)conePolicy);
                writer.Write((uint)nodePolicy);
                writer.Write(path.Value.Value);
                writer.Write(usn);
                writer.Write(childOffsets.Length);
                foreach (int childOffset in childOffsets)
                {
                    writer.Write(childOffset);
                }

                writer.Write(fragment);
                while (golden.Position % 4 != 0)
                {
                    writer.Write((byte)0);
                }
            }

            void CheckPolicies(FileAccessManifest actual)
            {
                var actualVolume = AbsolutePath.Create(actual.PathTable, volume.ToString(pathTable));
                var leafName = leaf.GetName(pathTable).ToString(pathTable.StringTable);
                var actualLeaf = actualVolume.Combine(actual.PathTable, leafName);
                XAssert.IsTrue(actual.TryFindManifestPathFor(actualLeaf, out AbsolutePath found, out FileAccessPolicy policy));
                XAssert.AreEqual(leaf, found);
                XAssert.AreEqual(exact, policy);
                var actualSibling = actualVolume.Combine(actual.PathTable, sibling.GetName(pathTable).ToString(pathTable.StringTable));
                XAssert.IsTrue(actual.TryFindManifestPathFor(actualSibling, out found, out policy));
                XAssert.AreEqual(sibling, found);
                XAssert.AreEqual(cone | FileAccessPolicy.AllowWrite, policy);

                var variant = actualVolume.Combine(actual.PathTable, leafName.ToUpperInvariant());
                XAssert.IsTrue(actual.TryFindManifestPathFor(variant, out found, out policy));
                XAssert.AreEqual(OperatingSystemHelper.IsPathComparisonCaseSensitive ? volume : leaf, found);
                XAssert.AreEqual(OperatingSystemHelper.IsPathComparisonCaseSensitive ? cone : exact, policy);
                // A missing component must stop matching even if a later component names a real child.
                var missing = actualVolume.Combine(actual.PathTable, "missing").Combine(actual.PathTable, leafName);
                XAssert.IsTrue(actual.TryFindManifestPathFor(missing, out found, out policy));
                XAssert.AreEqual(volume, found);
                XAssert.AreEqual(cone, policy);
            }
        }

#if NETCOREAPP
        [Fact]
        public void PackedFragmentsMatchNativeBytesAcrossBlockBoundaries()
        {
            var pathTable = new PathTable();
            var packed = new FileAccessManifest(pathTable);
            var fragments = new List<string> { "first", "second", "\u00E9-\u0100-\u65E5\u672C-\uD83D\uDE00" };
            int terminatorLength = ProcessUtilities.GetNormalizedPathByteCount(string.Empty);
            foreach (char character in new[] { 'a', '\u0100' })
            {
                int characterLength = ProcessUtilities.GetNormalizedPathByteCount(character.ToString()) - terminatorLength;
                foreach (int blockSize in new[] { 1024, 32 * 1024, 64 * 1024 })
                {
                    foreach (int delta in new[] { -characterLength, 0, characterLength })
                    {
                        // Straddle native-byte boundaries, including multibyte UTF-8 and arrays too large for a slice descriptor.
                        fragments.Add(new string(character, (blockSize + delta - terminatorLength) / characterLength));
                    }
                }
            }

            var normalize = typeof(FileAccessManifest).GetMethod("GetNormalizedFragment", BindingFlags.Instance | BindingFlags.NonPublic);
            var buffers = new List<byte[]>();
            foreach (string fragment in fragments)
            {
                object normalized = normalize.Invoke(packed, new object[] { StringId.Create(pathTable.StringTable, fragment) });
                Type type = normalized.GetType();
                byte[] bytes = (byte[])type.GetField("Bytes").GetValue(normalized);
                int offset = (int)type.GetProperty("Offset").GetValue(normalized);
                int length = (int)type.GetProperty("Length").GetValue(normalized);
                int hash = (int)type.GetField("HashCode").GetValue(normalized);
                int expectedHash = ProcessUtilities.NormalizeAndHashPath(fragment, out byte[] expectedBytes);
                XAssert.AreEqual(expectedHash, hash);
                XAssert.IsTrue(expectedBytes.SequenceEqual(bytes.Skip(offset).Take(length)));
                if (buffers.Count == 1)
                {
                    Assert.Same(buffers[0], bytes);
                    XAssert.IsTrue(offset > 0);
                }

                buffers.Add(bytes);
            }

            XAssert.IsTrue(buffers.Distinct().Count() > 1);
            var paths = fragments.Select(fragment => AbsolutePath.Create(pathTable, A("c", "manifest", fragment))).ToArray();
            packed.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            using var packedStream = new MemoryStream();
            packed.Serialize(packedStream);
            foreach (var path in paths)
            {
                XAssert.IsTrue(packed.TryFindManifestPathForSealedTreeByFragmentForTesting(path, out AbsolutePath found, out FileAccessPolicy policy));
                XAssert.AreEqual(path, found);
                XAssert.AreEqual(FileAccessPolicy.AllowRead, policy);
            }
        }
#endif

        [Fact]
        public void CompactNodeGrowthPreservesExistingBlocksAndManifest()
        {
            var pathTable = new PathTable();
            var compact = new FileAccessManifest(pathTable);
            var paths = Enumerable.Range(0, 8192)
                .Select(i => AbsolutePath.Create(pathTable, A("c", "manifest", $"directory{i % 17}", $"file{i}.dll")))
                .ToArray();
            var firstPaths = paths.Take(1024).ToArray();
            var remainingPaths = paths.Skip(firstPaths.Length).ToArray();
            compact.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            compact.AddPaths(firstPaths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);

            var builderField = typeof(FileAccessManifest).GetField("m_compactBuilder", BindingFlags.Instance | BindingFlags.NonPublic);
            object builder = builderField.GetValue(compact);
            var blocksField = builder.GetType().GetField("m_nodeBlocks", BindingFlags.Instance | BindingFlags.NonPublic);
            var originalBlocks = ((Array)blocksField.GetValue(builder)).Cast<Array>().Where(block => block != null).ToArray();
            compact.AddPaths(remainingPaths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            // Update early records after multiple block and block-directory expansions.
            var changedDirectory = paths[0].GetParent(pathTable);
            compact.AddScope(changedDirectory, ~FileAccessPolicy.AllowRead, FileAccessPolicy.AllowWrite);
            compact.AddPaths(firstPaths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            compact.AddPath(paths[0], FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowReadIfNonexistent, new Usn(1234));

            var grownBlocks = (Array)blocksField.GetValue(builder);
            XAssert.IsTrue(grownBlocks.Length > originalBlocks.Length);
            for (int i = 0; i < originalBlocks.Length; i++)
            {
                Assert.Same(originalBlocks[i], grownBlocks.GetValue(i));
            }

            byte[] expected = compact.GetManifestTreeBytes();
            using var stream = new MemoryStream();
            compact.Serialize(stream);
            XAssert.IsTrue(expected.SequenceEqual(compact.GetManifestTreeBytes()));
            Assert.Null(builderField.GetValue(compact));
            foreach (AbsolutePath path in paths)
            {
                XAssert.IsTrue(compact.TryFindManifestPathFor(path, out AbsolutePath found, out FileAccessPolicy policy));
                XAssert.AreEqual(path, found);
                var inherited = path.GetParent(pathTable) == changedDirectory ? FileAccessPolicy.AllowWrite : FileAccessPolicy.AllowRead;
                var extra = path == paths[0] ? FileAccessPolicy.AllowReadIfNonexistent : FileAccessPolicy.Deny;
                XAssert.AreEqual(inherited | FileAccessPolicy.ReportAccess | extra, policy);
            }
        }
    }
}
