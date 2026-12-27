# GameRecorder — Unity 游戏内录屏（Unity 2018 ~ Unity 6，全平台，打包可用）
> **AI 生成翻译说明**
>
> 原始文档可能包含由人工智能生成的内容。请根据实际源代码和测试结果核实技术细节。
> 
不依赖 Unity Recorder（它只能在编辑器里用），打包后的游戏里同样可以录屏，输出带声音的 MP4（H.264/HEVC + AAC）。

## 为什么对游戏性能影响小

整条管线的设计目标是「游戏帧率优先，录制质量其次，绝不卡主线程」：

1. **GPU 完成所有像素处理。** 抓帧、逐级缩放、RGB→YUV420（BT.709）转换全部在一个 Blit 里完成。回读的数据已经是编码器直接能吃的 NV12/I420，数据量只有 RGBA 的 37.5%，CPU 端零颜色转换。
2. **异步回读。** 使用 `AsyncGPUReadback`，不产生 GPU→CPU 同步等待；在途请求数量有上限。
3. **硬件编码 + 独立线程。** Windows 用 Media Foundation（自动调用 NVENC / QuickSync / AMF），苹果用 AVFoundation（VideoToolbox），安卓用 MediaCodec。编码在后台线程进行，主线程每帧只做一次 memcpy。
4. **背压时丢帧而不是卡顿。** 编码器或 GPU 跟不上时主动丢录制帧，游戏本身不受影响，统计面板可以看到丢帧数。
5. **零 GC。** 缓冲池预分配，录制过程中每帧不产生托管内存分配。

流畅度方面：真实时间被量化到目标帧率的时间槽上，游戏帧率高于录制帧率时均匀抽帧，低于时保持真实时间戳；音频以同一个时钟为基准，没有声音时自动补静音，保证音画同步。

## 平台支持

| 平台 | 编码方式 | 需要做的事 |
|---|---|---|
| Windows（编辑器 / 独立包） | Media Foundation 硬件 H.264/HEVC，失败自动回退软件编码 | 运行一次 `NativeSource/Windows/build_windows.bat` 生成 DLL |
| macOS（编辑器 / 独立包） | AVFoundation 硬件 H.264/HEVC | 运行一次 `NativeSource/macOS/build_macos.sh` 生成 bundle |
| iOS / tvOS | AVFoundation 硬件编码 | 无，`.mm` 随 Xcode 工程自动编译（tvOS 需在插件 Inspector 中勾选 tvOS） |
| Android（API 21+） | NDK MediaCodec 硬件编码 | IL2CPP：无需操作；Mono：见下文 |
| Linux（编辑器 / 独立包） | ffmpeg 管道 | 系统装有 ffmpeg，或把 ffmpeg 放到 `StreamingAssets/ffmpeg/` |
| WebGL | 浏览器 MediaRecorder 录制画布 | 无，停止后浏览器自动下载 |
| 主机（PS/Xbox/Switch） | 不支持 | 需各平台 NDA SDK；主机系统自带录屏功能 |

Windows/macOS 缺少原生插件时，如果系统里有 ffmpeg 也会自动回退到 ffmpeg 方案。

## 安装

1. 把 `Assets` 目录合并到你的项目。
2. 按上表为桌面平台编译原生插件（只需做一次，产物提交到版本库即可）：
   - Windows：需要 Visual Studio 2017+ 的 C++ 工作负载和 CMake 3.15+。DLL 输出到 `Assets/Plugins/x86_64/`，静态链接 CRT，玩家机器无需安装 VC 运行库。
   - macOS：需要 Xcode 命令行工具。输出 Intel + Apple Silicon 通用 bundle 到 `Assets/Plugins/macOS/`，在 Inspector 中确认勾选 Editor 和 Standalone。发布时随 App 一起签名和公证。
3. Android 使用 **Mono** 脚本后端时：用 `NativeSource/Android/build_android.sh` 编译 `.so`，在 Player Settings 的 Scripting Define Symbols 加入 `GAMERECORDER_ANDROID_PREBUILT`，并删除或禁用 `Assets/Plugins/Android/GameRecorderNative_Android.cpp`。
4. `YuvPack.shader` 位于 `Resources` 目录，会自动打进包，无需加入 Always Included Shaders。

## 使用

```csharp
using GameRecorderKit;

var recorder = GameRecorder.GetOrCreate();          // 自动创建并 DontDestroyOnLoad
recorder.settings.quality = RecorderQuality.High;   // 1080p60
recorder.RecordingFinished += path => Debug.Log("保存到 " + path);
recorder.RecordingFailed   += err  => Debug.LogError(err);

recorder.StartRecording();        // 默认保存到 persistentDataPath/Recordings/
// recorder.PauseRecording(); recorder.ResumeRecording();
recorder.StopRecording();         // 异步收尾，完成后触发 RecordingFinished
```

也可以把 `GameRecorder` 组件挂到场景物体上，在 Inspector 中配置。`Samples/GameRecorderDemoUI.cs` 是一个带按钮和统计信息的示例，挂到任意物体上按 F9 即可录制。

### 画质预设

