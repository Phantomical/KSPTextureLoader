using System;
using KSP.Testing;
using KSPTextureLoader;
using Unity.Collections;

namespace KSPTextureLoaderTests;

/// <summary>
/// Texture headers that describe impossible sizes must be rejected even when
/// the data length happens to match what they describe.
/// </summary>
public class DimensionValidationTests : KSPTextureLoaderTestBase
{
    static void AssertThrows(string name, int dataLength, Action<NativeArray<byte>> create)
    {
        using var data = new NativeArray<byte>(dataLength, Allocator.Temp);
        try
        {
            create(data);
        }
        catch (Exception)
        {
            return;
        }

        throw new Exception($"{name}: FAIL! expected an exception but nothing was thrown");
    }

    [TestInfo("CPUTexture2D_Dimensions_BlockCountOverflow")]
    public void TestBlockCountOverflow()
    {
        // 32768 x 16385 blocks is 2^29 + 2^15 blocks, and 8 bytes per block
        // wraps around to exactly 2^18 bytes in an int.
        AssertThrows(
            "DXT1 131072x65540",
            1 << 18,
            data => new CPUTexture2D.DXT1(data, 131072, 65540, 1)
        );
    }

    [TestInfo("CPUTexture2D_Dimensions_Negative")]
    public void TestNegative()
    {
        // Both sides negative passed the old size check with one block of data.
        AssertThrows("DXT1 -8x-8", 8, data => new CPUTexture2D.DXT1(data, -8, -8, 1));
        AssertThrows("RGBA32 -4x-4", 0, data => new CPUTexture2D.RGBA32(data, -4, -4, 1));
    }

    [TestInfo("CPUTexture2D_Dimensions_Zero")]
    public void TestZero()
    {
        AssertThrows("DXT1 0x0", 0, data => new CPUTexture2D.DXT1(data, 0, 0, 1));
        AssertThrows(
            "KopernicusPalette8 0x0",
            1024,
            data => new CPUTexture2D.KopernicusPalette8(data, 0, 0)
        );
    }

    [TestInfo("CPUTexture2D_Dimensions_TooLarge")]
    public void TestTooLarge()
    {
        AssertThrows("RGBA32 16385x1", 16385 * 4, data => new CPUTexture2D.RGBA32(data, 16385, 1, 1));
        AssertThrows(
            "KopernicusPalette8 1x16385",
            1024 + 16385,
            data => new CPUTexture2D.KopernicusPalette8(data, 1, 16385)
        );
    }

    [TestInfo("CPUTexture2D_Dimensions_TooManyMips")]
    public void TestTooManyMips()
    {
        // A 4x4 texture has 3 mips (4, 2, 1), so a 4th 1x1 block is never valid.
        AssertThrows("DXT1 4x4 with 4 mips", 4 * 8, data => new CPUTexture2D.DXT1(data, 4, 4, 4));
    }

    [TestInfo("CPUTexture2D_Dimensions_MaxAllowed")]
    public void TestMaxAllowed()
    {
        // 16384x1 with its full mip chain of 15 levels: 16384 + 8192 + ... + 1 pixels.
        using var data = new NativeArray<byte>((2 * 16384 - 1) * 4, Allocator.Temp);
        var texture = new CPUTexture2D.RGBA32(data, 16384, 1, 15);
        if (texture.Width != 16384)
            throw new Exception($"RGBA32 16384x1: FAIL! width was {texture.Width}");
    }
}
