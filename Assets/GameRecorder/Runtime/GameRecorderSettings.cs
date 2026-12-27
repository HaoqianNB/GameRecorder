using System;
using UnityEngine;

namespace GameRecorderKit
{
    /// <summary>画质预设</summary>
    public enum RecorderQuality
    {
        /// <summary>长边 1280，30fps</summary>
        Low,
        /// <summary>长边 1920，30fps</summary>
        Medium,
        /// <summary>长边 1920，60fps（默认）</summary>
        High,
        /// <summary>原生分辨率（桌面最高 3840，移动端最高 1920），60fps</summary>
        Ultra,
        /// <summary>使用下方自定义参数</summary>
        Custom
    }

    public enum RecorderCaptureSource
    {
        /// <summary>抓取最终屏幕画面（含所有 UI，兼容内置管线/URP/HDRP）。Unity 2018 下会退化为 ReadPixels。</summary>
        Screen,
        /// <summary>只抓取指定相机（仅内置渲染管线，开销最低，不含 Overlay UI）。</summary>
        Camera
    }

    public enum RecorderVideoCodec
    {
        H264 = 0,
        /// <summary>HEVC/H.265：同画质体积更小，设备不支持时自动回退 H.264</summary>
        HEVC = 1
    }

    public enum RecorderColorMode
    {
        /// <summary>根据项目颜色空间自动处理</summary>
        Auto,
        /// <summary>强制做 线性 → sRGB 转换（录出来偏暗时使用）</summary>
        ConvertLinearToGamma,
        /// <summary>不做转换（录出来偏亮/发白时使用）</summary>
        NoConversion
    }

    [Serializable]
    public class GameRecorderSettings
    {
        [Tooltip("画质预设。选 Custom 时使用下面的自定义参数")]
        public RecorderQuality quality = RecorderQuality.High;

        [Header("自定义参数（quality = Custom 时生效）")]
        [Range(10, 120)] public int frameRate = 60;
        [Tooltip("输出视频长边最大像素")] public int maxLongSide = 1920;
        [Range(0.25f, 1f)] public float resolutionScale = 1f;

        [Header("编码")]
        [Tooltip("视频码率 bps，0 = 按分辨率和帧率自动计算（任何预设下都生效）")]
        public int videoBitrate = 0;
        public RecorderVideoCodec codec = RecorderVideoCodec.H264;
        [Range(0.5f, 10f)] public float keyframeIntervalSeconds = 2f;

        [Header("音频")]
        public bool recordAudio = true;
        public int audioBitrate = 160000;

        [Header("采集")]
        public RecorderCaptureSource captureSource = RecorderCaptureSource.Screen;
        [Tooltip("Camera 模式下使用的相机，为空则用 Camera.main")]
        public Camera captureCamera;
        [Tooltip("同时在途的 GPU 回读数量，越大越不容易丢帧，但延迟和显存略增")]
        [Range(1, 6)] public int maxPendingReadbacks = 3;
        [Tooltip("编码队列长度（帧）。队列满时丢帧以保证游戏帧率")]
        [Range(2, 12)] public int encodeQueueLength = 4;
        [Tooltip("如果某个平台录出来上下颠倒，勾选此项")]
        public bool invertVertical = false;
        public RecorderColorMode colorMode = RecorderColorMode.Auto;
        [Tooltip("应用切到后台 / 失去焦点时自动暂停录制")]
        public bool pauseWhenAppPaused = true;

        [Header("输出")]
        [Tooltip("为空 = Application.persistentDataPath/Recordings")]
        public string outputDirectory = "";
        public string fileNamePrefix = "Recording";

        [Header("FFmpeg 后备（Linux，或桌面端缺少原生插件时）")]
        public bool allowFFmpegFallback = true;
        [Tooltip("为空则依次查找 StreamingAssets/ffmpeg/ffmpeg(.exe) 和系统 PATH")]
        public string ffmpegPath = "";
        public string ffmpegVideoArgs = "-c:v libx264 -preset veryfast -crf 20";

        public bool verboseLog = false;

        public GameRecorderSettings Clone()
        {
            return (GameRecorderSettings)MemberwiseClone();
        }
    }
}
