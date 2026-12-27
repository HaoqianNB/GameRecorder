using System;
using System.Runtime.InteropServices;
using System.Text;

namespace GameRecorderKit.Internal
{
    /// <summary>
    /// 调用平台硬件编码器的原生插件：
    ///   Windows  -> Media Foundation (GameRecorderNative.dll)
    ///   macOS    -> AVFoundation    (GameRecorderNative.bundle)
    ///   iOS/tvOS -> AVFoundation    (Plugins/iOS/*.mm，随 Xcode 工程编译)
    ///   Android  -> NDK MediaCodec  (Plugins/Android/*.cpp，IL2CPP 自动编译；Mono 需预编译 .so)
    /// </summary>
    internal sealed class NativeBackend : IRecorderBackend
    {
#if (UNITY_IOS || UNITY_TVOS || UNITY_VISIONOS) && !UNITY_EDITOR
        const string Lib = "__Internal";
#elif UNITY_ANDROID && !UNITY_EDITOR && ENABLE_IL2CPP && !GAMERECORDER_ANDROID_PREBUILT
        const string Lib = "__Internal";
#else
        const string Lib = "GameRecorderNative";
#endif

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr GameRec_Open(byte[] utf8Path, int width, int height, int fps, int videoBitrate,
            int gopFrames, int codec, int audioSampleRate, int audioChannels, int audioBitrate);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern int GameRec_GetInputLayout(IntPtr handle);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern int GameRec_WriteVideo(IntPtr handle, byte[] data, int size, long ptsUs);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern int GameRec_WriteAudio(IntPtr handle, float[] samples, int frameCount, long ptsUs);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern int GameRec_Close(IntPtr handle);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr GameRec_GetLastError();

        IntPtr _handle;
        int _layout;
        string _lastError;

        public string Name { get { return "Native"; } }
        public string LastError { get { return _lastError; } }
        public int InputLayout { get { return _layout; } }

        public bool Open(BackendOpenParams p, out string error)
        {
            _handle = GameRec_Open(Utf8Z(p.OutputPath), p.Width, p.Height, p.Fps, p.VideoBitrate, p.GopFrames,
                p.Codec, p.AudioSampleRate, p.AudioChannels, p.AudioBitrate);
            if (_handle == IntPtr.Zero)
            {
                error = NativeError();
                return false;
            }
            _layout = GameRec_GetInputLayout(_handle);
            error = null;
            return true;
        }

        public int WriteVideo(byte[] data, int size, long ptsUs)
        {
            if (_handle == IntPtr.Zero) return -1;
            int rc = GameRec_WriteVideo(_handle, data, size, ptsUs);
            if (rc < 0) _lastError = NativeError();
            return rc;
        }

        public int WriteAudio(float[] interleaved, int frames, long ptsUs)
        {
            if (_handle == IntPtr.Zero) return -1;
            int rc = GameRec_WriteAudio(_handle, interleaved, frames, ptsUs);
            if (rc < 0) _lastError = NativeError();
            return rc;
        }

        public bool Close(out string error)
        {
            if (_handle == IntPtr.Zero) { error = "未打开"; return false; }
            int rc = GameRec_Close(_handle);
            _handle = IntPtr.Zero;
            error = rc == 0 ? null : NativeError();
            return rc == 0;
        }

        static string NativeError()
        {
            try
            {
                IntPtr p = GameRec_GetLastError();
                if (p == IntPtr.Zero) return "未知错误";
                // 原生层错误信息为 ASCII
                string s = Marshal.PtrToStringAnsi(p);
                return string.IsNullOrEmpty(s) ? "未知错误" : s;
            }
            catch (Exception e) { return e.Message; }
        }

        static byte[] Utf8Z(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            byte[] z = new byte[b.Length + 1];
            Buffer.BlockCopy(b, 0, z, 0, b.Length);
            return z;
        }
    }
}
