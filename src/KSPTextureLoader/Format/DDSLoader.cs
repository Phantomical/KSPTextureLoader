using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading.Tasks;
using DDSHeaders;
using KSPTextureLoader.Burst;
using KSPTextureLoader.Format.Bundle;
using KSPTextureLoader.Format.DDS;
using KSPTextureLoader.Jobs;
using KSPTextureLoader.Utils;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using static KSPTextureLoader.Format.DDS.DDSUtil;

namespace KSPTextureLoader.Format;

internal static class DDSLoader
{
    static readonly ProfilerMarker TextureApplyMarker = new("Texture.Apply");

    internal enum DDSTextureType
    {
        Texture2D,
        Texture3D,
        Texture2DArray,
        Cubemap,
        CubemapArray,
    }

    #region ReadFileHeader
    static FileInfo ReadFileHeader(string diskPath)
    {
        using var scope = ReadFileHeaderMarker.Auto();
        using var file = File.OpenRead(diskPath);

        var br = new BinaryReader(file);
        return ReadFileHeader(br, file.Length);
    }

    static FileInfo ReadFileHeader(BinaryReader br, long fileLength)
    {
        var magic = br.ReadUInt32();
        if (magic != DDSValues.uintMagic)
            throw new Exception("Invalid DDS file: incorrect magic number");

        DDSHeader header = new(br);
        DDSHeaderDX10 header10 = null;

        // file.Position doesn't reliably return the amount of bytes read
        // under certain conditions on some systems. To avoid this being an
        // issue we manually track the offset ourselves.
        long fileOffset = 128;
        if (header.ddspf.dwFourCC == DDSValues.uintDX10)
        {
            header10 = new DDSHeaderDX10(br);
            fileOffset += 20;
        }

        if (header.dwSize != 124)
            throw new Exception("Invalid DDS file: incorrect header size");
        if (header.ddspf.dwSize != 32)
            throw new Exception("Invalid DDS file: invalid pixel format size");

        long remainingLength = fileLength - fileOffset;

        return new()
        {
            header = header,
            header10 = header10,
            fileLength = remainingLength,
            dataOffset = fileOffset,
        };
    }

    internal static Task<FileInfo> ReadFileHeaderAsync(string diskPath)
    {
        return Task.Run(() => ReadFileHeader(diskPath));
    }
    #endregion

    #region ReadTextureMetadata
    internal enum KopernicusPaletteType
    {
        None,
        Palette4,
        Palette8,
    }

    internal struct TextureMetadata
    {
        public Task<LargeNativeArray<byte>> data;
        public GraphicsFormat format;
        public int width;
        public int height;
        public int depth;
        public int arraySize;
        public int mipCount;
        public DDSTextureType type;
        public KopernicusPaletteType paletteType;
    }

