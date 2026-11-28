using System.Collections.Generic;
using KSP.Testing;
using KSPTextureLoader.Format.Bundle;

namespace KSPTextureLoaderTests.Bundle;

/// <summary>
/// Tests for <see cref="BundleLayout.TryMapToFile"/>, which decides whether a
/// texture's pixels can be memory-mapped straight out of the bundle file.
/// </summary>
public class BundleLayoutTests : BundleParseTestBase
{
    const ushort None = 0;
    const ushort Lz4 = 2;

    // Blocks start at file offset 100. Block 1 is LZ4-compressed.
    //   block 0: data [0, 1000)    file [100, 1100)   stored
    //   block 1: data [1000, 2000) file [1100, 1500)  lz4
    //   block 2: data [2000, 3000) file [1500, 2500)  stored
    //   block 3: data [3000, 4000) file [2500, 3500)  stored
    static BundleLayout MixedLayout() =>
        new(
            [
                new BundleBlock(0, 1000, 100, 1000, None),
                new BundleBlock(1000, 1000, 1100, 400, Lz4),
                new BundleBlock(2000, 1000, 1500, 1000, None),
                new BundleBlock(3000, 1000, 2500, 1000, None),
            ],
            new List<BundleNode>()
        );

    [TestInfo("BundleLayout_MapWithinStoredBlock")]
    public void TestMapWithinStoredBlock()
    {
        var layout = MixedLayout();
        AssertTrue("maps", layout.TryMapToFile(10, 500, out long offset));
        AssertEqual("offset", offset, 110L);
    }

    [TestInfo("BundleLayout_MapWholeBlock")]
    public void TestMapWholeBlock()
    {
        var layout = MixedLayout();
        AssertTrue("maps", layout.TryMapToFile(0, 1000, out long offset));
        AssertEqual("offset", offset, 100L);
    }

    [TestInfo("BundleLayout_MapAcrossStoredBlocks")]
    public void TestMapAcrossStoredBlocks()
    {
        var layout = MixedLayout();
        AssertTrue("maps", layout.TryMapToFile(2500, 1000, out long offset));
        AssertEqual("offset", offset, 2000L);
    }

    [TestInfo("BundleLayout_RejectCompressedBlock")]
    public void TestRejectCompressedBlock()
    {
        var layout = MixedLayout();
        AssertTrue("inside", !layout.TryMapToFile(1200, 100, out _));
        AssertTrue("overlaps-start", !layout.TryMapToFile(900, 200, out _));
        AssertTrue("overlaps-end", !layout.TryMapToFile(1900, 200, out _));
    }

    [TestInfo("BundleLayout_RejectPastEnd")]
    public void TestRejectPastEnd()
    {
        var layout = MixedLayout();
        AssertTrue("past-end", !layout.TryMapToFile(3500, 1000, out _));
        AssertTrue("after-end", !layout.TryMapToFile(5000, 10, out _));
        AssertTrue("negative", !layout.TryMapToFile(-1, 10, out _));
    }

    [TestInfo("BundleLayout_RejectStoredButSizeMismatch")]
    public void TestRejectStoredButSizeMismatch()
    {
        // A block flagged uncompressed whose sizes disagree is not trusted.
        var layout = new BundleLayout(
            [new BundleBlock(0, 1000, 0, 999, None)],
            new List<BundleNode>()
        );
        AssertTrue("rejected", !layout.TryMapToFile(0, 10, out _));
    }
}
