using System.Runtime.InteropServices;

namespace GameRecorderKit.Internal
{
    /// <summary>
    /// WebGL：浏览器端 canvas.captureStream + MediaRecorder 直接录制画布，
    /// 不做 GPU 回读，对游戏性能几乎零开销。停止后浏览器自动下载文件。
    /// </summary>
    internal static class WebGLRecorderBridge
    {
        public const int StateIdle = 0, StateRecording = 1, StatePaused = 2, StateFinalizing = 3;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int GameRecWeb_IsSupported();
        [DllImport("__Internal")] static extern int GameRecWeb_Start(int fps, int videoBitrate, string fileName);
        [DllImport("__Internal")] static extern void GameRecWeb_Stop();
        [DllImport("__Internal")] static extern void GameRecWeb_Pause();
        [DllImport("__Internal")] static extern void GameRecWeb_Resume();
        [DllImport("__Internal")] static extern int GameRecWeb_GetState();

        public static bool IsSupported { get { return GameRecWeb_IsSupported() != 0; } }
        public static bool Start(int fps, int bitrate, string fileName) { return GameRecWeb_Start(fps, bitrate, fileName) != 0; }
        public static void Stop() { GameRecWeb_Stop(); }
        public static void Pause() { GameRecWeb_Pause(); }
        public static void Resume() { GameRecWeb_Resume(); }
        public static int State { get { return GameRecWeb_GetState(); } }
#else
        public static bool IsSupported { get { return false; } }
        public static bool Start(int fps, int bitrate, string fileName) { return false; }
        public static void Stop() { }
        public static void Pause() { }
        public static void Resume() { }
        public static int State { get { return StateIdle; } }
#endif
    }
}
