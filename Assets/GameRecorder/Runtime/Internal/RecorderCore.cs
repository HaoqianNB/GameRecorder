using System;
using System.Diagnostics;
using UnityEngine;

namespace GameRecorderKit.Internal
{
    internal struct ResolvedConfig
    {
        public int Width, Height, Fps, VideoBitrate, GopFrames, Codec;
        public int AudioSampleRate, AudioChannels, AudioBitrate;
    }

    internal static class SettingsResolver
    {
        public static ResolvedConfig Resolve(GameRecorderSettings s, int sourceWidth, int sourceHeight)
        {
            int fps; int maxLong; float scale; float bitsPerPixel;
            switch (s.quality)
            {
                case RecorderQuality.Low: fps = 30; maxLong = 1280; scale = 1f; bitsPerPixel = 0.12f; break;
                case RecorderQuality.Medium: fps = 30; maxLong = 1920; scale = 1f; bitsPerPixel = 0.11f; break;
                case RecorderQuality.High: fps = 60; maxLong = 1920; scale = 1f; bitsPerPixel = 0.10f; break;
                case RecorderQuality.Ultra: fps = 60; maxLong = 3840; scale = 1f; bitsPerPixel = 0.09f; break;
                default:
                    fps = Mathf.Clamp(s.frameRate, 10, 120);
                    maxLong = Mathf.Clamp(s.maxLongSide, 320, 4096);
                    scale = Mathf.Clamp(s.resolutionScale, 0.25f, 1f);
                    bitsPerPixel = 0.10f;
                    break;
            }
            // 很多手机硬件编码器长边上限是 1920，预设模式下保守处理
            if (Application.isMobilePlatform && s.quality != RecorderQuality.Custom) maxLong = Mathf.Min(maxLong, 1920);

            float w = Mathf.Max(16, sourceWidth) * scale;
            float h = Mathf.Max(16, sourceHeight) * scale;
            float longSide = Mathf.Max(w, h);
            if (longSide > maxLong) { float k = maxLong / longSide; w *= k; h *= k; }

            // 宽度对齐 16（YUV 打包和硬件编码器都需要），安卓高度也对齐 16 以兼容老芯片
            int heightAlign = Application.platform == RuntimePlatform.Android ? 16 : 8;
            ResolvedConfig c = new ResolvedConfig();
            c.Width = Mathf.Min(AlignNearest(Mathf.RoundToInt(w), 16), 4096);
            c.Height = Mathf.Min(AlignNearest(Mathf.RoundToInt(h), heightAlign), 4096);
            c.Fps = fps;

            double autoRate = (double)c.Width * c.Height * fps * bitsPerPixel;
            double maxRate = Application.isMobilePlatform ? 25000000.0 : 80000000.0;
            c.VideoBitrate = s.videoBitrate > 0 ? s.videoBitrate : (int)Math.Max(1500000.0, Math.Min(maxRate, autoRate));
            c.GopFrames = Mathf.Max(1, Mathf.RoundToInt(fps * Mathf.Clamp(s.keyframeIntervalSeconds, 0.5f, 10f)));
            c.Codec = (int)s.codec;
            c.AudioBitrate = Mathf.Clamp(s.audioBitrate, 64000, 320000);
            return c;
        }

        static int AlignNearest(int v, int a)
        {
            int r = ((v + a / 2) / a) * a;
            return r < a ? a : r;
        }
    }

    /// <summary>线程安全的录制时钟（支持暂停）。视频和音频时间戳都以它为基准。</summary>
    internal sealed class RecordingClock
    {
        readonly Stopwatch _sw = new Stopwatch();
        readonly object _lock = new object();
        long _pausedTicks;
        long _pauseStart = -1;

        public void Start()
        {
            lock (_lock) { _sw.Reset(); _sw.Start(); _pausedTicks = 0; _pauseStart = -1; }
        }

        public void Pause()
        {
            lock (_lock) { if (_pauseStart < 0) _pauseStart = _sw.ElapsedTicks; }
        }

        public void Resume()
        {
            lock (_lock)
            {
                if (_pauseStart >= 0) { _pausedTicks += _sw.ElapsedTicks - _pauseStart; _pauseStart = -1; }
            }
        }

