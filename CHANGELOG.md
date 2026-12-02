# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## Unreleased
### Fixes
* Added some more validation for oversized CPU textures.

## v1.0.47
### Changed
* CPU textures loaded from uncompressed asset bundles are now memory-mapped
  straight from the bundle file instead of being read into memory.

## v1.0.46
### Added
* Added `TextureLoader.LoadDisjointCubemap` for loading a cubemap from six
  separate face textures.

## v1.0.45
### Added
* Added a warning popup when the 1.12.5 version of KSPTL is loaded in a
  retooled install.

### Fixes
* KSPTL will no longer run any jobs until after PSystemSpawn in order to
  avoid causing KSPBurst to force-finish burst compilation.
* Fixed a bunch of memory leaks.

## v1.0.44
### Changed
* All texture types can now be loaded through the fake asset bundle path.

### Fixed
* Fixed a crash on startup when a compressed dds texture's smaller mips are
  not a multiple of 4x4 and texture quality is below full resolution.

## v1.0.43
### Fixed
* Fixed a bug where the wrong asset bundles would occasionally be released
  after calling `ImmediatelyUnloadUnusedTextures`.

## v1.0.42
### Fixed
* KSPTL will now automatically decompress compressed dds textures whose
  dimensions are not a multiple of 4x4 on platforms where unity does not
  support such textures.

## v1.0.41
### Fixed
* Fixed a bug where KSPTL would cause dds biome maps in kopernicus to fail to
  load.

## v1.0.40
### Fixed
* Fixed a bug where KSPTL would fail to load on MacOS.

## v1.0.39
### Added
* Added compatibility with Unity 6.7

## v1.0.38
### Fixed
* Fixed an issue where some cubemap mipmaps were not being initialized.

## v1.0.37
### Fixed
* Fixed an issue where MonoIO reads would read the whole file up to the start
  of the desired segment. We now just seek directly instead.
* KSPTL now includes a `KSPAssemblyDependency` for all shipped dlls.

## v1.0.36
### Added
* KSPTextureLoader can now load CPU textures directly from asset bundles, even
  if those textures are not readable within the asset bundle.
* KSPTextureLoader now uses in-memory asset bundles to load loose dds textures
  on disk if native texture loading is disabled.

### Changed
* CPUTexture samplers for BC7/BC4/DXT1/DXT5 now take advantage of AVX2 intrinsics
  for better performance if KSPBurst is installed.
* Debug/Release builds of unity are now detected more reliably.

### Fixed
* Fixed a deadlock when synchronously loading a PNG texture.
* TextureLoader no longer emits a confusing error message when destroyed during
  regular shutdown.

As an extra, releases now have `ksp-texture-util` tool that allows you to:
* build asset bundles
* extract textures from existing asset bundles
* build palette textures

## v1.0.35
### Changed
* Textures loaded from asset bundles can now be unloaded while those asset
  bundles are still loaded.
* Asset bundles are now kept loaded while there are textures loaded from them.

### Fixed
* Removed some allocations from the texture load path.

## v1.0.34
### Fixed
* The KSP-AVC version file now has the right download URL.
* Internal errors now emit the actual error, instead of an `AggregateException`.
* Improved the error message if the texture path is null.
* Improved the error message if the loaded texture does not have the right shape.

## v1.0.33
### Fixed
* Fixed a potential memory leak when loading native DX11 textures.

## v1.0.32
### Added
* The debug UI can now preview array textures.

### Fixed
* Fixed a couple of bugs in array texture loading.
* Fixed a crash due native texture objects being freed twice.

## v1.0.31
### Fixed
* Fixed an issue where DDS cubemaps were being loaded incorrectly.
* Fixed an issue where profiling spans would sometimes not be closed.

## v1.0.30
### Added
* Cubemaps are now supported for native uploads on DX11.

### Fixed
* Fixed a whole bunch of bugs with cubemap loading.
* Fixed a bug where CPUTexture2Ds would access data from a freed Texture2D
  under certain conditions.

### Changed
* Texture files larger than 2GB are now supported, though there are still
  limitations around Texture2Ds larger than 2GB.
* CPUTexture2Ds using kopernicus palette formats no longer decompress them
  to RGBA32.

## v1.0.29
### Fixed
* Fixed a handle leak where CPU texture handles were not immediately disposing
  their resources until they were garbage collected.

## v1.0.28
### Added
* Added a debug UI to view loaded CPU textures, similar to the one for regular
  textures.
* CPU textures now track their own name.

### Fixed
* Fixed a memory leak where native texture resources were not being properly
  cleaned up when the handle was destroyed.
* CPUTexture2D will now properly clean up after itself if leaked.
* Fixed an issue where calling `CompileToTexture` on a CPU texture would return
  a texture without any associated GPU texture.
* Fixed an issue where the "Load Texture" debug screen would leak any texture
  handles it loaded.

## v1.0.27
### Fixed
* Fixed a hang when loading biome maps using certain kopernicus palette formats.

## v1.0.26
### Changed
* Fixed asset bundles being loaded synchronously instead of asynchronously in
  BatchAsync mode.

### Fixed
* Fixed sync and async asset loading cases being swapped, causing synchronous
  loads to use async requests and vice versa.

## v1.0.25
### Fixed
* Prevent more cases of asset bundles or assets being loaded synchronously.

