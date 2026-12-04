// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Runtime.CompilerServices;
#if NETCOREAPP
using System.Runtime.InteropServices;
#endif
using BuildXL.Native.IO;
using BuildXL.Utilities.Core;

#nullable enable

namespace BuildXL.Processes
{
    public sealed partial class FileAccessManifest
    {
        /// <summary>
        /// Builds a manifest without allocating a managed node object and child dictionary for each path.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Reference-free records hold policies and tree links. A single edge dictionary maps a parent index and
        /// normalized fragment to a child index; linked child indices preserve insertion order for serialization.
        /// Records grow in bounded blocks rather than repeatedly copying a large contiguous array. Indices survive
        /// growth, but references into the first block must not be held while that block is still growing.
        /// </para>
        /// <para>
        /// Normalized fragment bytes are cached by the owning manifest and may share this builder's byte blocks.
        /// Sealing copies those bytes into the final manifest buffer, then releases both the builder and the cache.
        /// Blocks are manifest-owned, not globally pooled, so a sealed manifest does not retain construction capacity.
        /// </para>
        /// <para>
        /// Construction and policy finalization require exclusive access. This is not a concurrent builder;
        /// report-time lookups use the sealed representation after the owner completes the transition.
        /// </para>
        /// </remarks>
        private sealed class CompactManifestBuilder
        {
            private const int InitialNodeCapacity = 16;
            private const int NodeBlockBits = 10;
            private const int NodeBlockSize = 1 << NodeBlockBits;

            private readonly FileAccessManifest m_owner;
            private readonly Dictionary<(int Parent, StringId Fragment), int> m_edges;
            private readonly Stack<AbsolutePath> m_missingPaths = new();
            // Only bulk-insertion ancestors are cached here; m_edges remains authoritative for all child identities.
            private Dictionary<AbsolutePath, int>? m_ancestors;
            private NodeRecord[][] m_nodeBlocks = new[] { new NodeRecord[InitialNodeCapacity] };
            private int m_nodeCapacity = InitialNodeCapacity;
            private int m_count = 1;
#if NETCOREAPP
            private const int InitialFragmentBlockSize = 1024;
            private const int MaximumFragmentBlockSize = 32 * 1024;
            private byte[]? m_fragmentBlock;
            private int m_fragmentBlockUsed;
#endif