        public double Seconds
        {
            get
            {
                lock (_lock)
                {
                    long now = _pauseStart >= 0 ? _pauseStart : _sw.ElapsedTicks;
                    return (now - _pausedTicks) / (double)Stopwatch.Frequency;
                }
            }
        }
    }

    /// <summary>
    /// 音频环形缓冲：音频线程写入（OnAudioFilterRead），编码线程读取。
    /// 写入时把任意声道布局下混为单声道或立体声。
    /// </summary>
    internal sealed class AudioRingBuffer
    {
        readonly float[] _buffer;
        readonly int _channels;
        readonly int _capacityFrames;
        readonly object _lock = new object();
        long _writeFrames;
        long _readFrames;
        long _overflowFrames;

        public AudioRingBuffer(int sampleRate, int channels, float seconds)
        {
            _channels = channels;
            _capacityFrames = Mathf.Max(4096, (int)(sampleRate * seconds));
            _buffer = new float[_capacityFrames * channels];
        }

        public int Channels { get { return _channels; } }
        public long OverflowFrames { get { lock (_lock) return _overflowFrames; } }
        public int AvailableFrames { get { lock (_lock) return (int)(_writeFrames - _readFrames); } }

        public void Clear()
        {
            lock (_lock) { _writeFrames = 0; _readFrames = 0; }
        }

        public void WriteFromAudioThread(float[] data, int srcChannels)
        {
            if (data == null || srcChannels <= 0) return;
            int frames = data.Length / srcChannels;
            lock (_lock)
            {
                long free = _capacityFrames - (_writeFrames - _readFrames);
                if (frames > free) { _overflowFrames += frames; return; }
                int pos = (int)(_writeFrames % _capacityFrames);
                for (int f = 0; f < frames; f++)
                {
                    float l, r;
                    Downmix(data, f * srcChannels, srcChannels, out l, out r);
                    int o = pos * _channels;
                    if (_channels == 1) _buffer[o] = (l + r) * 0.5f;
                    else { _buffer[o] = l; _buffer[o + 1] = r; }
                    if (++pos == _capacityFrames) pos = 0;
                }
                _writeFrames += frames;
            }
        }

        public int Read(float[] dst, int maxFrames)
        {
            lock (_lock)
            {
                int n = (int)Math.Min(maxFrames, _writeFrames - _readFrames);
                if (n <= 0) return 0;
                int pos = (int)(_readFrames % _capacityFrames);
                int first = Math.Min(n, _capacityFrames - pos);
                Array.Copy(_buffer, pos * _channels, dst, 0, first * _channels);
                if (n > first) Array.Copy(_buffer, 0, dst, first * _channels, (n - first) * _channels);
                _readFrames += n;
                return n;
            }
        }

        public void Skip(int frames)
        {
            lock (_lock)
            {
                long n = Math.Min(frames, _writeFrames - _readFrames);
                if (n > 0) _readFrames += n;
            }
        }

        const float k = 0.7071f;

        static void Downmix(float[] d, int i, int ch, out float l, out float r)
        {
            switch (ch)
            {
                case 1: l = r = d[i]; return;
                case 2: l = d[i]; r = d[i + 1]; return;
                case 4: // FL FR RL RR
                    l = d[i] + k * d[i + 2]; r = d[i + 1] + k * d[i + 3]; return;
                case 5: // FL FR C RL RR
                    l = d[i] + k * d[i + 2] + k * d[i + 3]; r = d[i + 1] + k * d[i + 2] + k * d[i + 4]; return;
                case 6: // FL FR C LFE SL SR
                    l = d[i] + k * d[i + 2] + k * d[i + 4]; r = d[i + 1] + k * d[i + 2] + k * d[i + 5]; return;
                case 8: // FL FR C LFE RL RR SL SR
                    l = d[i] + k * d[i + 2] + k * (d[i + 4] + d[i + 6]);
                    r = d[i + 1] + k * d[i + 2] + k * (d[i + 5] + d[i + 7]);
                    return;
                default:
                    l = d[i]; r = ch > 1 ? d[i + 1] : d[i]; return;
            }
        }
    }
}