## v1.0.24
### Added
* Added a button to the debug menu to dump all references to texture handles.
* Added tooltips to most items on the debug menu's main screen.

### Changed
* DDS texture loading has been moved out of jobs and onto the .NET threadpool.
  This should help prevent stutter when the unity threadpool was saturated.
* Readable textures can now be constructed using native uploads.
* Loading a texture with a pending scene switch is now a hard error.
  This should prevent issues like https://github.com/Kopernicus/Kopernicus/issues/785.

### Fixed
* Fixed a bug where readable textures would not actually have their data
  uploaded to the GPU and would appear completely black.
* CPUTexture2D handles that are leaked now properly clean up their resources.
* Texture handles that are leaked now queue their textures for destruction
  instead of leaking GPU memory.

## v1.0.23
### Added
* Added a helper method to create `TextureHandle`s from pre-existing textures.
* Added a `CPUTexture2D` type and associated helpers to allow directly memory
  mapping DDS textures without ever having to load them into main memory.
* The debug menu has been expanded with a number of additional functions for
  seeing what textures are loaded and previewing them.

### Changed
* Reduced stutter even more for async texture loads by reading file headers
  using a background thread.
* KSPTL now sets asset bundle priorities before blocking on them synchronously.
  This should allow such textures to "jump the queue" and load without needing
  to wait for everything else to finish first.
* The debug menu has been moved to KSP's Alt+F12 menu.

### Fixed
* KSPTL now accurately detects whether it is running on a debug build of Unity.

## v0.0.22
### Fixed
* Fixed an issue where a texture handle that had its texture taken from it would
  wrongly be returned when attempting to load that texture again in the same frame.

## v0.0.21
### Added
* Added an API to immediately unload textures that are not actively being used
  instead of waiting until the end of the frame.

### Changed
* Many small optimizations to reduce frame stutter in a variety of cases.
* Default the allowed amount of memory used to load textures to
  max(10% of system memory, 1GB) instead of 1GB.

### Fixed
* Fixed harmless error logspam when native texture loading is enabled, under some
  conditions.

## v0.0.20
### Added
* Added a configurable limit to the amount of temporary memory that can be used at
  once when loading textures.

### Fixed
* Fixed an issue where DDS textures with a DX10 header would fail to load correctly
  due to using the wrong size for DX10 headers.
* Fixed an issue where palette biome maps were being loaded as ARGB32 instead of
  RGBA32.

## v0.0.19
### Fixed
* Fixed an issue where converting certain texture formats to be readable would
  result in corrupted textures.

## v0.0.18
### Fixed
* Fixed a bug where palette DDS textures would fail to load with an exception
  an unsupported texture format.

## v0.0.17
### Fixed
* Fixed incorrect warnings about textures not being readable when loading from
  a PNG.

## v0.0.16
### Fixed
* Simplified texture2d to cubemap conversion.

## v0.0.15
### Added
* Added a function to get which asset bundles are checked for a given path.

## v0.0.14
### Changed
* Disable native texture uploads by default.

## v0.0.13
### Fixed
* Fix textures being incorrectly marked as unreadable.

## v0.0.12
### Fixed
* Fix a NRE due to a typo.

## v0.0.11
### Added
* Automatically convert unreadable textures loaded from asset bundles to be
  readable if needed by the caller.

## v0.0.10
### Added
* Added extra debug logging behind a DebugMode=true flag.
* Correctly handle readability when loading 2D textures that must be converted
  into cubemaps.

### Fixed
* Fixed a bug where we were reading a file offset using `FileStream.Position`,
  which is not valid on all platforms due to buffering.

## v0.0.9
### Changed
* Actually enable native texture uploads by default.

## v0.0.8
### Changed
* Moved the debug UI behind a `DebugMode` config options, disabled by default.
* Changed file reads to happen using jobs by default, instead of Unity's
  AsyncReadManager.
* Change the async upload buffer back to persistent by default.
* Use `Marshal.AllocHGlobal` to allocate file buffers instead of `Allocator.Persistent`.
* Enabled native texture uploading for unreadable dds textures.

### v0.0.7
### Added
* Added an OnComplete callback for when a texture load completes successfully.
* Added an OnError callback for when a texture load fails.

### Fixed
* Fixed the `AssetBundle` property not being set when the texture is loaded from
  an asset bundle.
* Avoid addon binder errors by properly depending on SharpDX dlls.
* Fixed a bug where using `TakeTexture` on a texture returned from an asset bundle
  would result in the asset bundle texture being deleted.

## v0.0.6
### Fixed
* Fixed a case where textures being unloaded before the asset bundle is would
  delete the texture out of the asset bundle.
* Fixed a NRE when warning about being unable to load an asset from the bundle.

## v0.0.5
### Fixed
* Fixed a NRE while waiting for an asset bundle load to complete.

## v0.0.4
### Fixed
* Fixed a number of bugs related to PNG loading.

### Added
* Added support for doing file reads from jobs instead of AsyncReadManager.
  This is currently disabled by default.

## v0.0.3
### Added
* Allow controlling `QualitySettings.asyncUploadPersistentBuffer` via the config.

### Fixed
* Fixed an infinite hang when synchronously loading a PNG/JPEG texture.

## v0.0.1
This is the initial release of KSPTextureLoader.