            internal CompactManifestBuilder(FileAccessManifest owner)
            {
                m_owner = owner;
                m_edges = new Dictionary<(int Parent, StringId Fragment), int>(new EdgeComparer(owner));
                GetNode(0) = new NodeRecord(AbsolutePath.Invalid, StringId.Invalid);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private ref NodeRecord GetNode(int index) => ref m_nodeBlocks[index >> NodeBlockBits][index & (NodeBlockSize - 1)];

            private void GrowNodes()
            {
                if (m_nodeCapacity < NodeBlockSize)
                {
                    // Keep tiny manifests cheap; only this first, bounded block ever copies existing records.
                    m_nodeCapacity *= 2;
                    Array.Resize(ref m_nodeBlocks[0], m_nodeCapacity);
                    return;
                }

                int block = m_count >> NodeBlockBits;
                if (block == m_nodeBlocks.Length)
                {
                    Array.Resize(ref m_nodeBlocks, checked(m_nodeBlocks.Length * 2));
                }

                m_nodeBlocks[block] = new NodeRecord[NodeBlockSize];
                m_nodeCapacity = checked(m_nodeCapacity + NodeBlockSize);
            }

#if NETCOREAPP
            /// <summary>
            /// Reserves a non-overlapping slice for normalized fragment bytes, including their terminating null.
            /// The caller fills the slice before publishing it in the owner's normalized-fragment cache.
            /// </summary>
            /// <remarks>
            /// Fragments larger than the block limit use their own array.
            /// </remarks>
            internal ArraySegment<byte> AllocateFragment(int length)
            {
                // Oversized fragments do not displace the current block or increase subsequent block sizes.
                if (length > MaximumFragmentBlockSize)
                {
                    return new ArraySegment<byte>(new byte[length]);
                }

                if (m_fragmentBlock is null || length > m_fragmentBlock.Length - m_fragmentBlockUsed)
                {
                    int blockSize = m_fragmentBlock is null
                        ? InitialFragmentBlockSize
                        : Math.Min(m_fragmentBlock.Length * 2, MaximumFragmentBlockSize);
                    m_fragmentBlock = new byte[Math.Max(length, blockSize)];
                    m_fragmentBlockUsed = 0;
                }

                // Cached fragment slices retain older blocks until the cache and builder are released at sealing.
                var fragment = new ArraySegment<byte>(m_fragmentBlock, m_fragmentBlockUsed, length);
                m_fragmentBlockUsed += length;
                return fragment;
            }
#endif

            internal void AddScope(AbsolutePath path, FileAccessScope scope)
            {
                int index = path.IsValid ? AddPathCore(path) : 0;
                ref NodeRecord node = ref GetNode(index);
                node.ConeScope = Combine(node.ConeScope, scope);
            }

            internal void AddPath(AbsolutePath path, FileAccessScope scope, Usn expectedUsn)
            {
                ApplyNodeScope(AddPathCore(path), scope, expectedUsn);
            }

            internal void AddPaths(IReadOnlyList<AbsolutePath> paths, FileAccessScope scope)
            {
                m_ancestors ??= new Dictionary<AbsolutePath, int>();
                for (int i = 0; i < paths.Count; i++)
                {
                    AbsolutePath path = paths[i];
                    Contract.Requires(path.IsValid);
                    ApplyNodeScope(AddPathCore(path, m_ancestors), scope, ReportedFileAccess.NoUsn);
                }
            }

            private static FileAccessScope Combine(FileAccessScope current, FileAccessScope added)
            {
                return new FileAccessScope(added.Mask & current.Mask, added.Values | current.Values);
            }

            private void ApplyNodeScope(int index, FileAccessScope scope, Usn expectedUsn)
            {
                ref NodeRecord node = ref GetNode(index);
                Contract.Assume(node.ExpectedUsn == ReportedFileAccess.NoUsn || expectedUsn == node.ExpectedUsn, "Conflicting USNs set");
                node.NodeScope = Combine(node.NodeScope, scope);
                node.ExpectedUsn = expectedUsn;
            }

            private int AddPathCore(AbsolutePath path, Dictionary<AbsolutePath, int>? ancestors = null)
            {
                Contract.Assert(m_missingPaths.Count == 0);
                AbsolutePath current = path.GetParent(m_owner.PathTable);
                int parent = 0;
                while (current.IsValid)
                {
                    if (ancestors is not null && ancestors.TryGetValue(current, out parent))
                    {
                        break;
                    }

                    m_missingPaths.Push(current);
                    current = current.GetParent(m_owner.PathTable);
                }

                while (m_missingPaths.Count > 0)
                {
                    current = m_missingPaths.Pop();
                    parent = GetOrCreateChild(parent, current);
                    ancestors?.Add(current, parent);
                }

                // Do not populate the ancestor cache with every leaf. If a leaf later becomes a parent, the walk
                // above resolves it through the edge index and caches it then.
                return GetOrCreateChild(parent, path);
            }

            private int GetOrCreateChild(int parent, AbsolutePath path)
            {
                StringId fragment = path.GetName(m_owner.PathTable).StringId;
#if NETCOREAPP
                ref int index = ref CollectionsMarshal.GetValueRefOrAddDefault(m_edges, (parent, fragment), out bool exists);
                if (exists)
#else
                if (m_edges.TryGetValue((parent, fragment), out int index))
#endif
                {
                    return index;
                }

                if (m_count == m_nodeCapacity)
                {
                    GrowNodes();
                }

                int child = m_count++;
#if NETCOREAPP
                index = child;
#else
                m_edges.Add((parent, fragment), child);
#endif
                GetNode(child) = new NodeRecord(path, fragment);
                // Acquire record references only after the possible resize. Link order must match legacy insertion
                // order because it determines subtree placement and collision-chain layout in the native bytes.
                ref NodeRecord parentNode = ref GetNode(parent);
                uint previousBucketCount = GetBucketCount(parentNode.ChildCount);
                if (parentNode.LastChild == 0)
                {
                    parentNode.FirstChild = child;
                }
                else
                {
                    GetNode(parentNode.LastChild).NextSibling = child;
                }

                parentNode.LastChild = child;
                parentNode.ChildCount++;
                m_owner.RecordNodeCreated(fragment, previousBucketCount, GetBucketCount(parentNode.ChildCount));
                return child;
            }

            internal bool TryFindManifestPathFor(AbsolutePath path, out AbsolutePath manifestPath, out FileAccessPolicy policy)
            {
                int index = FindNode(path, out _);
                ref NodeRecord node = ref GetNode(index);
                manifestPath = node.Path;
                policy = node.NodePolicy;
                return index != 0;
            }

            private int FindNode(AbsolutePath path, out bool exact)
            {
                AbsolutePath parentPath = path.GetParent(m_owner.PathTable);
                int parent = 0;
                if (parentPath.IsValid)
                {
                    parent = FindNode(parentPath, out exact);
                    if (!exact)
                    {
                        return parent;
                    }
                }

                StringId fragment = path.GetName(m_owner.PathTable).StringId;
                exact = m_edges.TryGetValue((parent, fragment), out int child);
                return exact ? child : parent;
            }

            /// <summary>
            /// Finalizes policies and writes directly into the owner's exactly sized tree region, excluding any
            /// startup payload header.
            /// </summary>
            internal static void Serialize(CompactManifestBuilder? builder, Span<byte> destination)
            {
                // Empty manifests have just the synthetic root. Use the same wire writer without allocating
                // node blocks, an edge dictionary or a traversal stack for that one record.
                int written;
                if (builder is null)
                {
                    var emptyRoot = new NodeRecord(AbsolutePath.Invalid, StringId.Invalid);
                    written = SerializeNode(null, ref emptyRoot, default, destination, FileAccessPolicy.Deny);
                }
                else
                {
                    written = SerializeNode(builder, ref builder.GetNode(0), default, destination, FileAccessPolicy.Deny);
                }

                Contract.Assert(written == destination.Length);
            }

            // Scope masks/values accumulate during insertion; only traversal knows the inherited parent cone policy.
            // Keep the legacy distinction between policies inherited by descendants and those for this exact path.
            private static void FinalizePolicies(ref NodeRecord node, FileAccessPolicy parentPolicy)
            {
                if (!node.IsFinalized)
                {
                    node.ConePolicy = (parentPolicy & node.ConeScope.Mask) | node.ConeScope.Values;
                    node.NodePolicy = (node.ConePolicy & node.NodeScope.Mask) | node.NodeScope.Values;
                    node.IsFinalized = true;
                }
            }

            private static int SerializeNode(
                CompactManifestBuilder? builder,
                ref NodeRecord node,
                NormalizedPathString fragment,
                Span<byte> destination,
                FileAccessPolicy parentPolicy)
            {
                FinalizePolicies(ref node, parentPolicy);

                // Native layout: fixed fields, child-offset buckets, padded fragment, then child subtrees.
                // Four-byte alignment leaves the low offset bits available for FileAccessBucketOffsetFlag.
                const int headerSize = (5 * sizeof(uint)) + sizeof(ulong);
                int childTableOffset = headerSize;
                Span<byte> header = destination;
#if DEBUG
                BinaryPrimitives.WriteUInt32LittleEndian(header, 0xF00DCAFEU);
                header = header.Slice(sizeof(uint));
                childTableOffset += sizeof(uint);
#endif
                BinaryPrimitives.WriteUInt32LittleEndian(header, unchecked((uint)fragment.HashCode));
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4), (uint)node.ConePolicy);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8), (uint)node.NodePolicy);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12), unchecked((uint)node.Path.Value.Value));
                BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(16), node.ExpectedUsn.Value);
                uint bucketCount = GetBucketCount(node.ChildCount);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24), bucketCount);

                int offsetCount = checked((int)bucketCount);
                int offsetBytes = checked(offsetCount * sizeof(uint));
                Span<byte> offsets = destination.Slice(childTableOffset, offsetBytes);
                offsets.Clear();
                int position = checked(childTableOffset + offsetBytes);
                if (fragment.IsValid)
                {
                    int length = fragment.Length;
                    int paddedLength = checked(length + 3) & ~3;
                    fragment.Span.CopyTo(destination.Slice(position, length));
                    destination.Slice(checked(position + length), paddedLength - length).Clear();
                    position = checked(position + paddedLength);
                }
                else
                {
                    destination.Slice(position, sizeof(uint)).Clear();
                    position = checked(position + sizeof(uint));
                }

                // Child offsets are relative to this node, even when the tree follows a payload header.
                // Build collision chains directly in the final table instead of keeping a scratch copy.
                for (int child = node.FirstChild; child != 0; child = builder!.GetNode(child).NextSibling)
                {
                    ref NodeRecord childNode = ref builder!.GetNode(child);
                    NormalizedPathString childFragment = builder.m_owner.GetNormalizedFragment(childNode.Fragment);
                    uint hash = unchecked((uint)childFragment.HashCode);
                    int bucket = (int)(hash % bucketCount);
                    Span<byte> slot = offsets.Slice(checked(bucket * sizeof(uint)), sizeof(uint));
                    uint entry = BinaryPrimitives.ReadUInt32LittleEndian(slot);
                    if (entry != 0)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(slot, entry | (uint)FileAccessBucketOffsetFlag.ChainStart);
                        bucket = (bucket + 1) % offsetCount;
                        slot = offsets.Slice(checked(bucket * sizeof(uint)), sizeof(uint));
                        while ((entry = BinaryPrimitives.ReadUInt32LittleEndian(slot)) != 0)
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(slot, entry | (uint)FileAccessBucketOffsetFlag.ChainContinuation);
                            bucket = (bucket + 1) % offsetCount;
                            slot = offsets.Slice(checked(bucket * sizeof(uint)), sizeof(uint));
                        }
                    }

                    Contract.Assume((position & (uint)FileAccessBucketOffsetFlag.ChainMask) == 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(slot, checked((uint)position));
                    position = checked(position + SerializeNode(builder, ref childNode, childFragment, destination.Slice(position), node.ConePolicy));
                }

                return position;
            }

            private static uint GetBucketCount(int childCount)
            {
                return checked((uint)(((ulong)childCount * ManifestHashTableLoadFactorDenominator) / ManifestHashTableLoadFactorNumerator));
            }

            /// <summary>
            /// Reference-free mutable node storage. Index zero is the synthetic root and also the sentinel for
            /// absent child/sibling links; no real child can have that index.
            /// </summary>
            private struct NodeRecord
            {
                internal readonly AbsolutePath Path;
                internal readonly StringId Fragment;
                internal int FirstChild;
                internal int LastChild;
                internal int NextSibling;
                internal int ChildCount;
                internal FileAccessScope ConeScope;
                internal FileAccessScope NodeScope;
                internal Usn ExpectedUsn;
                internal FileAccessPolicy ConePolicy;
                internal FileAccessPolicy NodePolicy;
                internal bool IsFinalized;

                internal NodeRecord(AbsolutePath path, StringId fragment)
                {
                    this = default;
                    Path = path;
                    Fragment = fragment;
                    ConeScope = new FileAccessScope(FileAccessPolicy.MaskNothing, FileAccessPolicy.Deny);
                    NodeScope = new FileAccessScope(FileAccessPolicy.MaskNothing, FileAccessPolicy.Deny);
                    ExpectedUsn = ReportedFileAccess.NoUsn;
                }
            }

            // Raw StringIds are not sufficient: distinct ids can represent the same native-normalized fragment.
            private sealed class EdgeComparer : IEqualityComparer<(int Parent, StringId Fragment)>
            {
                private readonly FileAccessManifest m_owner;

                internal EdgeComparer(FileAccessManifest owner)
                {
                    m_owner = owner;
                }

                public bool Equals((int Parent, StringId Fragment) x, (int Parent, StringId Fragment) y) =>
                    x.Parent == y.Parent && (x.Fragment == y.Fragment ||
                        m_owner.GetNormalizedFragment(x.Fragment).Equals(m_owner.GetNormalizedFragment(y.Fragment)));

                public int GetHashCode((int Parent, StringId Fragment) edge) =>
#if NETCOREAPP
                    HashCode.Combine(edge.Parent, m_owner.GetNormalizedFragment(edge.Fragment).HashCode);
#else
                    HashCodeHelper.Combine(edge.Parent, m_owner.GetNormalizedFragment(edge.Fragment).HashCode);
#endif
            }
        }
    }
}
