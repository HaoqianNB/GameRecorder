using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace GameRecorderKit.Internal
{
    /// <summary>
    /// 独立编码线程：拥有编码后端的全部生命周期（打开/写入/关闭都在这个线程上）。
    /// 主线程只做 memcpy 和入队，编码器再慢也不会阻塞游戏；
    /// 缓冲池耗尽时主线程直接丢帧，保证游戏帧率优先。
    /// </summary>
    internal sealed class EncoderWorker
    {
        struct VideoFrame
        {
            public byte[] Data;
            public long PtsUs;
        }

        readonly object _lock = new object();
        readonly Queue<VideoFrame> _queue = new Queue<VideoFrame>();
        readonly Stack<byte[]> _free = new Stack<byte[]>();
        readonly AutoResetEvent _wake = new AutoResetEvent(false);
        readonly ManualResetEvent _opened = new ManualResetEvent(false);
        readonly List<IRecorderBackend> _candidates;
        readonly BackendOpenParams _params;
        readonly AudioRingBuffer _audio;
        readonly RecordingClock _clock;

        Thread _thread;
        IRecorderBackend _backend;
        string _openError;
        volatile bool _stopRequested;
        volatile bool _finished;
        volatile string _fatalError;
        string _closeError;
        bool _closeOk;
        int _encoded;
        int _encoderDropped;
        int _consecutiveErrors;
        long _audioFramesWritten;

        public EncoderWorker(List<IRecorderBackend> candidates, BackendOpenParams p, int frameBytes, int bufferCount,
            AudioRingBuffer audio, RecordingClock clock)
        {
            _candidates = candidates;
            _params = p;
            _audio = audio;
            _clock = clock;
            for (int i = 0; i < bufferCount; i++) _free.Push(new byte[frameBytes]);
        }

        public string BackendName { get { IRecorderBackend b = _backend; return b != null ? b.Name : "-"; } }
        public int InputLayout { get { IRecorderBackend b = _backend; return b != null ? b.InputLayout : 0; } }
        public bool IsFinished { get { return _finished; } }
        public string FatalError { get { return _fatalError; } }
        public string CloseError { get { return _closeError; } }
        public bool CloseOk { get { return _closeOk; } }
        public int EncodedFrames { get { return Thread.VolatileRead(ref _encoded); } }
        public int EncoderDroppedFrames { get { return Thread.VolatileRead(ref _encoderDropped); } }

        /// <summary>启动线程并等待后端打开（主线程会短暂阻塞，通常 &lt; 300ms）。</summary>
        public bool Open(int timeoutMs, out string error)
        {
            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Name = "GameRecorder.Encoder";
            _thread.Start();
            if (!_opened.WaitOne(timeoutMs))
            {
                _stopRequested = true;
                _wake.Set();
                error = "编码器初始化超时";
                return false;
            }
            error = _openError;
            return _backend != null;
        }

        public byte[] TryRentBuffer()
        {
            lock (_lock) return _free.Count > 0 ? _free.Pop() : null;
        }

        public void ReturnBuffer(byte[] buffer)
        {
            lock (_lock) _free.Push(buffer);
        }

        public void SubmitVideo(byte[] data, long ptsUs)
        {
            VideoFrame f;
            f.Data = data;
            f.PtsUs = ptsUs;
            lock (_lock) _queue.Enqueue(f);
            _wake.Set();
        }

        public void RequestStop()
        {
            _stopRequested = true;
            _wake.Set();
        }

        public bool Join(int timeoutMs)
        {
            return _thread == null || _thread.Join(timeoutMs);
        }

        void Run()
        {
            StringBuilder errors = new StringBuilder();
            IRecorderBackend opened = null;
            for (int i = 0; i < _candidates.Count; i++)
            {
                IRecorderBackend b = _candidates[i];
                string err = null;
                bool ok;
                try { ok = b.Open(_params, out err); }
                catch (Exception e) { ok = false; err = e.GetType().Name + ": " + e.Message; }
                if (ok) { opened = b; break; }
                errors.AppendFormat("[{0}] {1}\n", b.Name, err);
            }
            _openError = opened == null ? errors.ToString() : null;
            _backend = opened;
            _opened.Set();
            if (opened == null) { _finished = true; return; }

            float[] audioChunk = _params.AudioSampleRate > 0
                ? new float[(_params.AudioSampleRate / 20) * _params.AudioChannels] // 50ms
                : null;
            try
            {
                while (true)
                {
                    _wake.WaitOne(10);
                    bool stopping = _stopRequested;
                    DrainVideo();
                    if (audioChunk != null) DrainAudio(audioChunk, stopping);
                    if (_fatalError != null) break;
                    if (stopping)
                    {
                        bool empty;
                        lock (_lock) empty = _queue.Count == 0;
                        if (empty) break;
                    }
                }
            }
            catch (Exception e)
            {
                _fatalError = "编码线程异常: " + e.Message;
            }

            string closeErr = null;
            bool closeOk = false;
            try { closeOk = _backend.Close(out closeErr); }
            catch (Exception e) { closeErr = e.Message; }
            _closeOk = closeOk;
            _closeError = closeErr;
            _finished = true;
        }

        void DrainVideo()
        {
            while (true)
            {
                VideoFrame f;
                lock (_lock)
                {
                    if (_queue.Count == 0) return;
                    f = _queue.Dequeue();
                }
                int rc;
                try { rc = _backend.WriteVideo(f.Data, f.Data.Length, f.PtsUs); }
                catch (Exception e) { rc = -1; _fatalError = "视频编码异常: " + e.Message; }
                lock (_lock) _free.Push(f.Data);

                if (rc == 0) { Interlocked.Increment(ref _encoded); _consecutiveErrors = 0; }
                else if (rc > 0) { Interlocked.Increment(ref _encoderDropped); _consecutiveErrors = 0; }
                else if (++_consecutiveErrors >= 5 && _fatalError == null)
                {
                    _fatalError = "视频编码持续失败: " + _backend.LastError;
                }
            }
        }

        void DrainAudio(float[] chunk, bool stopping)
        {
            int sr = _params.AudioSampleRate;
            int chunkFrames = chunk.Length / _params.AudioChannels;

            if (!stopping)
            {
                // 以录制时钟为准校正音频：
                // 1) 没有音频数据（无 AudioListener / 切场景 / 音频被禁用）时补静音，保证音轨连续、音画同步；
                // 2) 补过静音后真实音频又涌入导致超前时，丢弃多出来的部分。
                long expected = (long)(_clock.Seconds * sr);
                long have = _audioFramesWritten + _audio.AvailableFrames;
                long tolerance = sr / 4;
                long behind = expected - have;
                if (behind > tolerance)
                {
                    long fill = behind - sr / 20;
                    Array.Clear(chunk, 0, chunk.Length);
                    while (fill > 0)
                    {
                        int n = (int)Math.Min(fill, chunkFrames);
                        WriteAudioChunk(chunk, n);
                        fill -= n;
                    }
                }
                else if (-behind > tolerance)
                {
                    _audio.Skip((int)(-behind - sr / 20));
                }
            }

            int read;
            while ((read = _audio.Read(chunk, chunkFrames)) > 0) WriteAudioChunk(chunk, read);
        }

        void WriteAudioChunk(float[] chunk, int frames)
        {
            long pts = _audioFramesWritten * 1000000L / _params.AudioSampleRate;
            try
            {
                if (_backend.WriteAudio(chunk, frames, pts) < 0 && _fatalError == null)
                    _fatalError = "音频编码失败: " + _backend.LastError;
            }
            catch (Exception e) { _fatalError = "音频编码异常: " + e.Message; }
            _audioFramesWritten += frames;
        }
    }
}
