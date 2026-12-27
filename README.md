# GameRecorder — In-Game Recording for Unity (Unity 2018 ~ Unity 6, Cross-Platform, Ready for Builds)

> **AI-GENERATED TRANSLATION NOTICE**
>
> This English document was translated and generated with the assistance of Artificial Intelligence (AI). The original documentation and this translation may contain AI-generated content. Please verify technical details against the actual source code and test results.

GameRecorder does not depend on Unity Recorder (which only works in the Editor). It can also record gameplay in built games and output MP4 files with audio (H.264/HEVC + AAC).

## Why It Has a Low Impact on Game Performance

The entire pipeline is designed around the following priorities: **game frame rate first, recording quality second, and never blocking the main thread.**

1. **All pixel processing is performed by the GPU.** Frame capture, progressive downscaling, and RGB-to-YUV420 (BT.709) conversion are completed in a single Blit operation. The readback data is already in NV12/I420 format, which can be consumed directly by the encoder. Its size is only 37.5% of RGBA data, so no color conversion is required on the CPU.
2. **Asynchronous readback.** `AsyncGPUReadback` is used to avoid GPU-to-CPU synchronization waits. The number of in-flight requests is also limited.
3. **Hardware encoding + a dedicated thread.** Windows uses Media Foundation (which automatically uses NVENC / QuickSync / AMF when available), Apple platforms use AVFoundation (VideoToolbox), and Android uses MediaCodec. Encoding runs on a background thread; the main thread only performs one `memcpy` per frame.
4. **Drop frames instead of stalling under backpressure.** If the encoder or GPU cannot keep up, recording frames are deliberately dropped so that gameplay itself is not affected. The statistics panel displays the number of dropped frames.
5. **Zero GC allocations.** Buffers are preallocated in a pool, so no managed memory allocations are generated per frame during recording.

For smooth playback, real time is quantized into time slots based on the target recording frame rate. When the game frame rate is higher than the recording frame rate, frames are sampled evenly. When it is lower, the original timestamps are preserved. Audio uses the same clock as its time base. Silence is automatically inserted when no audio is available to keep audio and video synchronized.

## Platform Support

| Platform | Encoding Method | Required Actions |
|---|---|---|
| Windows (Editor / Standalone Build) | Media Foundation hardware H.264/HEVC, with automatic fallback to software encoding on failure | Run `NativeSource/Windows/build_windows.bat` once to generate the DLL |
| macOS (Editor / Standalone Build) | AVFoundation hardware H.264/HEVC | Run `NativeSource/macOS/build_macos.sh` once to generate the bundle |
| iOS / tvOS | AVFoundation hardware encoding | None. The `.mm` file is compiled automatically with the Xcode project. (For tvOS, enable tvOS in the plugin Inspector.) |
| Android (API 21+) | NDK MediaCodec hardware encoding | IL2CPP: no action required. Mono: see below. |
| Linux (Editor / Standalone Build) | FFmpeg pipeline | Install FFmpeg on the system, or place it in `StreamingAssets/ffmpeg/` |
| WebGL | Browser MediaRecorder canvas recording | None. The browser automatically downloads the recording after it is stopped. |
| Consoles (PS/Xbox/Switch) | Not supported | Requires each platform's NDA-protected SDK. Use the console's built-in recording feature instead. |

If the native plugins are unavailable on Windows/macOS, the implementation automatically falls back to the FFmpeg solution if FFmpeg is installed on the system.

## Installation

1. Merge the `Assets` directory into your project.
2. Compile the native plugins for desktop platforms as indicated in the table above. This only needs to be done once; the resulting binaries can be committed to the repository:
   - **Windows:** Requires the C++ workload for Visual Studio 2017+ and CMake 3.15+. The DLL is output to `Assets/Plugins/x86_64/`. The CRT is statically linked, so players do not need to install the Visual C++ runtime.
   - **macOS:** Requires the Xcode Command Line Tools. A universal bundle for Intel and Apple Silicon is output to `Assets/Plugins/macOS/`. In the Inspector, make sure that Editor and Standalone are enabled. When publishing, sign and notarize the bundle together with the App.
3. When using the **Mono** scripting backend on Android: compile the `.so` file with `NativeSource/Android/build_android.sh`, add `GAMERECORDER_ANDROID_PREBUILT` to Scripting Define Symbols in Player Settings, and delete or disable `Assets/Plugins/Android/GameRecorderNative_Android.cpp`.
4. `YuvPack.shader` is located in the `Resources` directory and is included in the build automatically. It does not need to be added to Always Included Shaders.

## Usage

```csharp
using GameRecorderKit;

var recorder = GameRecorder.GetOrCreate();          // Automatically created and marked DontDestroyOnLoad
recorder.settings.quality = RecorderQuality.High;   // 1080p60
recorder.RecordingFinished += path => Debug.Log("Saved to " + path);
recorder.RecordingFailed   += err  => Debug.LogError(err);

recorder.StartRecording();        // Default: persistentDataPath/Recordings/
// recorder.PauseRecording(); recorder.ResumeRecording();
recorder.StopRecording();         // Finalization is asynchronous; RecordingFinished is invoked when complete
```

You can also attach the `GameRecorder` component to a GameObject in the scene and configure it in the Inspector.

`Samples/GameRecorderDemoUI.cs` is an example that includes buttons and recording statistics. Attach it to any GameObject and press F9 to record.

### Quality Presets

