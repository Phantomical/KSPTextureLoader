using System;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.CompilerServices;
using KSPTextureLoader.Burst;
using KSPTextureLoader.CPU;
using KSPTextureLoader.Utils;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace KSPTextureLoader;

public interface ICPUTexture2D
{
    public int Width { get; }
    public int Height { get; }
    public int MipCount { get; }

    /// <summary>
    /// The <see cref="TextureFormat"/> that this texture corresponds to. Some
    /// implementations may not match any format, in that case they will return
    /// <c>default(TextureFormat)</c> here.
    /// </summary>
    public TextureFormat Format { get; }

    public Color GetPixel(int x, int y, int mipLevel = 0);
    public Color32 GetPixel32(int x, int y, int mipLevel = 0);
    public Color GetPixelBilinear(float u, float v, int mipLevel = 0);

    public NativeArray<T> GetRawTextureData<T>()
        where T : unmanaged;
}

/// <summary>
/// Interfaces for a type implementing <see cref="ICPUTexture2D"/> that wants
/// to override how it is compiled to a texture.
/// </summary>
public interface ICompileToTexture
{
    public Texture2D CompileToTexture(bool readable);
}

/// <summary>
/// Interface for textures that have custom implementations of <see cref="GetPixels"/>
/// and <see cref="GetPixels32"/>.
/// </summary>
/// 
/// <remarks>
/// You should implement <see cref="IGetPixelsV2" /> instead, this interface is
/// kept for backwards compatibility.
/// </remarks>
public interface IGetPixels
{
    public NativeArray<Color> GetPixels(int mipLevel = 0, Allocator allocator = Allocator.Temp);
    public NativeArray<Color32> GetPixels32(int mipLevel = 0, Allocator allocator = Allocator.Temp);
}

/// <summary>
/// Interface for textures that have custom implementations of <see cref="GetPixels"/>
/// and <see cref="GetPixels32"/>.
/// </summary>
public interface IGetPixelsV2
{
    public JobHandle GetPixels(
        NativeArray<Color> pixels,
        int mipLevel = 0,
        JobHandle dependsOn = default
    );

    public JobHandle GetPixels32(
        NativeArray<Color32> pixels,
        int mipLevel = 0,
        JobHandle dependsOn = default
    );
}

/// <summary>
/// A texture that is only loaded into memory, but not into VRAM if possible.
/// </summary>
///
/// <remarks>
/// <para>
/// Depending on the texture source the texture data will either be a memory map
/// of the actual file on disk, or the texture data for a <see cref="Texture2D" />
/// loaded from an asset bundle.
/// </para>
///
/// <para>
/// This class also contains a wide variety of structs that implement
/// <see cref="ICPUTexture2D"/> for various different texture formats. These are
/// safe to use on other threads and in burst-compiled code.
/// </para>
/// </remarks>
[BurstCompile(FloatMode = FloatMode.Fast)]
public abstract partial class CPUTexture2D : ICPUTexture2D, ICompileToTexture, IDisposable
{
    protected const float Byte2Float = 1f / 255f;
    protected const float UShort2Float = 1f / 65535f;
    protected const float Float2Byte = 255f;
    protected const float Float2Ushort = 65535f;

    /// <summary>
    /// The alpha value <see cref="Texture2D.GetPixel(int, int)"/> returns for BC4 and BC5
    /// textures, which don't store an alpha channel.
    /// </summary>
#if UNITY_6_7
    internal const float BCMissingAlpha = 1f;
#else
    internal const float BCMissingAlpha = 0f;
#endif

    public abstract int Width { get; }
    public abstract int Height { get; }
    public abstract int MipCount { get; }
    public abstract TextureFormat Format { get; }

    public string Name { get; set; } = "";

    protected CPUTexture2D() { }

    public abstract Color GetPixel(int x, int y, int mipLevel = 0);

    public abstract Color32 GetPixel32(int x, int y, int mipLevel = 0);

    public abstract Color GetPixelBilinear(float u, float v, int mipLevel = 0);

    public abstract NativeArray<byte> GetRawTextureData();

