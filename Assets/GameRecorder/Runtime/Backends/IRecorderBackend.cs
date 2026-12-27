using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace GameRecorderKit.Internal
{
    internal sealed class BackendOpenParams
    {
        public string OutputPath;
        public int Width, Height, Fps, VideoBitrate, GopFrames, Codec;
        public int AudioSampleRate;   // 0 = 不录音频
        public int AudioChannels;
        public int AudioBitrate;
        public string FFmpegExe;
        public string FFmpegVideoArgs;
    }

    /// <summary>
    /// 编码后端。除 Open 之外的所有方法只会在编码线程上调用，Open 也在编码线程上调用。
    /// 输入视频帧格式：YUV420 8bit，紧密排列（NV12 或 I420，由 InputLayout 决定），BT.709 limited range。
    /// </summary>
    internal interface IRecorderBackend
    {
        string Name { get; }
        string LastError { get; }
        /// <summary>0 = NV12，1 = I420</summary>
        int InputLayout { get; }
        bool Open(BackendOpenParams p, out string error);
        /// <summary>返回 0 成功，1 丢帧（非致命），&lt;0 错误</summary>
        int WriteVideo(byte[] data, int size, long ptsUs);
        int WriteAudio(float[] interleaved, int frames, long ptsUs);
        bool Close(out string error);
    }

    internal static class BackendFactory
    {
        public static List<IRecorderBackend> Create(GameRecorderSettings s)
        {
            List<IRecorderBackend> list = new List<IRecorderBackend>();

#if UNITY_EDITOR_LINUX || (UNITY_STANDALONE_LINUX && !UNITY_EDITOR)
            bool tryNative = false;
#elif UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_IOS || UNITY_TVOS || UNITY_VISIONOS || UNITY_ANDROID
            bool tryNative = true;
#else
            bool tryNative = false;
#endif
            if (tryNative) list.Add(new NativeBackend());

            if (s.allowFFmpegFallback && IsDesktop()) list.Add(new FFmpegPipeBackend());
            return list;
        }

        public static bool IsDesktop()
        {
            switch (Application.platform)
            {
                case RuntimePlatform.WindowsPlayer:
                case RuntimePlatform.WindowsEditor:
                case RuntimePlatform.OSXPlayer:
                case RuntimePlatform.OSXEditor:
                case RuntimePlatform.LinuxPlayer:
                case RuntimePlatform.LinuxEditor:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>必须在主线程调用（会访问 Application.streamingAssetsPath）</summary>
        public static string ResolveFFmpeg(GameRecorderSettings s)
        {
            if (!string.IsNullOrEmpty(s.ffmpegPath)) return s.ffmpegPath;
            bool windows = Application.platform == RuntimePlatform.WindowsPlayer || Application.platform == RuntimePlatform.WindowsEditor;
            string exe = windows ? "ffmpeg.exe" : "ffmpeg";
            try
            {
                string bundled = Path.Combine(Path.Combine(Application.streamingAssetsPath, "ffmpeg"), exe);
                if (File.Exists(bundled)) return bundled;
            }
            catch { }
            return exe; // 交给系统 PATH
        }
    }
}