    internal static Task<TextureMetadata> GetTextureMetadata<T>(
        Task<FileInfo> infoTask,
        Task<LargeNativeArray<byte>> dataTask,
        TextureLoadOptions options
    )
        where T : Texture
    {
        return Task.Run(async () =>
        {
            using var dguard = new TaskArrayDisposeGuard(dataTask);
            var info = await infoTask;

            DDSHeader header = info.header;
            DDSHeaderDX10 header10 = info.header10;

            GraphicsFormat format;
            var height = (int)header.dwHeight;
            var width = (int)header.dwWidth;
            var depth = (int)header.dwDepth;
            var arraySize = 1;
            var mipCount = (int)header.dwMipMapCount;
            if (mipCount == 0)
                mipCount = 1;
            var type = DDSTextureType.Texture2D;
            var paletteType = KopernicusPaletteType.None;
            var flags = (DDS_HEADER_FLAGS)header.dwFlags;

            if (header10 is not null)
            {
                arraySize = (int)header10.arraySize;
                if (arraySize == 0)
                    throw new Exception("Invalid DDS file: DX10 array size is 0");

                format = GetDxgiGraphicsFormat(header10.dxgiFormat);
                switch (header10.resourceDimension)
                {
                    case D3D10_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE1D:
                        if (flags.HasFlag(DDS_HEADER_FLAGS.HEIGHT) && height != 1)
                            throw new Exception(
                                "Invalid DDS file: resource dimension is TEXTURE1D but height is not 1"
                            );

                        height = depth = 1;

                        if (arraySize > 1)
                            throw new Exception(
                                "1D texture arrays are not supported. Use a 2D texture array instead"
                            );

                        type = DDSTextureType.Texture2D;
                        break;

                    case D3D10_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D:
                        if (header10.miscFlag.HasFlag((DDSHeaderDX10MiscFlags)0x4)) // D3D11_RESOURCE_MISC_TEXTURECUBE
                        {
                            arraySize *= 6;

                            if (arraySize == 6 && typeof(T) != typeof(CubemapArray))
                                type = DDSTextureType.Cubemap;
                            else
                                type = DDSTextureType.CubemapArray;

                            if (width != height)
                                throw new Exception(
                                    "Invalid DDS file: texture is a cubemap but width and height are not equal"
                                );
                        }
                        else if (arraySize == 1 && typeof(T) != typeof(Texture2DArray))
                        {
                            type = DDSTextureType.Texture2D;
                        }
                        else
                        {
                            type = DDSTextureType.Texture2DArray;
                        }
                        break;

                    case D3D10_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE3D:
                        if (!((DDS_HEADER_FLAGS)header.dwFlags).HasFlag(DDS_HEADER_FLAGS.DEPTH))
                            throw new Exception(
                                "Invalid DDS file: resource dimension is TEXTURE3D but DDS_HEADER_FLAG_DEPTH is not set"
                            );

                        if (arraySize > 1)
                            throw new Exception("Texture3D arrays are not supported");

                        type = DDSTextureType.Texture3D;
                        break;

                    default:
                        throw new Exception(
                            $"Unsupported DDS resource dimension: {header10.resourceDimension}"
                        );
                }
            }
            else
            {
                format = GetDDSPixelGraphicsFormat(header.ddspf);

                if (format == GraphicsFormat.None)
                {
                    // Try using Kopernicus' special palette based formats.
                    // Pass through the raw palette data; LoadTexture will decode
                    // it to RGBA32 before uploading to the GPU.
                    if (header.ddspf.dwRGBBitCount == 4)
                    {
                        var expected = width * height / 2 + 16 * 4;
                        if (info.fileLength != expected)
                            throw new Exception(
                                "Unsupported DDS file: no recognized format (tried 4bpp palette image, but file size was not correct)"
                            );

                        paletteType = KopernicusPaletteType.Palette4;
                    }
                    else if (header.ddspf.dwRGBBitCount == 8)
                    {
                        var expected = width * height + 256 * 4;
                        if (info.fileLength != expected)
                            throw new Exception(
                                "Unsupported DDS file: no recognized format (tried 8bpp palette image, but file size was not correct)"
                            );

                        paletteType = KopernicusPaletteType.Palette8;
                    }
                    else
                    {
                        throw new Exception("Unsupported DDS file: no recognized format");
                    }
                }

                if (flags.HasFlag(DDS_HEADER_FLAGS.DEPTH))
                {
                    type = DDSTextureType.Texture3D;
                }
                else
                {
                    if (header.dwCaps2.HasFlag(DDSPixelFormatCaps2.CUBEMAP))
                    {
                        const DDSPixelFormatCaps2 CUBEMAP_ALLFACES =
                            DDSPixelFormatCaps2.CUBEMAP_POSITIVEX
                            | DDSPixelFormatCaps2.CUBEMAP_NEGATIVEX
                            | DDSPixelFormatCaps2.CUBEMAP_POSITIVEY
                            | DDSPixelFormatCaps2.CUBEMAP_NEGATIVEY
                            | DDSPixelFormatCaps2.CUBEMAP_POSITIVEZ
                            | DDSPixelFormatCaps2.CUBEMAP_NEGATIVEZ;

                        if (!header.dwCaps2.HasFlag(CUBEMAP_ALLFACES))
                            throw new Exception(
                                "Unsupported DDS file: cubemap textures must have all cubemap faces"
                            );

                        arraySize = 6;
                        type = DDSTextureType.Cubemap;
                    }

                    depth = 1;
                }
            }

            if (paletteType == KopernicusPaletteType.None && options.Linear is bool linear)
            {
                var tformat = GraphicsFormatUtility.GetTextureFormat(format);
                format = GraphicsFormatUtility.GetGraphicsFormat(tformat, isSRGB: !linear);
            }

            dguard.data = null;
            return new TextureMetadata
            {
                data = dataTask,
                format = format,
                width = width,
                height = height,
                depth = depth,
                arraySize = arraySize,
                mipCount = mipCount,
                type = type,
                paletteType = paletteType,
            };
        });
    }

    internal class TaskArrayDisposeGuard(Task<LargeNativeArray<byte>> data) : IDisposable
    {
        public Task<LargeNativeArray<byte>> data = data;

        public void AddDependency(Task task)
        {
            var prev = data;
            data = Task.Run(async () =>
            {
                try
                {
                    await task;
                }
                catch { }
                return await prev;
            });
        }

        public void Dispose()
        {
            if (data is null)
                return;

            var task = data;
            Task.Run(async () =>
            {
                try
                {
                    var buffer = await task;
                    buffer.DisposeExt();
                }
                catch { }
            });
            data = null;
        }
    }
    #endregion

    #region LoadTexture
    public static Task LoadTexture<T>(TextureHandleImpl handle, TextureLoadOptions options)
        where T : Texture
    {
        return Task.Run(() =>
        {
            var diskPath = Path.Combine(PathUtil.GameDataDir, handle.Path);
            var infoTask = ReadFileHeaderAsync(diskPath);
            var metadataTask = GetTextureMetadata<T>(infoTask, dataTask: null, options);

            return LoadTextureBackground<T>(handle, options, diskPath, infoTask, metadataTask);
        });
    }