    public virtual NativeArray<Color> GetPixels(
        int mipLevel = 0,
        Allocator allocator = Allocator.Temp
    )
    {
        var tex = this;
        var p = GetMipProperties(in tex, mipLevel);

        var pixels = new NativeArray<Color>(
            p.width * p.height,
            allocator,
            NativeArrayOptions.UninitializedMemory
        );

        try
        {
            GetPixels(pixels, mipLevel).Complete();
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        return pixels;
    }

    public virtual NativeArray<Color32> GetPixels32(
        int mipLevel = 0,
        Allocator allocator = Allocator.Temp
    )
    {
        var tex = this;
        var p = GetMipProperties(in tex, mipLevel);

        var pixels = new NativeArray<Color32>(
            p.width * p.height,
            allocator,
            NativeArrayOptions.UninitializedMemory
        );

        try
        {
            GetPixels32(pixels, mipLevel).Complete();
        }
        catch
        {
            pixels.Dispose();
            throw;
        }

        return pixels;
    }

    public virtual JobHandle GetPixels(
        NativeArray<Color> pixels,
        int mipLevel = 0,
        JobHandle dependsOn = default
    )
    {
        dependsOn.Complete();

        var tex = this;
        var p = GetMipProperties(in tex, mipLevel);

        if (pixels.Length != p.width * p.height)
            throw new InvalidOperationException(
                "pixel array was not the right size for this texture"
            );

        int i = 0;
        for (int y = 0; y < p.height; ++y)
        {
            for (int x = 0; x < p.width; ++x)
                pixels[i++] = GetPixel(x, y, mipLevel);
        }

        return default;
    }

    public virtual JobHandle GetPixels32(
        NativeArray<Color32> pixels,
        int mipLevel = 0,
        JobHandle dependsOn = default
    )
    {
        dependsOn.Complete();

        var tex = this;
        var p = GetMipProperties(in tex, mipLevel);

        if (pixels.Length != p.width * p.height)
            throw new InvalidOperationException(
                "pixel array was not the right size for this texture"
            );

        int i = 0;
        for (int y = 0; y < p.height; ++y)
        {
            for (int x = 0; x < p.width; ++x)
                pixels[i++] = GetPixel32(x, y, mipLevel);
        }

        return default;
    }

    public NativeArray<T> GetRawTextureData<T>()
        where T : unmanaged => GetRawTextureData().Reinterpret<T>(sizeof(byte));

    public virtual Texture2D CompileToTexture(bool readable = false)
    {
        var texture = TextureUtils.CreateUninitializedTexture2D(
            Width,
            Height,
            MipCount,
            GraphicsFormatUtility.GetGraphicsFormat(Format, false)
        );
        if (Name is not null)
            texture.name = Name;
        texture.LoadRawTextureData(GetRawTextureData<byte>());
        texture.Apply(false, !readable);
        return texture;
    }

    public virtual void Dispose() { }

    /// <summary>
    /// Called before accessing any texture data. This allows derived classes
    /// to check that the backing data is still valid before we access it.
    /// </summary>
    protected virtual void Validate() { }

    #region Create Methods
    internal interface ICPUTexture2DFactory
    {
        public CPUTexture2D CreateTexture2D<T>(T texture)
            where T : ICPUTexture2D;

        public CPUTexture2D CreateFallback(TextureFormat format);
    }

    /// <summary>
    /// Create a <see cref="CPUTexture2D"/> that wraps a type that implements
    /// <see cref="ICPUTexture2D"/>.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="texture"></param>
    /// <returns></returns>
    public static CPUTexture2D Create<T>(T texture)
        where T : ICPUTexture2D
    {
        return new CPUTexture2D<T>(texture);
    }

    /// <summary>
    /// Create a new CPUTexture2D that wraps an existing texture handle.
    /// </summary>
    /// <param name="handle"></param>
    /// <returns></returns>
    public static CPUTexture2D Create(TextureHandle<Texture2D> handle)
    {
        using var guard = handle;
        var factory = new CPU.TextureHandleWrapper2D.Factory(handle);
        var texture = handle.GetTexture();

        var cpu = Create(
            factory,
            LargeNativeArray<byte>.FromNativeArray(texture.GetRawTextureData<byte>()),
            texture.width,
            texture.height,
            texture.mipmapCount,
            texture.format
        );
        cpu.Name = texture.name;
        return cpu;
    }

    /// <summary>
    /// Create a new CPUTexture2D from an existing <see cref="Texture2D"/>.
    /// </summary>
    /// <param name="texture">The texture that will be wrapped.</param>
    /// <param name="owned">
    ///   Whether the resulting <see cref="CPUTexture2D"/> owns the texture and
    ///   it responsible for destroying it when it is disposed of.
    /// </param>
    /// <returns></returns>
    public static CPUTexture2D Create(Texture2D texture, bool owned = false)
    {
        try
        {
            var factory = new CPU.UnityTexture2D.Factory(texture, owned);

            var cpu = Create(
                factory,
                LargeNativeArray<byte>.FromNativeArray(texture.GetRawTextureData<byte>()),
                texture.width,
                texture.height,
                texture.mipmapCount,
                texture.format
            );
            cpu.Name = texture.name;
            return cpu;
        }
        catch
        {
            if (owned)
                Texture2D.Destroy(texture);
            throw;
        }
    }

    /// <summary>
    /// Create a new CPUTexture2D from a native array containing texture data.
    /// </summary>
    /// <param name="data">The backing array. Ownership of an allocated array transfers
    /// to this method, including on failure. For a borrowed view, the caller must keep
    /// the underlying storage alive until the texture is disposed.</param>
    /// <param name="width">The width of the texture.</param>
    /// <param name="height">The height of the texture.</param>
    /// <param name="mipCount">The number of mipmaps for this texture.</param>
    /// <param name="format">The format of the pixels.</param>
    public static CPUTexture2D Create(
        NativeArray<byte> data,
        int width,
        int height,
        int mipCount,
        TextureFormat format
    )
    {
        var view = LargeNativeArray<byte>.FromNativeArray(data);
        if (data.m_AllocatorLabel is Allocator.None or Allocator.Invalid)
            return Create(view, width, height, mipCount, format);

        try
        {
            var factory = new MemoryTexture2D.Factory<NativeArray<byte>>(data);
            return Create(factory, view, width, height, mipCount, format);
        }
        catch
        {
            data.Dispose();
            throw;
        }
    }

    internal static unsafe CPUTexture2D Create(
        LargeNativeArray<byte> data,
        int width,
        int height,
        int mipCount,
        TextureFormat format
    )
    {
        try
        {
            if (data.Allocator == AllocatorUtil.HGlobal)
            {
                var factory = new HGlobalMemoryTexture2D.Factory(data.GetUnsafePtr());
                var texture = Create(factory, data, width, height, mipCount, format);
                AllocatorUtil.Release(data);
                return texture;
            }

            var memoryFactory = new MemoryTexture2D.Factory<LargeNativeArray<byte>>(data);
            return Create(memoryFactory, data, width, height, mipCount, format);
        }
        catch
        {
            data.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Create a new CPUTexture2D backed by a memory-mapped file.
    /// </summary>
    /// <param name="mmf">The memory-mapped file. Ownership is transferred to the returned texture.</param>
    /// <param name="accessor">The view accessor. Ownership is transferred to the returned texture.</param>
    /// <param name="data">A NativeArray view over the texture data region of the memory-mapped file.</param>
    /// <param name="width">The texture width in pixels.</param>
    /// <param name="height">The texture height in pixels.</param>
    /// <param name="mipCount">The number of mip levels.</param>
    /// <param name="format">The texture format.</param>
    /// <returns>A CPUTexture2D wrapping the data.</returns>
    /// <exception cref="NotSupportedException">Thrown if the format is unsupported. All parameters are disposed before throwing.</exception>
    internal static CPUTexture2D Create(
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor accessor,
        LargeNativeArray<byte> data,
        int width,
        int height,
        int mipCount,
        TextureFormat format
    )
    {
        if (mmf is null)
            throw new ArgumentNullException(nameof(mmf));
        if (accessor is null)
            throw new ArgumentNullException(nameof(accessor));

        var factory = new CPU.MemoryMappedTexture2D.Factory(mmf, accessor);
        return Create(factory, data, width, height, mipCount, format);
    }

    static CPUTexture2D Create<F>(
        F factory,
        LargeNativeArray<byte> data,
        int width,
        int height,
        int mipCount,
        TextureFormat format
    )
        where F : ICPUTexture2DFactory
    {
        return format switch
        {
            TextureFormat.Alpha8 => factory.CreateTexture2D<Alpha8>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.R8 => factory.CreateTexture2D<R8>(new(data, width, height, mipCount)),
            TextureFormat.RG16 => factory.CreateTexture2D<RG16>(new(data, width, height, mipCount)),
            TextureFormat.RGB24 => factory.CreateTexture2D<RGB24>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RGBA32 => factory.CreateTexture2D<RGBA32>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.ARGB32 => factory.CreateTexture2D<ARGB32>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.BGRA32 => factory.CreateTexture2D<BGRA32>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.R16 => factory.CreateTexture2D<R16>(new(data, width, height, mipCount)),
            TextureFormat.RGB565 => factory.CreateTexture2D<RGB565>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RGBA4444 => factory.CreateTexture2D<RGBA4444>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.ARGB4444 => factory.CreateTexture2D<ARGB4444>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RFloat => factory.CreateTexture2D<RFloat>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RGFloat => factory.CreateTexture2D<RGFloat>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RGBAFloat => factory.CreateTexture2D<RGBAFloat>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RHalf => factory.CreateTexture2D<RHalf>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RGHalf => factory.CreateTexture2D<RGHalf>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.RGBAHalf => factory.CreateTexture2D<RGBAHalf>(
                new(data, width, height, mipCount)
            ),
            TextureFormat.DXT1 => factory.CreateTexture2D<DXT1>(new(data, width, height, mipCount)),
            TextureFormat.DXT5 => factory.CreateTexture2D<DXT5>(new(data, width, height, mipCount)),
            TextureFormat.BC4 => factory.CreateTexture2D<BC4>(new(data, width, height, mipCount)),
            TextureFormat.BC5 => factory.CreateTexture2D<BC5>(new(data, width, height, mipCount)),
            TextureFormat.BC7 => factory.CreateTexture2D<BC7>(new(data, width, height, mipCount)),
            TextureFormat.BC6H => factory.CreateTexture2D<BC6H>(new(data, width, height, mipCount)),
            _ => factory.CreateFallback(format),
        };
    }

    static T ThrowNotSupported<T>(
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor accessor,
        TextureFormat format
    )
    {
        accessor?.SafeMemoryMappedViewHandle.ReleasePointer();
        accessor?.Dispose();
        mmf?.Dispose();
        throw new NotSupportedException(
            $"Unsupported texture format for memory-mapped CPU texture: {format}"
        );
    }
    #endregion

    #region Internal Helpers
    struct MipProperties
    {
        public int width;
        public int height;
        public int offset;
    }

    private static MipProperties GetMipProperties<T>(in T tex, int mip)
        where T : ICPUTexture2D
    {
        MipProperties p = new()
        {
            width = tex.Width,
            height = tex.Height,
            offset = 0,
        };

        if (mip >= tex.MipCount)
            ThrowMipCountOutOfRange(in tex, mip);

        while (mip-- > 0)
        {
            p.offset += p.width * p.height;
            p.width = Math.Max(p.width >> 1, 1);
            p.height = Math.Max(p.height >> 1, 1);
        }

        return p;
    }

    /// <summary>
    /// Gets the total texture size, in elements. This is not correct for
    /// compressed block formats.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="tex"></param>
    /// <returns></returns>
    private static int GetTotalSize<T>(in T tex)
        where T : ICPUTexture2D
    {
        ValidateDimensions(tex.Width, tex.Height, tex.MipCount);

        int w = tex.Width;
        int h = tex.Height;
        int size = 0;

        for (int m = tex.MipCount; m > 0; --m)
        {
            size += w * h;
            w = Mathf.Max(w >> 1, 1);
            h = Mathf.Max(h >> 1, 1);
        }

        return size;
    }

    static void ThrowMipCountOutOfRange<T>(in T tex, int mip)
        where T : ICPUTexture2D
    {
        throw new IndexOutOfRangeException($"mip index {mip} is out of range");
    }

    static Color GetPixelBilinear<T>(in T tex, float u, float v, int mipLevel = 0)
        where T : ICPUTexture2D
    {
        // Clamp wrap mode
        u = Mathf.Clamp01(u);
        v = Mathf.Clamp01(v);

        int w = Math.Max(1, tex.Width >> mipLevel);
        int h = Math.Max(1, tex.Height >> mipLevel);

        // Map UV to continuous pixel coordinates
        // Pixel centers are at (i + 0.5) / dimension, so offset by -0.5
        float x = u * w - 0.5f;
        float y = v * h - 0.5f;

        int x0 = Mathf.FloorToInt(x);
        int y0 = Mathf.FloorToInt(y);
        int x1 = x0 + 1;
        int y1 = y0 + 1;

        float fx = x - x0;
        float fy = y - y0;

        // Clamp to valid pixel range
        x0 = Mathf.Clamp(x0, 0, w - 1);
        x1 = Mathf.Clamp(x1, 0, w - 1);
        y0 = Mathf.Clamp(y0, 0, h - 1);
        y1 = Mathf.Clamp(y1, 0, h - 1);

        Color c00 = tex.GetPixel(x0, y0, mipLevel);
        Color c10 = tex.GetPixel(x1, y0, mipLevel);
        Color c01 = tex.GetPixel(x0, y1, mipLevel);
        Color c11 = tex.GetPixel(x1, y1, mipLevel);

        return Color.Lerp(Color.Lerp(c00, c10, fx), Color.Lerp(c01, c11, fx), fy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe NativeArray<T> GetNonOwningNativeArray<T>(NativeArray<T> array)
        where T : unmanaged
    {
        return NativeArraySafety.Wrap<T>(
            NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(array),
            array.Length,
            Allocator.Invalid
        );
    }

    static void GetBlockIndex(
        int width,
        int height,
        int x,
        int y,
        int mipLevel,
        out int blockIndex,
        out int pixelIndex
    )
    {
        int mipWidth = width;
        int mipHeight = height;
        int blockOffset = 0;

        for (int m = 0; m < mipLevel; m++)
        {
            int bw = (mipWidth + 3) / 4;
            int bh = (mipHeight + 3) / 4;
            blockOffset += bw * bh;
            mipWidth = Math.Max(mipWidth >> 1, 1);
            mipHeight = Math.Max(mipHeight >> 1, 1);
        }

        x = Mathf.Clamp(x, 0, mipWidth - 1);
        y = Mathf.Clamp(y, 0, mipHeight - 1);

        int blocksPerRow = (mipWidth + 3) / 4;
        blockIndex = blockOffset + (y / 4) * blocksPerRow + (x / 4);
        pixelIndex = (y % 4) * 4 + (x % 4);
    }

    /// <summary>
    /// The largest width or height a CPU texture may have. This matches
    /// Unity's own texture size limit and keeps every size and pixel index
    /// within an <c>int</c>.
    /// </summary>
    internal const int MaxDimension = 16384;

    /// <summary>
    /// Throw if the dimensions can't describe a real texture. Texture headers
    /// come straight from files on disk, and a size that overflows would let
    /// the decode jobs read past the end of the texture data.
    /// </summary>
    internal static void ValidateDimensions(int width, int height, int mipCount)
    {
        if (width < 1 || width > MaxDimension || height < 1 || height > MaxDimension)
            throw new Exception(
                $"invalid texture dimensions {width}x{height} (each side must be between 1 and {MaxDimension})"
            );

        int maxMipCount = 1;
        for (int size = Math.Max(width, height); size > 1; size >>= 1)
            maxMipCount += 1;

        if (mipCount < 1 || mipCount > maxMipCount)
            throw new Exception(
                $"invalid mip count {mipCount} for a {width}x{height} texture (must be between 1 and {maxMipCount})"
            );
    }

    static int GetTotalBlockCount(int width, int height, int mipCount)
    {
        ValidateDimensions(width, height, mipCount);

        int count = 0;
        for (int m = 0; m < mipCount; m++)
        {
            int bw = (width + 3) / 4;
            int bh = (height + 3) / 4;
            count += bw * bh;
            width = Math.Max(width >> 1, 1);
            height = Math.Max(height >> 1, 1);
        }
        return count;
    }

    static void GetBlockMipProperties(
        int width,
        int height,
        int mipLevel,
        out int mipWidth,
        out int mipHeight,
        out int blockOffset,
        out int blocksPerRow,
        out int blockCount
    )
    {
        mipWidth = width;
        mipHeight = height;
        blockOffset = 0;

        for (int m = 0; m < mipLevel; m++)
        {
            int bw = (mipWidth + 3) / 4;
            int bh = (mipHeight + 3) / 4;
            blockOffset += bw * bh;
            mipWidth = Math.Max(mipWidth >> 1, 1);
            mipHeight = Math.Max(mipHeight >> 1, 1);
        }

        blocksPerRow = (mipWidth + 3) / 4;
        blockCount = blocksPerRow * ((mipHeight + 3) / 4);
    }

    private protected static Texture2D CloneReadableTexture(Texture2D src, bool readable = false)
    {
        if (SystemInfo.copyTextureSupport.HasFlag(CopyTextureSupport.Basic))
        {
            var copy = TextureUtils.CreateUninitializedTexture2D(
                src.width,
                src.height,
                src.mipmapCount,
                src.graphicsFormat
            );
            copy.name = src.name;
            copy.anisoLevel = src.anisoLevel;

            if (!readable)
                copy.Apply(false, true);

            Graphics.CopyTexture(src, copy);
            return copy;
        }
        else
        {
            var copy = Texture2D.Instantiate(src);
            copy.name = src.name;
            if (!readable)
                copy.Apply(false, true);
            return copy;
        }
    }

    static NativeArray<Color> GetPixels<TTex, TData, TJob>(
        in TTex texture,
        int mipLevel,
        Allocator allocator,
        Func<NativeArray<TData>, NativeArray<Color>, TJob> jobFunc
    )
        where TTex : ICPUTexture2D
        where TJob : struct, IJobParallelForBatch
        where TData : unmanaged
    {
        var info = GetMipProperties(in texture, mipLevel);
        var pixels = new NativeArray<Color>(
            info.width * info.height,
            allocator,
            NativeArrayOptions.UninitializedMemory
        );

        try
        {
            GetPixels(in texture, pixels, mipLevel, default, jobFunc)
                .Complete();

            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    static NativeArray<Color32> GetPixels32<TTex, TData, TJob>(
        in TTex texture,
        int mipLevel,
        Allocator allocator,
        Func<NativeArray<TData>, NativeArray<Color32>, TJob> jobFunc
    )
        where TTex : ICPUTexture2D
        where TJob : struct, IJobParallelForBatch
        where TData : unmanaged
    {
        var info = GetMipProperties(in texture, mipLevel);
        var pixels = new NativeArray<Color32>(
            info.width * info.height,
            allocator,
            NativeArrayOptions.UninitializedMemory
        );

        try
        {
            GetPixels32(in texture, pixels, mipLevel, default, jobFunc)
                .Complete();

            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    static NativeArray<Color> GetBlockPixels<TTex, TBlock, TJob>(
        in TTex texture,
        int mipLevel,
        Allocator allocator,
        Func<NativeArray<TBlock>, TJob> func
    )
        where TTex : ICPUTexture2D
        where TBlock : unmanaged
        where TJob : struct, IGetPixelsBlockJob
    {
        GetBlockMipProperties(
            texture.Width,
            texture.Height,
            mipLevel,
            out int mipWidth,
            out int mipHeight,
            out int blockOffset,
            out int blocksPerRow,
            out int blockCount
        );

        var pixels = new NativeArray<Color>(
            mipWidth * mipHeight,
            allocator,
            NativeArrayOptions.UninitializedMemory
        );

        try
        {
            var blocks = texture.GetRawTextureData<TBlock>().GetSubArray(blockOffset, blockCount);
            var job = func(blocks);

            job.Schedule(blocksPerRow, mipWidth, mipHeight, pixels).Complete();
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    static NativeArray<Color32> GetBlockPixels32<TTex, TBlock, TJob>(
        in TTex texture,
        int mipLevel,
        Allocator allocator,
        Func<NativeArray<TBlock>, TJob> func
    )
        where TTex : ICPUTexture2D
        where TBlock : unmanaged
        where TJob : struct, IGetPixelsBlockJob
    {
        GetBlockMipProperties(
            texture.Width,
            texture.Height,
            mipLevel,
            out int mipWidth,
            out int mipHeight,
            out int blockOffset,
            out int blocksPerRow,
            out int blockCount
        );

        var pixels = new NativeArray<Color32>(
            mipWidth * mipHeight,
            allocator,
            NativeArrayOptions.UninitializedMemory
        );

        try
        {
            var blocks = texture.GetRawTextureData<TBlock>().GetSubArray(blockOffset, blockCount);
            var job = func(blocks);

            job.Schedule(blocksPerRow, mipWidth, mipHeight, pixels).Complete();
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    static JobHandle GetPixels<TTex, TData, TJob>(
        in TTex texture,
        NativeArray<Color> pixels,
        int mipLevel,
        JobHandle dependsOn,
        Func<NativeArray<TData>, NativeArray<Color>, TJob> jobFunc
    )
        where TTex : ICPUTexture2D
        where TJob : struct, IJobParallelForBatch
        where TData : unmanaged
    {
        var info = GetMipProperties(in texture, mipLevel);
        if (pixels.Length != info.width * info.height)
            throw new InvalidOperationException("pixel length did not match mipmap size");

        var data = texture.GetRawTextureData<TData>().GetSubArray(info.offset, pixels.Length);
        return jobFunc(data, pixels).ScheduleBatch(pixels.Length, 4096, dependsOn);
    }

    static JobHandle GetPixels32<TTex, TData, TJob>(
        in TTex texture,
        NativeArray<Color32> pixels,
        int mipLevel,
        JobHandle dependsOn,
        Func<NativeArray<TData>, NativeArray<Color32>, TJob> jobFunc
    )
        where TTex : ICPUTexture2D
        where TJob : struct, IJobParallelForBatch
        where TData : unmanaged
    {
        var info = GetMipProperties(in texture, mipLevel);
        if (pixels.Length != info.width * info.height)
            throw new InvalidOperationException("pixel length did not match mipmap size");

        var data = texture.GetRawTextureData<TData>().GetSubArray(info.offset, pixels.Length);
        return jobFunc(data, pixels).ScheduleBatch(pixels.Length, 4096, dependsOn);
    }

    static JobHandle GetBlockPixels<TTex, TBlock, TJob>(
        in TTex texture,
        NativeArray<Color> pixels,
        int mipLevel,
        JobHandle dependsOn,
        Func<NativeArray<TBlock>, TJob> func
    )
        where TTex : ICPUTexture2D
        where TBlock : unmanaged
        where TJob : struct, IGetPixelsBlockJob
    {
        GetBlockMipProperties(
            texture.Width,
            texture.Height,
            mipLevel,
            out int mipWidth,
            out int mipHeight,
            out int blockOffset,
            out int blocksPerRow,
            out int blockCount
        );
        
        if (pixels.Length != mipWidth * mipHeight)
            throw new InvalidOperationException("pixel length did not match mipmap size");

        var blocks = texture.GetRawTextureData<TBlock>().GetSubArray(blockOffset, blockCount);
        var job = func(blocks);
        return job.Schedule(blocksPerRow, mipWidth, mipHeight, pixels, dependsOn);
    }

    static JobHandle GetBlockPixels32<TTex, TBlock, TJob>(
        in TTex texture,
        NativeArray<Color32> pixels,
        int mipLevel,
        JobHandle dependsOn,
        Func<NativeArray<TBlock>, TJob> func
    )
        where TTex : ICPUTexture2D
        where TBlock : unmanaged
        where TJob : struct, IGetPixelsBlockJob
    {
        GetBlockMipProperties(
            texture.Width,
            texture.Height,
            mipLevel,
            out int mipWidth,
            out int mipHeight,
            out int blockOffset,
            out int blocksPerRow,
            out int blockCount
        );
        
        if (pixels.Length != mipWidth * mipHeight)
            throw new InvalidOperationException("pixel length did not match mipmap size");

        var blocks = texture.GetRawTextureData<TBlock>().GetSubArray(blockOffset, blockCount);
        var job = func(blocks);
        return job.Schedule(blocksPerRow, mipWidth, mipHeight, pixels, dependsOn);
    }

    #endregion
}

/// <summary>
/// A <see cref="CPUTexture2D"/> that wraps an existing implementation of
/// <see cref="ICPUTexture2D"/>.
/// </summary>
///
/// <remarks>
/// This is meant to allow you to easily implement <see cref="CPUTexture2D"/>
/// variants that acquire the texture data from some other object. It takes
/// care of implementing all the necessary methods, while allowing you to
/// override <see cref="Dispose"/> for your own data.
/// </remarks>
public class CPUTexture2D<TTexture>(TTexture texture) : CPUTexture2D
    where TTexture : ICPUTexture2D
{
    TTexture texture = texture;

    public sealed override int Width => texture.Width;
    public sealed override int Height => texture.Height;
    public sealed override int MipCount => texture.MipCount;
    public sealed override TextureFormat Format => texture.Format;
    public TTexture Texture => texture;

    public sealed override Color GetPixel(int x, int y, int mipLevel = 0)
    {
        Validate();
        return texture.GetPixel(x, y, mipLevel);
    }

    public sealed override Color32 GetPixel32(int x, int y, int mipLevel = 0)
    {
        Validate();
        return texture.GetPixel32(x, y, mipLevel);
    }

    public sealed override Color GetPixelBilinear(float u, float v, int mipLevel = 0)
    {
        Validate();
        return texture.GetPixelBilinear(u, v, mipLevel);
    }

    public sealed override NativeArray<byte> GetRawTextureData()
    {
        Validate();
        return texture.GetRawTextureData<byte>();
    }

    public sealed override JobHandle GetPixels(
        NativeArray<Color> pixels,
        int mipLevel = 0,
        JobHandle dependsOn = default
    )
    {
        Validate();
        if (GetPixelsFunc is not null)
            return GetPixelsFunc(ref texture, pixels, mipLevel, dependsOn);
        return base.GetPixels(pixels, mipLevel, dependsOn);
    }

    public sealed override JobHandle GetPixels32(
        NativeArray<Color32> pixels,
        int mipLevel = 0,
        JobHandle dependsOn = default
    )
    {
        Validate();
        if (GetPixels32Func is not null)
            return GetPixels32Func(ref texture, pixels, mipLevel, dependsOn);
        return base.GetPixels32(pixels, mipLevel, dependsOn);
    }

    public override Texture2D CompileToTexture(bool readable = false)
    {
        Validate();
        if (CompileToTextureFunc is not null)
        {
            var result = CompileToTextureFunc(ref texture, readable);
            if (Name is not null)
                result.name = Name;
            return result;
        }

        if (Format == default)
            throw new NotSupportedException(
                $"Cannot compile a texture format accessor of type {typeof(TTexture).Name} to a Texture2D"
            );

        return base.CompileToTexture();
    }

    public override void Dispose()
    {
        DisposeFunc?.Invoke(ref texture);
        texture = default;
    }

    #region CompileToTexture Helpers
    delegate Texture2D CompileToTextureDelegate(ref TTexture texture, bool readable);

    static readonly CompileToTextureDelegate CompileToTextureFunc = MakeCompileToTextureDelegate();

    static CompileToTextureDelegate MakeCompileToTextureDelegate()
    {
        if (!typeof(ICompileToTexture).IsAssignableFrom(typeof(TTexture)))
            return null;

        var method = typeof(CPUTexture2D<TTexture>)
            .GetMethod(nameof(DoCompileToTexture), BindingFlags.Static | BindingFlags.NonPublic)
            .MakeGenericMethod(typeof(TTexture));

        return (CompileToTextureDelegate)
            Delegate.CreateDelegate(typeof(CompileToTextureDelegate), method);
    }

    static Texture2D DoCompileToTexture<T>(ref T texture, bool readable)
        where T : ICompileToTexture
    {
        return texture.CompileToTexture(readable);
    }
    #endregion

    #region GetPixels Helpers
    delegate JobHandle GetPixelsDelegate(
        ref TTexture texture,
        NativeArray<Color> pixels,
        int mipLevel,
        JobHandle dependsOn
    );
    delegate JobHandle GetPixels32Delegate(
        ref TTexture texture,
        NativeArray<Color32> pixels,
        int mipLevel,
        JobHandle dependsOn
    );

    static readonly GetPixelsDelegate GetPixelsFunc = MakeGetPixelsDelegate();
    static readonly GetPixels32Delegate GetPixels32Func = MakeGetPixels32Delegate();

    static GetPixelsDelegate MakeGetPixelsDelegate()
    {
        if (!typeof(IGetPixelsV2).IsAssignableFrom(typeof(TTexture)))
            return null;

        var method = typeof(CPUTexture2D<TTexture>)
            .GetMethod(nameof(DoGetPixels), BindingFlags.Static | BindingFlags.NonPublic)
            .MakeGenericMethod(typeof(TTexture));

        return (GetPixelsDelegate)Delegate.CreateDelegate(typeof(GetPixelsDelegate), method);
    }

    static GetPixels32Delegate MakeGetPixels32Delegate()
    {
        if (!typeof(IGetPixelsV2).IsAssignableFrom(typeof(TTexture)))
            return null;

        var method = typeof(CPUTexture2D<TTexture>)
            .GetMethod(nameof(DoGetPixels32), BindingFlags.Static | BindingFlags.NonPublic)
            .MakeGenericMethod(typeof(TTexture));

        return (GetPixels32Delegate)Delegate.CreateDelegate(typeof(GetPixels32Delegate), method);
    }

    static JobHandle DoGetPixels<T>(
        ref T texture,
        NativeArray<Color> pixels,
        int mipLevel,
        JobHandle dependsOn
    )
        where T : IGetPixelsV2
    {
        return texture.GetPixels(pixels, mipLevel, dependsOn);
    }

    static JobHandle DoGetPixels32<T>(
        ref T texture,
        NativeArray<Color32> pixels,
        int mipLevel,
        JobHandle dependsOn
    )
        where T : IGetPixelsV2
    {
        return texture.GetPixels32(pixels, mipLevel, dependsOn);
    }
    #endregion

    #region Dispose Helpers
    delegate void DisposeDelegate(ref TTexture texture);

    static readonly DisposeDelegate DisposeFunc = MakeDisposeDelegate();

    static DisposeDelegate MakeDisposeDelegate()
    {
        if (!typeof(IDisposable).IsAssignableFrom(typeof(TTexture)))
            return null;

        var method = typeof(CPUTexture2D<TTexture>)
            .GetMethod(nameof(DoDispose), BindingFlags.Static | BindingFlags.NonPublic)
            .MakeGenericMethod(typeof(TTexture));

        return (DisposeDelegate)Delegate.CreateDelegate(typeof(DisposeDelegate), method);
    }

    static void DoDispose<T>(ref T value)
        where T : IDisposable
    {
        value.Dispose();
    }
    #endregion
}
