using System;
using System.Collections.Generic;
using System.IO;

namespace KSPTextureLoader.Format.Bundle;

/// <summary>
/// A single file contained within a UnityFS bundle (a serialized file such as
/// <c>CAB-&lt;hash&gt;</c> or a resource file such as <c>CAB-&lt;hash&gt;.resS</c>).
/// </summary>
internal readonly struct BundleNode(string path, long offset, long size, uint flags)
{
    public readonly string Path = path;

    /// <summary>Offset of this file within the bundle's decompressed data.</summary>
    public readonly long Offset = offset;
    public readonly long Size = size;
    public readonly uint Flags = flags;

    public override string ToString() => $"{Path} (offset={Offset}, size={Size})";
}

/// <summary>
/// A single storage block of a UnityFS bundle, with its position in both the
/// decompressed data stream and the bundle file on disk.
/// </summary>
internal readonly struct BundleBlock(
    long uncompressedOffset,
    uint uncompressedSize,
    long fileOffset,
    uint compressedSize,
    ushort flags
)
{
    const ushort CompressionTypeMask = 0x3F;

    public readonly long UncompressedOffset = uncompressedOffset;
    public readonly uint UncompressedSize = uncompressedSize;
    public readonly long FileOffset = fileOffset;
    public readonly uint CompressedSize = compressedSize;
    public readonly ushort Flags = flags;

    public BundleCompressionType Compression =>
        (BundleCompressionType)(Flags & CompressionTypeMask);

    /// <summary>
    /// Whether this block's bytes are stored verbatim in the bundle file.
    /// </summary>
    public bool IsStored =>
        Compression == BundleCompressionType.None && CompressedSize == UncompressedSize;
}

/// <summary>
/// The parsed UnityFS "blocks info": the storage blocks and the directory of
/// contained files.
/// </summary>
internal sealed class BundleLayout(List<BundleBlock> blocks, List<BundleNode> nodes)
{
    public readonly List<BundleBlock> Blocks = blocks;
    public readonly List<BundleNode> Nodes = nodes;

    /// <summary>
    /// Map a range of the bundle's decompressed data to an absolute offset in
    /// the bundle file. This only succeeds if every block that the range
    /// touches is stored uncompressed, so the range is a contiguous run of
    /// bytes in the file.
    /// </summary>
    public bool TryMapToFile(long offset, long length, out long fileOffset)
    {
        fileOffset = -1;
        if (offset < 0 || length < 0)
            return false;

        long end = offset + length;
        long expectedFileOffset = -1;

        foreach (var block in Blocks)
        {
            long blockEnd = block.UncompressedOffset + block.UncompressedSize;
            if (blockEnd <= offset)
                continue;

            if (!block.IsStored)
                return false;

            if (expectedFileOffset < 0)
            {
                fileOffset = block.FileOffset + (offset - block.UncompressedOffset);
            }
            else if (block.FileOffset != expectedFileOffset)
            {
                // Blocks are laid out back-to-back in the file, but be defensive.
                return false;
            }

            expectedFileOffset = block.FileOffset + block.CompressedSize;
            if (blockEnd >= end)
                return true;
        }

        // The range runs past the end of the block data.
        fileOffset = -1;
        return false;
    }
}

/// <summary>
/// Parser for the decompressed UnityFS "blocks info". The mounted path lets
/// Unity's VFS handle block decompression; the block list is only kept so that
/// uncompressed regions can be located (and memory-mapped) in the file.
/// </summary>
internal static class BlocksInfo
{
    /// <param name="reader">A reader over the decompressed blocks info.</param>
    /// <param name="blockDataStart">
    /// The absolute file offset of the first data block (see
    /// <see cref="BundleHeader.BlockDataStart"/>).
    /// </param>
    public static BundleLayout Parse(EndianBinaryReader reader, long blockDataStart)
    {
        reader.BigEndian = true;
        reader.Skip(16); // uncompressed data hash

        int blockCount = reader.ReadInt32();
        if (blockCount < 0)
            throw new InvalidDataException($"invalid block count {blockCount}");

        var blocks = new List<BundleBlock>(blockCount);
        long uncompressedOffset = 0;
        long fileOffset = blockDataStart;
        for (int i = 0; i < blockCount; ++i)
        {
            uint uncompressedSize = reader.ReadUInt32();
            uint compressedSize = reader.ReadUInt32();
            ushort flags = reader.ReadUInt16();

            blocks.Add(
                new BundleBlock(
                    uncompressedOffset,
                    uncompressedSize,
                    fileOffset,
                    compressedSize,
                    flags
                )
            );

            uncompressedOffset += uncompressedSize;
            fileOffset += compressedSize;
        }

        int nodeCount = reader.ReadInt32();
        if (nodeCount < 0)
            throw new InvalidDataException($"invalid node count {nodeCount}");

        var nodes = new List<BundleNode>(nodeCount);
        for (int i = 0; i < nodeCount; ++i)
        {
            long offset = reader.ReadInt64();
            long size = reader.ReadInt64();
            uint flags = reader.ReadUInt32();
            string path = reader.ReadCString();
            nodes.Add(new BundleNode(path, offset, size, flags));
        }

        return new BundleLayout(blocks, nodes);
    }
}