    static async Task LoadTextureBackground<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        string diskPath,
        Task<FileInfo> infoTask,
        Task<TextureMetadata> metadataTask
    )
        where T : Texture
    {
        var metadata = await metadataTask;
        var info = await infoTask;

        // The pixel bytes are not read here: the streamed bundle path reads
        // them straight from the file, and the other paths materialize them on
        // demand through the source.
        var source = new PixelDataSource(diskPath, info.dataOffset, info.fileLength);

        await LoadTextureFromSource<T>(handle, metadata, options, source);
    }

    internal static async Task LoadTextureFromSource<T>(
        ITextureDestination handle,
        TextureMetadata metadata,
        TextureLoadOptions options,
        PixelDataSource source
    )
        where T : Texture
    {
        try
        {
            if (metadata.paletteType != KopernicusPaletteType.None)
            {
                source = new PixelDataSource(
                    DecodePaletteToRGBA32(metadata, source.TakeData()),
                    (long)metadata.width * metadata.height * 4
                );

                var format = GraphicsFormat.R8G8B8A8_SRGB;
                if (options.Linear is bool linear)
                {
                    var tformat = GraphicsFormatUtility.GetTextureFormat(format);
                    format = GraphicsFormatUtility.GetGraphicsFormat(tformat, isSRGB: !linear);
                }
                metadata.format = format;
            }

#if UNITY_6_7
            // Unity 6.7 cannot create block-compressed textures whose size is
            // not a multiple of the block size, so decompress those instead.
            if (
                BlockDecompression.NeedsDecompression(
                    metadata.format,
                    metadata.width,
                    metadata.height
                )
            )
            {
                source = BlockDecompression.Decompress(handle.Path, ref metadata, source);
            }
#endif

            switch (metadata.type)
            {
                case DDSTextureType.Texture2D:
                    if (typeof(T) == typeof(Texture2DArray))
                    {
                        metadata.arraySize = 1;
                        goto case DDSTextureType.Texture2DArray;
                    }

                    await LoadTexture2D<T>(handle, options, metadata, source);
                    break;

                case DDSTextureType.Texture2DArray:
                    await LoadTexture2DArray<T>(handle, options, metadata, source);
                    break;

                case DDSTextureType.Cubemap:
                    if (typeof(T) == typeof(CubemapArray))
                        goto case DDSTextureType.CubemapArray;

                    await LoadTextureCubemap<T>(handle, options, metadata, source);
                    break;

                case DDSTextureType.CubemapArray:
                    await LoadTextureCubemapArray<T>(handle, options, metadata, source);
                    break;

                case DDSTextureType.Texture3D:
                    await LoadTexture3D<T>(handle, options, metadata, source);
                    break;

                default:
                    throw new NotImplementedException($"Unknown texture type {metadata.type}");
            }
        }
        catch
        {
            source.Release();
            throw;
        }
    }

    static Task<LargeNativeArray<byte>> DecodePaletteToRGBA32(
        TextureMetadata metadata,
        Task<LargeNativeArray<byte>> rawDataTask
    )
    {
        int width = metadata.width;
        int height = metadata.height;
        var paletteType = metadata.paletteType;
        return Task.Run(async () =>
        {
            using var rawGuard = new TaskArrayDisposeGuard(rawDataTask);
            var rawData = await rawDataTask;
            var output = AllocatorUtil.CreateNativeArrayHGlobal<Color32>(
                checked((long)width * height),
                NativeArrayOptions.UninitializedMemory
            );
            try
            {
                await Decode(output.AsNativeArray());
                return output.Reinterpret<byte>();
            }
            catch
            {
                output.DisposeExt();
                throw;
            }

            Task Decode(NativeArray<Color32> colors) =>
                paletteType switch
                {
                    KopernicusPaletteType.Palette4 => AsyncUtil.ScheduleAndWait(
                        new DecodeKopernicusPalette4bitJob
                        {
                            data = rawData.GetSubArray(0, 16 * 4 + width * height / 2),
                            colors = colors,
                        },
                        width * height / 2,
                        4096
                    ),
                    KopernicusPaletteType.Palette8 => AsyncUtil.ScheduleAndWait(
                        new DecodeKopernicusPalette8bitJob
                        {
                            data = rawData.GetSubArray(0, 256 * 4 + width * height),
                            colors = colors,
                        },
                        width * height,
                        4096
                    ),
                    _ => throw new InvalidOperationException(
                        $"Unknown palette type: {paletteType}"
                    ),
                };
        });
    }

    static readonly ProfilerMarker LoadTextureDataMarker = new("LoadTextureData");

    /// <summary>
    /// Whether to load this texture by wrapping it in an in-memory asset bundle.
    /// </summary>
    static bool ShouldLoadViaBundle(
        TextureLoadOptions options,
        long pixelDataSize,
        GraphicsFormat format,
        int width,
        int height
    )
    {
        // Unity won't start the asset bundle load until the next frame, so there's
        // no point in making use of one if we're not at least async.
        if (options.Hint > TextureLoadHint.BatchAsynchronous)
            return false;

        // If the texture is readable then unity doesn't upload it in the
        // background and so there is really no purpose in going through the
        // asset bundle pipeline.
        if (!options.Unreadable)
            return false;

        // Unity will crash when running on DX12/Vulkan if the texture size is not
        // a multiple of the block size and it is uploading the texture in the
        // background.
        if (!IsMultipleOfBlockSize(format, width, height))
            return false;

        // Unity only supports bundles that are max 4GB in size, anything larger
        // than that needs to go through a different path.
        return pixelDataSize < uint.MaxValue - (1 << 20);
    }

    static bool IsMultipleOfBlockSize(GraphicsFormat format, int width, int height)
    {
        if (!GraphicsFormatUtility.IsCompressedFormat(format))
            return true;

        int blockWidth = (int)GraphicsFormatUtility.GetBlockWidth(format);
        int blockHeight = (int)GraphicsFormatUtility.GetBlockHeight(format);
        return width % blockWidth == 0 && height % blockHeight == 0;
    }

    // KSP's lowest texture quality setting drops the top three mips.
    const int MaxMipmapLimit = 3;

    /// <summary>
    /// Can the texture quality setting drop mips from a texture loaded from a bundle?
    /// </summary>
    ///
    /// <remarks>
    /// Unity creates the texture starting at the first mip it keeps. The graphics
    /// API refuses a block compressed texture whose top mip is not a whole number
    /// of blocks, and Unity then crashes on the render thread.
    /// </remarks>
    static bool SupportsMipmapLimit(GraphicsFormat format, int width, int height, int mipCount)
    {
        // Keep the 4x4 safety requirement for uncompressed formats too: these
        // can now reach the bundle path, including decoded palette textures.
        int blockWidth = Math.Max(4, (int)GraphicsFormatUtility.GetBlockWidth(format));
        int blockHeight = Math.Max(4, (int)GraphicsFormatUtility.GetBlockHeight(format));
        int lastMip = Math.Min(MaxMipmapLimit, mipCount - 1);

        for (int mip = 0; mip <= lastMip; ++mip)
        {
            int mipWidth = Math.Max(width >> mip, 1);
            int mipHeight = Math.Max(height >> mip, 1);
            if (mipWidth % blockWidth != 0 || mipHeight % blockHeight != 0)
                return false;
        }

        return true;
    }

    /// <summary>
    /// The classic Texture2D/Cubemap objects serialize a legacy
    /// <see cref="TextureFormat"/> plus a color space; only graphics formats
    /// that survive the round-trip can go through the bundle path.
    /// </summary>
    static bool TryGetClassicFormat(
        GraphicsFormat format,
        out int textureFormat,
        out int colorSpace
    )
    {
        var tf = GraphicsFormatUtility.GetTextureFormat(format);
        bool srgb = GraphicsFormatUtility.IsSRGBFormat(format);
        textureFormat = (int)tf;
        colorSpace = srgb ? 1 : 0;
        return GraphicsFormatUtility.GetGraphicsFormat(tf, srgb) == format;
    }

    // Runs on a background thread; only the bundle mount and SetTexture touch
    // the main thread.
    static async Task LoadTextureViaBundle<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        TextureBundleBuilder.TextureRequest request,
        PixelDataSource source,
        long pixelDataSize
    )
        where T : Texture
    {
        if (source.Length < pixelDataSize)
            throw new Exception("Invalid DDS file: not enough data for specified texture size");

        TextureBundleBuilder.Built built;
        BundleStream stream = null;
        if (
            source.FilePath is string filePath
            && source.FileOffset + pixelDataSize <= uint.MaxValue
        )
        {
            // File-backed pixels: point the bundle's m_StreamData straight at
            // the file and let Unity read the bytes itself. The whole bundle
            // is the ~1 KB prefix; no stream needs to be kept alive.
            built = TextureBundleBuilder.Build(request, pixelDataSize, filePath, source.FileOffset);
        }
        else
        {
            request.IgnoreMipmapLimit = true;
            built = TextureBundleBuilder.Build(request, pixelDataSize);

            // For palette textures this waits on the decoded pixels, whose
            // decode jobs are scheduled on the main thread.
            var (payload, payloadOffset) = await source.OpenStreamAsync();
            stream = new BundleStream(built.Prefix, payload, payloadOffset, pixelDataSize);
        }

        LogBundleBuilt(request, pixelDataSize, built);

        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            var texture = await TextureBundleLoader.LoadOnMainThread(built, stream);
            handle.SetTexture<T>(texture, options);
        });
    }

    static void LogBundleBuilt(
        TextureBundleBuilder.TextureRequest request,
        long pixelDataSize,
        TextureBundleBuilder.Built built
    )
    {
        if (Config.Instance.DebugMode < DebugLevel.Debug)
            return;

        _ = AsyncUtil.LaunchMainThreadTask(() =>
            Debug.Log(
                $"[KSPTextureLoader] Built streamed bundle for \"{request.Name}\": "
                    + $"{request.Width}x{request.Height}x{request.Depth}, {request.MipCount} mips, "
                    + $"{pixelDataSize} pixel bytes, {built.Prefix.Length} byte prefix"
            )
        );
    }

    static async Task LoadTexture2D<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        TextureMetadata metadata,
        PixelDataSource source
    )
        where T : Texture
    {
        bool unreadable = !TextureLoader.Texture2DShouldBeReadable<T>(options);
        var width = metadata.width;
        var height = metadata.height;
        var mipCount = metadata.mipCount;
        var format = metadata.format;

        // Prefer a native texture upload if available.
        if (DX11.SupportsAsyncUpload(width, height, format))
        {
            await AsyncUtil.LaunchMainThreadTask(() =>
                DX11.UploadTexture2DAsync<T>(handle, options, metadata, source.TakeData())
            );
            return;
        }

        // Otherwise load through a streamed asset bundle if possible.
        long pixelDataSize = GetFaceMipChainSize(width, height, mipCount, format);
        if (
            ShouldLoadViaBundle(options, pixelDataSize, format, width, height)
            && TryGetClassicFormat(format, out int textureFormat, out int colorSpace)
        )
        {
            await LoadTextureViaBundle<T>(
                handle,
                options,
                new TextureBundleBuilder.TextureRequest
                {
                    ClassId = SerializedTypeTrees.Texture2DClassId,
                    Name = handle.Path,
                    Width = width,
                    Height = height,
                    MipCount = mipCount,
                    Format = textureFormat,
                    ColorSpace = colorSpace,
                    Readable = !unreadable,
                    IgnoreMipmapLimit = !SupportsMipmapLimit(format, width, height, mipCount),
                },
                source,
                pixelDataSize
            );
            return;
        }

        var dataTask = source.TakeData();
        using var dguard = new TaskArrayDisposeGuard(dataTask);
        var texGuard = new TextureDisposeGuard(null);
        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            var texture = TextureUtils.CreateUninitializedTexture2D(
                width,
                height,
                mipCount,
                format
            );
            using var _guard = texGuard;
            texGuard.Set(texture);

            if (options.Hint == TextureLoadHint.Synchronous)
            {
                var data = await dataTask;

                using var scope = LoadTextureDataMarker.Auto();
                texture.LoadRawTextureData(data.AsNativeArray());
            }
            else
            {
#if !KSP_RETOOLED
                // This will wait until the texture has been uploaded by the graphics
                // and so it won't make a copy if we call GetRawTextureData.
                await AsyncUtil.RunOnGraphicsThread(static () => { });
#endif

                var texdata = texture.GetRawTextureData<byte>();
                await Task.Run(async () =>
                {
                    var data = await dataTask;

                    using var scope = LoadTextureDataMarker.Auto();

                    if (data.Length != texdata.Length)
                        throw new InvalidOperationException(
                            $"input and output lengths do not match (input {data.Length}, output {texdata.Length})"
                        );

                    texdata.CopyFrom(data.AsNativeArray());
                });
            }

            using (TextureApplyMarker.Auto())
                texture.Apply(false, makeNoLongerReadable: unreadable);

            texGuard.Clear();
            handle.SetTexture<T>(texture, options);
        });
    }

    static async Task LoadTexture2DArray<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        TextureMetadata metadata,
        PixelDataSource source
    )
        where T : Texture
    {
        var arraySize = metadata.arraySize;
        var mipCount = metadata.mipCount;
        var width = metadata.width;
        var height = metadata.height;
        var format = metadata.format;

        long pixelDataSize = (long)GetFaceMipChainSize(width, height, mipCount, format) * arraySize;
        if (ShouldLoadViaBundle(options, pixelDataSize, format, width, height))
        {
            await LoadTextureViaBundle<T>(
                handle,
                options,
                new TextureBundleBuilder.TextureRequest
                {
                    ClassId = SerializedTypeTrees.Texture2DArrayClassId,
                    Name = handle.Path,
                    Width = width,
                    Height = height,
                    Depth = arraySize,
                    MipCount = mipCount,
                    Format = (int)format,
                    ColorSpace = GraphicsFormatUtility.IsSRGBFormat(format) ? 1 : 0,
                    Readable = !options.Unreadable,
                },
                source,
                pixelDataSize
            );
            return;
        }

        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            var dataTask = source.TakeData();
            using var dguard = new TaskArrayDisposeGuard(dataTask);

            var tex2dArray = TextureUtils.CreateUninitializedTexture2DArray(
                width,
                height,
                arraySize,
                mipCount,
                format
            );
            using var texGuard = new TextureCleanupGuard(tex2dArray);

#if !KSP_RETOOLED
            if (options.Hint != TextureLoadHint.Synchronous)
            {
                // This will wait until the texture has been uploaded by the graphics
                // and so it won't make a copy if we call SetPixelData.
                await AsyncUtil.RunOnGraphicsThread(() => { });
            }
#endif

            var buffer = await dataTask;

            long offset = 0;
            for (int element = 0; element < arraySize; ++element)
            {
                for (int mip = 0; mip < mipCount; ++mip)
                {
                    int mipSize = Get2DMipMapSize(width, height, mip, format);

                    if (offset + mipSize > buffer.Length)
                        throw new Exception(
                            "Invalid DDS file: not enough data for specified texture size"
                        );

                    var mipData = buffer.GetSubArray(offset, mipSize).AsNativeArray();
                    tex2dArray.SetPixelData(mipData, mip, element);
                    offset += mipSize;
                }
            }

            using (TextureApplyMarker.Auto())
                tex2dArray.Apply(false, options.Unreadable);
            handle.SetTexture<T>(tex2dArray, options);
            texGuard.Clear();
        });
    }

    static async Task LoadTextureCubemap<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        TextureMetadata metadata,
        PixelDataSource source
    )
        where T : Texture
    {
        var arraySize = metadata.arraySize;
        var mipCount = metadata.mipCount;
        var width = metadata.width;
        var height = metadata.height;
        var format = metadata.format;

        if (options.Unreadable && DX11.SupportsAsyncUpload(width, height, format))
        {
            await AsyncUtil.LaunchMainThreadTask(() =>
                DX11.UploadTextureCubemapAsync<T>(handle, options, metadata, source.TakeData())
            );
            return;
        }

        // Otherwise load through a streamed asset bundle if possible.
        long pixelDataSize = 6L * GetFaceMipChainSize(width, height, mipCount, format);
        if (
            ShouldLoadViaBundle(options, pixelDataSize, format, width, height)
            && TryGetClassicFormat(format, out int textureFormat, out int colorSpace)
        )
        {
            await LoadTextureViaBundle<T>(
                handle,
                options,
                new TextureBundleBuilder.TextureRequest
                {
                    ClassId = SerializedTypeTrees.CubemapClassId,
                    Name = handle.Path,
                    Width = width,
                    Height = height,
                    MipCount = mipCount,
                    Format = textureFormat,
                    ColorSpace = colorSpace,
                    Readable = !options.Unreadable,
                    IgnoreMipmapLimit = !SupportsMipmapLimit(format, width, height, mipCount),
                },
                source,
                pixelDataSize
            );
            return;
        }

        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            var dataTask = source.TakeData();
            using var dguard = new TaskArrayDisposeGuard(dataTask);

            var cubemap = TextureUtils.CreateUninitializedCubemap(width, mipCount, format);
            using var texGuard = new TextureCleanupGuard(cubemap);

#if !KSP_RETOOLED
            if (options.Hint != TextureLoadHint.Synchronous)
            {
                // This will wait until the texture has been uploaded by the graphics
                // and so it won't make a copy if we call SetPixelData.
                await AsyncUtil.RunOnGraphicsThread(() => { });
            }
#endif

            var buffer = await dataTask;

            if (buffer.Length <= int.MaxValue)
            {
                long offset = 0;
                for (int face = 0; face < 6; ++face)
                {
                    for (int mip = 0; mip < mipCount; ++mip)
                    {
                        int mipSize = Get2DMipMapSize(width, height, mip, format);

                        if (offset + mipSize > buffer.Length)
                            throw new Exception(
                                "Invalid DDS file: not enough data for specified texture size"
                            );

                        var mipData = buffer.GetSubArray(offset, mipSize).AsNativeArray();
                        cubemap.SetPixelData(mipData, mip, (CubemapFace)face);
                        offset += mipSize;
                    }
                }
            }
            else
            {
                // Alternate path for textures larger than 2^32. SetPixelData does its
                // bound-checks using ints and it will throw spurious errors if you
                // try to set data that has an offset > int.MaxValue.
                //
                // This shows up with 16k cubemaps, which are pretty niche but are used
                // by Sol.
                //
                // This case is a workaround to the issue. Graphics.CopyTexture will
                // copy the cpu half of the texture regardless of support, so we can
                // use it to copy the parts we need as we go.

                var staging = TextureUtils.CreateUninitializedTexture2D(
                    width,
                    height,
                    mipCount,
                    format
                );
                using var guard = new TextureDisposeGuard(staging);

#if !KSP_RETOOLED
                if (options.Hint != TextureLoadHint.Synchronous)
                {
                    // This will wait until the texture has been uploaded by the graphics
                    // and so it won't make a copy if we call SetPixelData.
                    await AsyncUtil.RunOnGraphicsThread(() => { });
                }
#endif

                var sdata = staging.GetRawTextureData<byte>();
                int mipChainSize = GetFaceMipChainSize(width, height, mipCount, format);
                long offset = 0;

                for (int face = 0; face < 6; ++face)
                {
                    if (offset + mipChainSize > buffer.Length)
                        throw new Exception(
                            "Invalid DDS file: not enough data for specified texture size"
                        );

                    sdata.CopyFrom(buffer.GetSubArray(offset, mipChainSize).AsNativeArray());
                    Graphics.CopyTexture(staging, 0, cubemap, face);
                    offset += mipChainSize;
                }
            }

            using (TextureApplyMarker.Auto())
                cubemap.Apply(false, options.Unreadable);
            handle.SetTexture<T>(cubemap, options);
            texGuard.Clear();
        });
    }

    /// <summary>
    /// Try to load a cubemap from six separate DDS face files through a single
    /// streamed asset bundle whose payload spans the pixel data of all six
    /// files.
    /// </summary>
    ///
    /// <returns>
    /// <c>false</c> if the faces are not eligible for the bundle path (the
    /// caller should fall back to a slower path), <c>true</c> once the
    /// cubemap has been set on <paramref name="handle"/>.
    /// </returns>
    ///
    /// <remarks>
    /// Unity stores cubemap pixel data face-major (every mip of +X, then every
    /// mip of -X, ...), which is exactly what laying out the face files' mip
    /// chains end to end gives us. The faces need to agree on size, format and
    /// mip count; anything else goes through the slow path.
    /// </remarks>
    internal static async Task<bool> TryLoadDisjointCubemapViaBundle(
        ITextureDestination handle,
        string[] diskPaths,
        TextureLoadOptions options
    )
    {
        var infoTasks = new Task<FileInfo>[diskPaths.Length];
        var metadataTasks = new Task<TextureMetadata>[diskPaths.Length];
        for (int i = 0; i < diskPaths.Length; ++i)
        {
            infoTasks[i] = ReadFileHeaderAsync(diskPaths[i]);
            metadataTasks[i] = GetTextureMetadata<Texture2D>(infoTasks[i], dataTask: null, options);
        }

        FileInfo[] infos;
        TextureMetadata[] metadatas;
        try
        {
            infos = await Task.WhenAll(infoTasks);
            metadatas = await Task.WhenAll(metadataTasks);
        }
        catch
        {
            // Let the slow path report errors for broken files, since it will
            // give an error that points at the specific face.
            return false;
        }

        var first = metadatas[0];
        var format = first.format;
        var size = first.width;
        var mipCount = first.mipCount;

        foreach (var metadata in metadatas)
        {
            if (metadata.type != DDSTextureType.Texture2D || metadata.arraySize != 1)
                return false;
            if (metadata.paletteType != KopernicusPaletteType.None)
                return false;
            if (metadata.width != size || metadata.height != size)
                return false;
            if (metadata.format != format || metadata.mipCount != mipCount)
                return false;
        }

#if UNITY_6_7
        if (BlockDecompression.NeedsDecompression(format, size, size))
            return false;
#endif

        long faceChainSize = GetFaceMipChainSize(size, size, mipCount, format);
        long pixelDataSize = 6L * faceChainSize;
        if (!ShouldLoadViaBundle(options, pixelDataSize, format, size, size))
            return false;
        if (!TryGetClassicFormat(format, out int textureFormat, out int colorSpace))
            return false;

        var regions = new MultiFileRegionStream.Region[diskPaths.Length];
        for (int i = 0; i < diskPaths.Length; ++i)
        {
            if (infos[i].fileLength < faceChainSize)
                return false;

            regions[i] = new(diskPaths[i], infos[i].dataOffset, faceChainSize);
        }

        var request = new TextureBundleBuilder.TextureRequest
        {
            ClassId = SerializedTypeTrees.CubemapClassId,
            Name = handle.Path,
            Width = size,
            Height = size,
            MipCount = mipCount,
            Format = textureFormat,
            ColorSpace = colorSpace,
            Readable = false,
            // Unity cannot go back to a stream payload to reload mips.
            IgnoreMipmapLimit = true,
        };

        var built = TextureBundleBuilder.Build(request, pixelDataSize);
        var stream = new BundleStream(
            built.Prefix,
            new MultiFileRegionStream(regions),
            0,
            pixelDataSize
        );

        LogBundleBuilt(request, pixelDataSize, built);

        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            var texture = await TextureBundleLoader.LoadOnMainThread(built, stream);
            handle.SetTexture<Cubemap>(texture, options);
        });

        return true;
    }

    static async Task LoadTextureCubemapArray<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        TextureMetadata metadata,
        PixelDataSource source
    )
        where T : Texture
    {
        var arraySize = metadata.arraySize;
        var mipCount = metadata.mipCount;
        var width = metadata.width;
        var height = metadata.height;
        var format = metadata.format;

        long pixelDataSize = (long)GetFaceMipChainSize(width, height, mipCount, format) * arraySize;
        if (ShouldLoadViaBundle(options, pixelDataSize, format, width, height))
        {
            await LoadTextureViaBundle<T>(
                handle,
                options,
                new TextureBundleBuilder.TextureRequest
                {
                    ClassId = SerializedTypeTrees.CubemapArrayClassId,
                    Name = handle.Path,
                    Width = width,
                    Height = height,
                    Depth = arraySize / 6,
                    MipCount = mipCount,
                    Format = (int)format,
                    ColorSpace = GraphicsFormatUtility.IsSRGBFormat(format) ? 1 : 0,
                    Readable = !options.Unreadable,
                },
                source,
                pixelDataSize
            );
            return;
        }

        var dataTask = source.TakeData();
        using var dguard = new TaskArrayDisposeGuard(dataTask);
        var texGuard = new TextureCleanupGuard(null);
        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            var cubeArray = TextureUtils.CreateUninitializedCubemapArray(
                width,
                arraySize / 6,
                mipCount,
                format
            );

            using var _guard = texGuard;
            texGuard.Update(cubeArray);

#if !KSP_RETOOLED
            if (options.Hint != TextureLoadHint.Synchronous)
            {
                // This will wait until the texture has been uploaded by the graphics
                // and so it won't make a copy if we call SetPixelData.
                await AsyncUtil.RunOnGraphicsThread(() => { });
            }
#endif

            var buffer = await dataTask;

            long offset = 0;
            for (int element = 0; element < arraySize; ++element)
            {
                // The source is laid out cube-major: each group of 6 slices is one
                // cubemap's faces. SetPixelData's `element` is the array element
                // (the cubemap index), not the flattened slice index.
                int face = element % 6;
                int arrayElement = element / 6;
                for (int mip = 0; mip < mipCount; ++mip)
                {
                    int mipSize = Get2DMipMapSize(width, height, mip, format);

                    if (offset + mipSize > buffer.Length)
                        throw new Exception(
                            "Invalid DDS file: not enough data for specified texture size"
                        );

                    var mipData = buffer.GetSubArray(offset, mipSize).AsNativeArray();
                    cubeArray.SetPixelData(mipData, mip, (CubemapFace)face, arrayElement);
                    offset += mipSize;
                }
            }

            using (TextureApplyMarker.Auto())
                cubeArray.Apply(false, options.Unreadable);
            handle.SetTexture<T>(cubeArray, options);
            texGuard.Clear();
        });
    }

    static async Task LoadTexture3D<T>(
        ITextureDestination handle,
        TextureLoadOptions options,
        TextureMetadata metadata,
        PixelDataSource source
    )
        where T : Texture
    {
        var arraySize = metadata.arraySize;
        var mipCount = metadata.mipCount;
        var width = metadata.width;
        var height = metadata.height;
        var depth = metadata.depth;
        var format = metadata.format;

        long pixelDataSize = 0;
        for (int mip = 0; mip < mipCount; ++mip)
            pixelDataSize += Get3DMipMapSize(width, height, depth, mip, format);

        if (ShouldLoadViaBundle(options, pixelDataSize, format, width, height))
        {
            await LoadTextureViaBundle<T>(
                handle,
                options,
                new TextureBundleBuilder.TextureRequest
                {
                    ClassId = SerializedTypeTrees.Texture3DClassId,
                    Name = handle.Path,
                    Width = width,
                    Height = height,
                    Depth = depth,
                    MipCount = mipCount,
                    Format = (int)format,
                    ColorSpace = GraphicsFormatUtility.IsSRGBFormat(format) ? 1 : 0,
                    Readable = !options.Unreadable,
                },
                source,
                pixelDataSize
            );
            return;
        }

        var dataTask = source.TakeData();
        using var dguard = new TaskArrayDisposeGuard(dataTask);
        var texGuard = new TextureCleanupGuard();
        await AsyncUtil.LaunchMainThreadTask(async () =>
        {
            using var _guard = texGuard;
            var tex3d = TextureUtils.CreateUninitializedTexture3D(
                width,
                height,
                depth,
                mipCount,
                format
            );
            texGuard.Update(tex3d);

#if !KSP_RETOOLED
            if (options.Hint != TextureLoadHint.Synchronous)
            {
                // This will wait until the texture has been uploaded by the graphics
                // and so it won't make a copy if we call SetPixelData.
                await AsyncUtil.RunOnGraphicsThread(() => { });
            }
#endif

            var buffer = await dataTask;

            long offset = 0;
            for (int mip = 0; mip < mipCount; ++mip)
            {
                var mipSize = Get3DMipMapSize(width, height, depth, mip, format);

                if (offset + mipSize > buffer.Length)
                    throw new Exception(
                        "Invalid DDS file: not enough data for specified texture size"
                    );

                var mipData = buffer.GetSubArray(offset, mipSize).AsNativeArray();
                tex3d.SetPixelData(mipData, mip);
                offset += mipSize;
            }

            using (TextureApplyMarker.Auto())
                tex3d.Apply(false, makeNoLongerReadable: options.Unreadable);
            handle.SetTexture<T>(tex3d, options);
            texGuard.Clear();
        });
    }
    #endregion

    #region LoadCPUTexture
    static readonly ProfilerMarker LoadCPUTextureMarker = new("LoadCPUTexture");

    sealed class MmapGuard(MmapInfo? info) : IDisposable
    {
        public MmapInfo? info = info;

        public void Dispose()
        {
            info?.Dispose();
            info = null;
        }
    }

    internal static Task<CPUTexture2D> LoadCPUTexture2D(string diskPath, TextureLoadOptions options)
    {
        return Task.Run(async () =>
        {
            using var scope = LoadCPUTextureMarker.Auto();
            var mmap = MapFile(diskPath);
            using var mmapGuard = new MmapGuard(mmap);
            var br = mmap.GetBinaryReader();
            var info = ReadFileHeader(br, mmap.fileLength);

            var length = info.fileLength;

            var mmapData = mmap.GetLargeNativeArray(info.dataOffset, length);
            var dataTask = Task.FromResult(mmapData);
            var infoTask = Task.FromResult(info);

            TextureMetadata metadata;
            LargeNativeArray<byte> data;
            using (new ScopeSuspendGuard(scope))
            {
                metadata = await GetTextureMetadata<UnityEngine.Texture2D>(
                    infoTask,
                    dataTask,
                    options
                );
                data = await metadata.data;
            }

            if (metadata.type != DDSTextureType.Texture2D)
                throw new NotImplementedException(
                    "Only 2D CPU textures are supported at this time"
                );

            if (metadata.paletteType != KopernicusPaletteType.None)
            {
                var factory = new CPU.MemoryMappedTexture2D.Factory(mmap.file, mmap.accessor);
                var texture = metadata.paletteType switch
                {
                    KopernicusPaletteType.Palette4 => factory.CreateTexture2D(
                        new CPUTexture2D.KopernicusPalette4(data, metadata.width, metadata.height)
                    ),
                    KopernicusPaletteType.Palette8 => factory.CreateTexture2D(
                        new CPUTexture2D.KopernicusPalette8(data, metadata.width, metadata.height)
                    ),
                    _ => throw new InvalidOperationException(
                        $"Unknown palette type: {metadata.paletteType}"
                    ),
                };
                mmapGuard.info = null;
                return texture;
            }

            var format = GraphicsFormatUtility.GetTextureFormat(metadata.format);

            bool isSame;
            unsafe
            {
                isSame = data.GetUnsafePtr() == mmapData.GetUnsafePtr();
            }

            if (isSame)
            {
                var texture = CPUTexture2D.Create(
                    mmap.file,
                    mmap.accessor,
                    data,
                    metadata.width,
                    metadata.height,
                    metadata.mipCount,
                    format
                );
                mmapGuard.info = null;
                return texture;
            }
            else
            {
                return CPUTexture2D.Create(
                    data,
                    metadata.width,
                    metadata.height,
                    metadata.mipCount,
                    format
                );
            }
        });
    }

    internal unsafe struct MmapInfo : IDisposable
    {
        public long fileLength;
        public MemoryMappedFile file;
        public MemoryMappedViewAccessor accessor;
        public byte* pointer;

        public readonly void Dispose()
        {
            if (pointer is not null)
                accessor?.SafeMemoryMappedViewHandle.ReleasePointer();
            accessor?.Dispose();
            file?.Dispose();
        }

        public readonly BinaryReader GetBinaryReader() =>
            new(new UnmanagedMemoryStream(pointer, fileLength, fileLength, FileAccess.Read));

        public readonly NativeArray<byte> GetNativeArray(long offset, int length) =>
            NativeArraySafety.Wrap<byte>(pointer + offset, length, Allocator.Invalid);

        public readonly LargeNativeArray<byte> GetLargeNativeArray(long offset, long length) =>
            new(pointer + offset, length, Allocator.Invalid);
    }

    internal static unsafe MmapInfo MapFile(string diskPath)
    {
        var info = new MmapInfo
        {
            fileLength = new System.IO.FileInfo(diskPath).Length,
            file = MemoryMappedFile.CreateFromFile(
                diskPath,
                FileMode.Open,
                null,
                0,
                MemoryMappedFileAccess.Read
            ),
        };

        try
        {
            info.accessor = info.file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            info.accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref info.pointer);
        }
        catch
        {
            info.Dispose();
            throw;
        }

        return info;
    }
    #endregion

    internal struct FileInfo
    {
        public DDSHeader header;
        public DDSHeaderDX10 header10;
        public long fileLength;
        public long dataOffset;
    }

    static readonly ProfilerMarker ReadFileHeaderMarker = new("ReadFileHeader");
}