| 预设 | 分辨率（长边上限） | 帧率 | 1080p 下码率约 |
|---|---|---|---|
| Low | 1280 | 30 | — |
| Medium | 1920 | 30 | 6.8 Mbps |
| High（默认） | 1920 | 60 | 12.4 Mbps |
| Ultra | 原生（桌面 3840） | 60 | 4K 约 45 Mbps |
| Custom | 自定义 | 自定义 | `videoBitrate` 自定义 |

移动端的预设分辨率长边会被限制到 1920，因为不少手机的硬件编码器不接受更大的尺寸。中低端手机推荐 Medium。

### 关键设置

`captureSource`：默认 `Screen` 抓取最终画面，包含所有 UI，兼容内置管线 / URP / HDRP。`Camera` 只抓指定相机，开销最低但只支持内置渲染管线，且不包含 Screen Space - Overlay 的 UI，在 Unity 2018 上推荐使用。

`maxPendingReadbacks` 与 `encodeQueueLength`：调大可减少丢帧，代价是少量显存/内存与延迟。

`invertVertical`、`colorMode`：见下方「需真机验证」。

## Unity 版本差异

- **2019.1+**：使用 `ScreenCapture.CaptureScreenshotIntoRenderTexture`，全程 GPU。
- **2018.x**：没有上述 API，`Screen` 模式退化为 `ReadPixels`（同步，会有可感知开销）。2018 项目建议使用 `Camera` 模式。
- **不支持 AsyncGPUReadback 的设备**（WebGL 不涉及；部分 OpenGL ES 设备）：自动改用同步读取打包后的小纹理。
- 代码只使用 C# 4 语法，兼容 2018 的旧脚本运行时；Unity 2023+ 中废弃的 API 已用宏区分。

## 需真机验证 / 已知限制

这套代码没有在每个 Unity 版本和每台设备上实际跑过。GPU 打包着色器的字节布局和 BT.709 色彩转换已用 CPU 模拟验证，安卓 C++ 已通过编译器检查，其余部分需要你在目标平台上测试。重点检查以下几项：

1. **画面方向。** 不同图形 API 的纹理原点不同，代码按 Unity 的约定自动处理。如果某个平台录出来上下颠倒，对该平台打开 `invertVertical`，例如：
   `settings.invertVertical = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Vulkan;`
2. **亮度。** 线性颜色空间项目会自动做 sRGB 编码。如果录出来偏暗或发白，把 `colorMode` 改成 `ConvertLinearToGamma` 或 `NoConversion`。
3. **安卓机型差异。** 编码器优先使用 NV12 输入，不支持时自动切换 I420；分辨率已对齐到 16。个别老旧芯片仍可能出现花屏或色偏，可以降低分辨率或改用 Custom 尺寸测试。
4. **安卓 IL2CPP 源码插件。** 代码默认按 Unity 将 `.cpp` 链接进主程序处理（`DllImport("__Internal")`）。如果你的 Unity 版本报 `EntryPointNotFoundException`，改用预编译 `.so` 方案（安装第 3 步）。
5. **音频。** 抓取的是 AudioListener 的最终混音，只支持 44.1k/48k 采样率（Unity 默认值）。WebGL 版暂不包含游戏声音。
6. **录制中旋转屏幕 / 改变窗口尺寸。** 输出分辨率在开始时确定，之后画面会被拉伸到原尺寸。
7. **保存位置。** 文件存放在应用私有目录。若要存入手机相册，需要额外接入 iOS Photos 框架或安卓 MediaStore。
8. **Linux 版 ffmpeg。** 默认用 libx264 软件编码，1080p60 约占 1~2 个 CPU 核心；有 NVIDIA 显卡时可把 `ffmpegVideoArgs` 改成 `-c:v h264_nvenc -preset p4 -cq 21`。分发时注意 ffmpeg 自身的许可证。

## 进一步优化方向

当前方案在 CPU 端仍有一次「GPU→内存→编码器」的拷贝（1080p 每帧约 3MB）。若要做到零拷贝，需要按图形 API 编写渲染线程原生插件：安卓把纹理直接渲染到 MediaCodec 的输入 Surface（EGL），Windows 把 D3D11 纹理通过 DXGI 设备管理器直接交给 MFT，苹果通过 IOSurface 共享 Metal 纹理。工作量较大，且需分别适配 GLES/Vulkan/D3D11/D3D12/Metal，可以在当前方案跑通后再按需推进。

## 目录结构

```
Assets/
  GameRecorder/
    Runtime/                 C# 运行时（GameRecorder 为入口）
      Internal/              采集管线、编码线程、时钟与音频缓冲
      Backends/              原生 / FFmpeg / WebGL 后端
    Resources/GameRecorder/  YuvPack.shader（GPU 打包）
    Editor/                  iOS 构建后处理（链接系统框架）
    Samples/                 示例 UI
  Plugins/
    Android/                 NDK MediaCodec 编码器（C++）
    iOS/                     AVFoundation 编码器（Objective-C++，macOS 共用）
    WebGL/                   MediaRecorder 桥接（jslib）
NativeSource/                Windows / macOS / Android 构建脚本（不在 Assets 内，Unity 不会导入）
```

## AI 生成内容说明

本仓库的代码、文档及其他项目材料均在人工智能（AI）的协助下生成。AI 生成的内容可能需要进一步核实；请根据实际内容评估，并对照源代码及目标设备测试技术细节。

完整说明：[AI_GENERATED.md](AI_GENERATED.md)
