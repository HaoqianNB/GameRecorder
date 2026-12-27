using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GameRecorderKit.Internal
{
    /// <summary>
    /// 桌面后备方案：把 NV12 原始帧通过管道喂给 ffmpeg 进程。
    /// 音频先写到临时 WAV，结束时再用 ffmpeg 合成（视频流直接 copy，不二次编码）。
    /// ffmpeg 只接受恒定帧率的 rawvideo，因此这里按时间戳重复帧来填补游戏掉帧造成的空隙。
    /// </summary>
    internal sealed class FFmpegPipeBackend : IRecorderBackend
    {
        Process _proc;
        Stream _stdin;
        BackendOpenParams _p;
        string _videoTarget;
        string _wavPath;
        FileStream _wav;
        long _wavDataBytes;
        long _framesWritten;
        byte[] _pcm;
        string _lastError;
        readonly StringBuilder _stderr = new StringBuilder();
        readonly object _errLock = new object();

        public string Name { get { return "FFmpeg"; } }
        public string LastError { get { return _lastError; } }
        public int InputLayout { get { return 0; } } // NV12

        public bool Open(BackendOpenParams p, out string error)
        {
            _p = p;
            bool hasAudio = p.AudioSampleRate > 0;
            string basePath = Path.Combine(Path.GetDirectoryName(p.OutputPath), Path.GetFileNameWithoutExtension(p.OutputPath));
            _videoTarget = hasAudio ? basePath + ".video_tmp.mp4" : p.OutputPath;

            string args = string.Format(CultureInfo.InvariantCulture,
                "-hide_banner -loglevel error -y -f rawvideo -pix_fmt nv12 -video_size {0}x{1} -framerate {2} -i pipe:0 " +
                "{3} -g {4} -maxrate {5} -bufsize {6} -pix_fmt yuv420p " +
                "-colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv -movflags +faststart \"{7}\"",
                p.Width, p.Height, p.Fps, p.FFmpegVideoArgs, p.GopFrames, p.VideoBitrate, p.VideoBitrate * 2L, _videoTarget);

            ProcessStartInfo psi = new ProcessStartInfo(p.FFmpegExe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = false;

            _proc = new Process();
            _proc.StartInfo = psi;
            _proc.ErrorDataReceived += OnStderr;
            _proc.Start(); // 找不到 ffmpeg 时抛异常，由 EncoderWorker 捕获并尝试下一个后端
            _proc.BeginErrorReadLine();
            _stdin = _proc.StandardInput.BaseStream;

            Thread.Sleep(150);
            if (_proc.HasExited)
            {
                error = "ffmpeg 启动后立即退出: " + StderrTail();
                return false;
            }

            if (hasAudio)
            {
                _wavPath = basePath + ".audio_tmp.wav";
                _wav = new FileStream(_wavPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
                WriteWavHeader(_wav, p.AudioSampleRate, p.AudioChannels, 0);
            }
            error = null;
            return true;
        }

        void OnStderr(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (_errLock)
            {
                if (_stderr.Length > 4000) _stderr.Remove(0, 2000);
                _stderr.AppendLine(e.Data);
            }
        }

        string StderrTail()
        {
            lock (_errLock) return _stderr.ToString();
        }

        public int WriteVideo(byte[] data, int size, long ptsUs)
        {
            long index = (ptsUs * _p.Fps + 500000L) / 1000000L;
            long repeats = index + 1 - _framesWritten;
            if (repeats <= 0) return 1;
            long cap = _p.Fps * 2L; // 单次最多补 2 秒，之后的帧会继续追赶
            if (repeats > cap) repeats = cap;
            try
            {
                for (long i = 0; i < repeats; i++) _stdin.Write(data, 0, size);
            }
            catch (Exception e)
            {
                _lastError = "写入 ffmpeg 管道失败: " + e.Message + "\n" + StderrTail();
                return -1;
            }
            _framesWritten += repeats;
            return 0;
        }

        public int WriteAudio(float[] interleaved, int frames, long ptsUs)
        {
            if (_wav == null) return 0;
            int count = frames * _p.AudioChannels;
            int bytes = count * 2;
            if (_pcm == null || _pcm.Length < bytes) _pcm = new byte[bytes];
            for (int i = 0; i < count; i++)
            {
                float f = interleaved[i];
                if (f > 1f) f = 1f; else if (f < -1f) f = -1f;
                short v = (short)(f * 32767f);
                _pcm[i * 2] = (byte)(v & 0xFF);
                _pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }
            try { _wav.Write(_pcm, 0, bytes); }
            catch (Exception e) { _lastError = "写入临时音频失败: " + e.Message; return -1; }
            _wavDataBytes += bytes;
            return 0;
        }

        public bool Close(out string error)
        {
            error = null;
            try { _stdin.Flush(); _stdin.Close(); } catch { }

            if (!_proc.WaitForExit(120000))
            {
                try { _proc.Kill(); } catch { }
                error = "ffmpeg 超时未退出";
            }
            else if (_proc.ExitCode != 0)
            {
                error = "ffmpeg 编码失败 (exit " + _proc.ExitCode + "): " + StderrTail();
            }

            if (_wav != null)
            {
                try
                {
                    _wav.Seek(0, SeekOrigin.Begin);
                    WriteWavHeader(_wav, _p.AudioSampleRate, _p.AudioChannels, _wavDataBytes);
                    _wav.Close();
                }
                catch (Exception e) { if (error == null) error = "关闭临时音频失败: " + e.Message; }
                _wav = null;
            }

            if (error == null && _wavPath != null)
            {
                error = Mux();
            }

            TryDelete(_wavPath);
            if (_videoTarget != _p.OutputPath) TryDelete(_videoTarget);
            if (error != null) TryDelete(_p.OutputPath);
            return error == null;
        }

        string Mux()
        {
            string args = string.Format(CultureInfo.InvariantCulture,
                "-hide_banner -loglevel error -y -i \"{0}\" -i \"{1}\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a {2} -movflags +faststart \"{3}\"",
                _videoTarget, _wavPath, _p.AudioBitrate, _p.OutputPath);
            ProcessStartInfo psi = new ProcessStartInfo(_p.FFmpegExe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            try
            {
                using (Process mux = Process.Start(psi))
                {
                    string err = mux.StandardError.ReadToEnd();
                    mux.WaitForExit();
                    if (mux.ExitCode != 0) return "ffmpeg 合成音视频失败: " + err;
                }
            }
            catch (Exception e) { return "ffmpeg 合成音视频失败: " + e.Message; }
            return null;
        }

        static void TryDelete(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        static void WriteWavHeader(Stream s, int sampleRate, int channels, long dataBytes)
        {
            BinaryWriter w = new BinaryWriter(s);
            int blockAlign = channels * 2;
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write((int)Math.Min(int.MaxValue, 36 + dataBytes));
            w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt "));
            w.Write(16);
            w.Write((short)1);
            w.Write((short)channels);
            w.Write(sampleRate);
            w.Write(sampleRate * blockAlign);
            w.Write((short)blockAlign);
            w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data"));
            w.Write((int)Math.Min(int.MaxValue, dataBytes));
            w.Flush();
        }
    }
}