| Preset | Resolution (Maximum Long Edge) | Frame Rate | Approx. Bitrate at 1080p |
|---|---:|---:|---:|
| Low | 1280 | 30 | — |
| Medium | 1920 | 30 | 6.8 Mbps |
| High (Default) | 1920 | 60 | 12.4 Mbps |
| Ultra | Native resolution (up to 3840 on desktop) | 60 | Approx. 45 Mbps for 4K |
| Custom | Custom | Custom | Set through `videoBitrate` |

On mobile devices, the maximum long edge of preset resolutions is limited to 1920 because many phone hardware encoders do not support larger dimensions. Medium is recommended for low- and mid-range phones.

### Key Settings

`captureSource`: By default, `Screen` captures the final screen image, including all UI. It is compatible with the Built-in Render Pipeline, URP, and HDRP. `Camera` captures only the specified camera. It has the lowest overhead, but only supports the Built-in Render Pipeline and does not include Screen Space - Overlay UI. `Camera` mode is recommended for Unity 2018.

`maxPendingReadbacks` and `encodeQueueLength`: Increasing these values can reduce dropped frames, at the cost of a small amount of additional GPU memory, system memory, and latency.

`invertVertical` and `colorMode`: See **"Requires Device Testing / Known Limitations"** below.

## Unity Version Differences

- **2019.1+:** Uses `ScreenCapture.CaptureScreenshotIntoRenderTexture` for an entirely GPU-based capture path.
- **2018.x:** The API above is unavailable, so `Screen` mode falls back to `ReadPixels` (synchronous, with noticeable overhead). `Camera` mode is recommended for Unity 2018 projects.
- **Devices without `AsyncGPUReadback` support** (not applicable to WebGL; includes some OpenGL ES devices): Automatically switches to synchronous readback of the downscaled texture.
- The code uses only C# 4 syntax and is compatible with the older scripting runtime in Unity 2018. APIs deprecated in Unity 2023+ are handled with preprocessor directives.

## Requires Device Testing / Known Limitations

This implementation has not been run on every Unity version or every device.

The byte layout of the GPU packing shader and the BT.709 color conversion have been verified through CPU simulation. The Android C++ code has passed compiler checks. The remaining components still need to be tested on their target platforms.

Pay particular attention to the following:

1. **Image orientation.** Different graphics APIs use different texture origin conventions. The code handles this automatically according to Unity's conventions. If a recording appears upside down on a particular platform, enable `invertVertical` for that platform. For example:

   ```csharp
   settings.invertVertical = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Vulkan;
   ```

2. **Brightness.** Projects using Linear color space automatically perform sRGB encoding. If the recording appears too dark or washed out, change `colorMode` to `ConvertLinearToGamma` or `NoConversion`.

3. **Android device differences.** The encoder tries NV12 input first and automatically switches to I420 if NV12 is unsupported. Resolutions are aligned to multiples of 16. Some older chipsets may still produce corrupted frames or color shifts. Try lowering the resolution or testing with a Custom size.

4. **Android IL2CPP source plugin.** The code assumes that Unity links the `.cpp` file into the main program (`DllImport("__Internal")`). If your Unity version reports `EntryPointNotFoundException`, switch to the prebuilt `.so` approach (see installation step 3).

5. **Audio.** Audio is captured from the final mix of the `AudioListener`. Only 44.1 kHz and 48 kHz sample rates are supported (the Unity defaults). The WebGL version currently does not include game audio.

6. **Rotating the screen / resizing the window during recording.** The output resolution is determined when recording starts. Any subsequent changes to the screen or window dimensions cause the image to be stretched to the original output size.

7. **Save location.** Files are stored in the application's private directory. To save recordings to the device's photo gallery, additional integration with the iOS Photos framework or Android MediaStore is required.

8. **Linux FFmpeg build.** By default, it uses libx264 software encoding, which consumes approximately 1–2 CPU cores at 1080p60. If an NVIDIA GPU is available, `ffmpegVideoArgs` can be changed to `-c:v h264_nvenc -preset p4 -cq 21`. Pay attention to FFmpeg's own license when distributing it.

## Further Optimization Opportunities

The current solution still performs one copy on the CPU side: **GPU → memory → encoder** (approximately 3 MB per frame at 1080p).

To achieve zero-copy operation, a render-thread native plugin must be written for each graphics API:

- **Android:** Render the texture directly to the MediaCodec input Surface using EGL.
- **Windows:** Pass the D3D11 texture directly to MFT through the DXGI Device Manager.
- **Apple platforms:** Share Metal textures through IOSurface.

This requires substantial work and separate support for GLES/Vulkan/D3D11/D3D12/Metal. It can be pursued as needed after the current solution is working reliably.

## Directory Structure

```text
Assets/
  GameRecorder/
    Runtime/                 C# runtime (GameRecorder is the entry point)
      Internal/              Capture pipeline, encoding thread, clock, and audio buffers
      Backends/              Native / FFmpeg / WebGL backends
    Resources/GameRecorder/  YuvPack.shader (GPU packing)
    Editor/                  iOS post-build processing (links system frameworks)
    Samples/                 Sample UI
  Plugins/
    Android/                 NDK MediaCodec encoder (C++)
    iOS/                     AVFoundation encoder (Objective-C++, also shared with macOS)
    WebGL/                   MediaRecorder bridge (jslib)
NativeSource/                Windows / macOS / Android build scripts (outside Assets; Unity will not import this directory)
```

---

## AI-GENERATED CONTENT NOTICE

This document was translated and generated with the assistance of Artificial Intelligence (AI).

The English translation and its technical descriptions may contain AI-generated content. Technical claims, compatibility statements, and code examples should be independently verified against the actual source code and on target devices.

**AI-generated documentation. Human review and verification are recommended.**
