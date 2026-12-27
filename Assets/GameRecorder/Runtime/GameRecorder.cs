using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using GameRecorderKit.Internal;

namespace GameRecorderKit
{
    public enum RecorderState { Idle, Recording, Paused, Stopping, Finalizing }

    public struct RecorderStats
    {
        public RecorderState State;
        public double RecordedSeconds;
        public int Width, Height, FrameRate, VideoBitrate;
        /// <summary>提交到 GPU 的帧数</summary>
        public int CapturedFrames;
        /// <summary>编码器成功写入的帧数</summary>
        public int EncodedFrames;
        /// <summary>为保护游戏帧率而主动丢弃的帧数</summary>
        public int DroppedFrames;
        public string Backend, CaptureMode, OutputPath;
    }

    /// <summary>
    /// 游戏内录屏器。用法：
    ///   GameRecorder.GetOrCreate().StartRecording();
    ///   ...
    ///   GameRecorder.Instance.StopRecording();   // 完成后触发 RecordingFinished(path)
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("Game Recorder/Game Recorder")]
    public sealed class GameRecorder : MonoBehaviour
    {
        public GameRecorderSettings settings = new GameRecorderSettings();

        /// <summary>开始录制，参数为输出路径（WebGL 下为文件名）</summary>
        public event Action<string> RecordingStarted;
        /// <summary>文件写入完成，参数为输出路径</summary>
        public event Action<string> RecordingFinished;
        /// <summary>录制失败，参数为错误信息</summary>
        public event Action<string> RecordingFailed;

        static GameRecorder s_instance;
        public static GameRecorder Instance { get { return s_instance; } }

        public static GameRecorder GetOrCreate()
        {
            if (s_instance != null) return s_instance;
            GameObject go = new GameObject("[GameRecorder]");
            DontDestroyOnLoad(go);
            return go.AddComponent<GameRecorder>();
        }

#if UNITY_2019_2_OR_NEWER
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { s_instance = null; }
#endif

        RecorderState _state = RecorderState.Idle;
        ResolvedConfig _cfg;
        EncoderWorker _worker;
        FrameCapturer _capturer;
        RecordingClock _clock;
        AudioRingBuffer _audioRing;
        GameRecorderAudioTap _tap;
        Coroutine _loop;
        readonly WaitForEndOfFrame _endOfFrame = new WaitForEndOfFrame();

        long _lastSlot;
        long _lastRefusedSlot;
        int _captured, _droppedMain, _drainFrames;
        float _nextListenerCheck;
        bool _pausedByApp, _webgl;
        string _outputPath, _lastOutputPath, _lastError, _failure;

        public RecorderState State { get { return _state; } }
        public bool IsRecording { get { return _state == RecorderState.Recording || _state == RecorderState.Paused; } }
        public bool IsBusy { get { return _state != RecorderState.Idle; } }
        public string LastOutputPath { get { return _lastOutputPath; } }
        public string LastError { get { return _lastError; } }

        void Awake()
        {
            if (s_instance != null && s_instance != this)
            {
                Debug.LogWarning("[GameRecorder] 已存在一个 GameRecorder，移除重复组件");
                Destroy(this);
                return;
            }
            s_instance = this;
        }

        // ------------------------------------------------------------------ 公共 API

        public bool StartRecording(string outputPath = null)
        {
            if (_state != RecorderState.Idle)
            {
                Debug.LogWarning("[GameRecorder] 当前状态为 " + _state + "，无法开始新的录制");
                return false;
            }
            _lastError = null;
            _failure = null;
            if (settings == null) settings = new GameRecorderSettings();
#if UNITY_WEBGL && !UNITY_EDITOR
            return StartWebGL(settings, outputPath);
#else
            return StartNative(settings, outputPath);
#endif
        }

        public void StopRecording()
        {
            if (_state != RecorderState.Recording && _state != RecorderState.Paused) return;
            if (_webgl)
            {
                WebGLRecorderBridge.Stop();
                _state = RecorderState.Finalizing;
                return;
            }
            if (_tap != null) _tap.Active = false;
            _state = RecorderState.Stopping; // 采集协程会等待在途回读完成再收尾
            _drainFrames = 0;
        }

        public void PauseRecording()
        {
            if (_state != RecorderState.Recording) return;
            _clock.Pause();
            if (_webgl) WebGLRecorderBridge.Pause();
            if (_tap != null) _tap.Active = false;
            _state = RecorderState.Paused;
        }

        public void ResumeRecording()
        {
            if (_state != RecorderState.Paused) return;
            _clock.Resume();
            if (_webgl) WebGLRecorderBridge.Resume();
            if (_tap != null) _tap.Active = true;
            _pausedByApp = false;
            _state = RecorderState.Recording;
        }

        public RecorderStats GetStats()
        {
            RecorderStats s = new RecorderStats();
            s.State = _state;
            s.RecordedSeconds = _clock != null ? _clock.Seconds : 0;
            s.Width = _cfg.Width;
            s.Height = _cfg.Height;
            s.FrameRate = _cfg.Fps;
            s.VideoBitrate = _cfg.VideoBitrate;
            s.CapturedFrames = _captured;
            s.EncodedFrames = _worker != null ? _worker.EncodedFrames : 0;
            s.DroppedFrames = _droppedMain + (_worker != null ? _worker.EncoderDroppedFrames : 0);
            s.Backend = _webgl ? "WebGL MediaRecorder" : (_worker != null ? _worker.BackendName : "-");
            s.CaptureMode = _capturer != null ? _capturer.ModeDescription : "-";
            s.OutputPath = _outputPath;
            return s;
        }

        // ------------------------------------------------------------------ 启动

        bool StartNative(GameRecorderSettings s, string requestedPath)
        {
            Camera cam = null;
            int srcW = Screen.width, srcH = Screen.height;
            if (s.captureSource == RecorderCaptureSource.Camera)
            {
                cam = s.captureCamera != null ? s.captureCamera : Camera.main;
                if (cam != null && !FrameCapturer.IsScriptableRenderPipelineActive())
                {
                    srcW = cam.pixelWidth;
                    srcH = cam.pixelHeight;
                }
            }
            _cfg = SettingsResolver.Resolve(s, srcW, srcH);

            int sampleRate = AudioSettings.outputSampleRate;
            bool audio = s.recordAudio && (sampleRate == 44100 || sampleRate == 48000);
            if (s.recordAudio && !audio)
                Debug.LogWarning("[GameRecorder] 音频输出采样率 " + sampleRate + " Hz 不受支持（需 44100/48000），本次录制不含声音");
            _cfg.AudioSampleRate = audio ? sampleRate : 0;
            _cfg.AudioChannels = audio ? (AudioSettings.speakerMode == AudioSpeakerMode.Mono ? 1 : 2) : 0;

            try { _outputPath = BuildOutputPath(s, requestedPath, ".mp4"); }
            catch (Exception e) { return Fail("无法创建输出目录: " + e.Message); }

            BackendOpenParams p = new BackendOpenParams();
            p.OutputPath = _outputPath;
            p.Width = _cfg.Width;
            p.Height = _cfg.Height;
            p.Fps = _cfg.Fps;
            p.VideoBitrate = _cfg.VideoBitrate;
            p.GopFrames = _cfg.GopFrames;
            p.Codec = _cfg.Codec;
            p.AudioSampleRate = _cfg.AudioSampleRate;
            p.AudioChannels = _cfg.AudioChannels;
            p.AudioBitrate = _cfg.AudioBitrate;
            p.FFmpegExe = BackendFactory.ResolveFFmpeg(s);
            p.FFmpegVideoArgs = s.ffmpegVideoArgs;

            List<IRecorderBackend> candidates = BackendFactory.Create(s);
            if (candidates.Count == 0) return Fail("当前平台（" + Application.platform + "）没有可用的编码后端");

            _clock = new RecordingClock();
            _audioRing = audio ? new AudioRingBuffer(sampleRate, _cfg.AudioChannels, 2f) : null;
            int frameBytes = _cfg.Width * _cfg.Height * 3 / 2;
            _worker = new EncoderWorker(candidates, p, frameBytes, Mathf.Max(2, s.encodeQueueLength), _audioRing, _clock);

            string err;
            if (!_worker.Open(10000, out err))
            {
                _worker = null;
                return Fail("无法初始化编码器:\n" + err);
            }

            _capturer = FrameCapturer.Create(_cfg, s, cam, _worker.InputLayout, out err);
            if (_capturer == null)
            {
                _worker.RequestStop();
                _worker.Join(5000);
                _worker = null;
                TryDelete(_outputPath);
                return Fail(err);
            }

            _captured = 0;
            _droppedMain = 0;
            _lastSlot = -1;
            _lastRefusedSlot = -1;
            _pausedByApp = false;
            _webgl = false;

            if (_audioRing != null) EnsureAudioTap();
            _clock.Start();
            if (_tap != null) _tap.Active = true;
            _state = RecorderState.Recording;
            _loop = StartCoroutine(CaptureLoop());

            if (s.verboseLog)
            {
                Debug.Log(string.Format("[GameRecorder] 开始录制 {0}x{1}@{2} {3:0.0}Mbps 后端={4} 模式={5}\n{6}",
                    _cfg.Width, _cfg.Height, _cfg.Fps, _cfg.VideoBitrate / 1e6, _worker.BackendName,
                    _capturer.ModeDescription, _outputPath));
            }
            Action<string> h = RecordingStarted;
            if (h != null) h(_outputPath);
            return true;
        }

        bool StartWebGL(GameRecorderSettings s, string requested)
        {
            if (!WebGLRecorderBridge.IsSupported) return Fail("当前浏览器不支持 MediaRecorder / canvas.captureStream");
            _cfg = SettingsResolver.Resolve(s, Screen.width, Screen.height);
            string name = string.IsNullOrEmpty(requested)
                ? string.Format("{0}_{1:yyyyMMdd_HHmmss}", s.fileNamePrefix, DateTime.Now)
                : Path.GetFileNameWithoutExtension(requested);
            if (!WebGLRecorderBridge.Start(_cfg.Fps, _cfg.VideoBitrate, name)) return Fail("浏览器录制启动失败，详见浏览器控制台");
            _webgl = true;
            _outputPath = name;
            _clock = new RecordingClock();
            _clock.Start();
            _state = RecorderState.Recording;
            Action<string> h = RecordingStarted;
            if (h != null) h(name);
            return true;
        }

        // ------------------------------------------------------------------ 每帧

        IEnumerator CaptureLoop()
        {
            while (true)
            {
                yield return _endOfFrame;
                if (_capturer == null || _worker == null) yield break;

                int submitted = 0, dropped = 0;
                _capturer.Poll(_worker, ref submitted, ref dropped);
                _droppedMain += dropped;

                if (_state == RecorderState.Recording)
                {
                    TryCaptureFrame();
                }
                else if (_state == RecorderState.Stopping)
                {
                    _drainFrames++;
                    if (_capturer.PendingCount == 0 || _drainFrames > 30)
                    {
                        BeginFinalize();
                        yield break;
                    }
                }
                else if (_state != RecorderState.Paused)
                {
                    yield break;
                }
            }
        }

        /// <summary>
        /// 帧节奏：把真实时间量化到目标帧率的时间槽上。
        /// 游戏帧率高于录制帧率时均匀抽帧，低于时时间戳留空（可变帧率），音画始终按真实时间对齐。
        /// </summary>
        void TryCaptureFrame()
        {
            double t = _clock.Seconds * _cfg.Fps;
            if (_lastSlot >= 0 && t < _lastSlot + 0.5) return;
            long slot = (long)Math.Round(t);
            if (slot <= _lastSlot) slot = _lastSlot + 1;
            long ptsUs = slot * 1000000L / _cfg.Fps;

            if (_capturer.Capture(ptsUs, _worker))
            {
                _lastSlot = slot;
                _captured++;
            }
            else if (slot != _lastRefusedSlot)
            {
                _lastRefusedSlot = slot;
                _droppedMain++;
            }
        }

        void Update()
        {
            if (_state == RecorderState.Idle) return;

            if (_webgl)
            {
                if (_state == RecorderState.Finalizing && WebGLRecorderBridge.State == WebGLRecorderBridge.StateIdle)
                    Complete(true, null);
                return;
            }

            if (_worker != null && _worker.FatalError != null && _failure == null && IsRecording)
            {
                _failure = _worker.FatalError;
                StopRecording();
            }

            if (_state == RecorderState.Finalizing && _worker != null && _worker.IsFinished)
            {
                bool ok = _worker.CloseOk && _failure == null;
                string err = _failure != null ? _failure : _worker.CloseError;
                Complete(ok, err);
                return;
            }

            if (_state == RecorderState.Recording && _audioRing != null && Time.unscaledTime >= _nextListenerCheck)
            {
                _nextListenerCheck = Time.unscaledTime + 1f;
                EnsureAudioTap(); // 切场景后 AudioListener 可能换了
            }
        }

        void BeginFinalize()
        {
            if (_capturer != null) { _capturer.Dispose(); _capturer = null; }
            DetachAudioTap();
            _state = RecorderState.Finalizing;
            if (_worker != null) _worker.RequestStop();
        }

        void Complete(bool ok, string error)
        {
            _state = RecorderState.Idle;
            _worker = null;
            _loop = null;
            _webgl = false;
            if (ok)
            {
                _lastOutputPath = _outputPath;
                if (settings != null && settings.verboseLog) Debug.Log("[GameRecorder] 录制完成: " + _outputPath);
                Action<string> h = RecordingFinished;
                if (h != null) h(_outputPath);
            }
            else
            {
                _lastError = string.IsNullOrEmpty(error) ? "未知错误" : error;
                Debug.LogError("[GameRecorder] 录制失败: " + _lastError);
                Action<string> h = RecordingFailed;
                if (h != null) h(_lastError);
            }
        }

        bool Fail(string error)
        {
            _lastError = error;
            _state = RecorderState.Idle;
            Debug.LogError("[GameRecorder] " + error);
            Action<string> h = RecordingFailed;
            if (h != null) h(error);
            return false;
        }

        // ------------------------------------------------------------------ 生命周期

        void OnApplicationPause(bool paused)
        {
            if (settings == null || !settings.pauseWhenAppPaused) return;
            if (paused && _state == RecorderState.Recording) { PauseRecording(); _pausedByApp = true; }
            else if (!paused && _pausedByApp) ResumeRecording();
        }

        void OnApplicationFocus(bool focus)
        {
            if (settings == null || !settings.pauseWhenAppPaused) return;
            if (Application.isMobilePlatform || Application.runInBackground) return;
            if (!focus && _state == RecorderState.Recording) { PauseRecording(); _pausedByApp = true; }
            else if (focus && _pausedByApp) ResumeRecording();
        }

        void OnApplicationQuit() { FinishBlocking(); }

        void OnDestroy()
        {
            FinishBlocking();
            if (s_instance == this) s_instance = null;
        }

        /// <summary>退出游戏或销毁组件时同步收尾，保证 MP4 文件完整可播放。</summary>
        void FinishBlocking()
        {
            if (_state == RecorderState.Idle) return;
            if (_webgl) { WebGLRecorderBridge.Stop(); _state = RecorderState.Idle; return; }
            if (_capturer != null) { _capturer.Dispose(); _capturer = null; }
            DetachAudioTap();
            if (_worker != null)
            {
                _worker.RequestStop();
                _worker.Join(15000);
                _worker = null;
            }
            _lastOutputPath = _outputPath;
            _state = RecorderState.Idle;
        }

        // ------------------------------------------------------------------ 音频

        void EnsureAudioTap()
        {
            if (_tap != null && _tap.isActiveAndEnabled)
            {
                AudioListener current = _tap.GetComponent<AudioListener>();
                if (current != null && current.enabled) return;
            }
            DetachAudioTap();
            AudioListener listener = FindActiveListener();
            if (listener == null) return; // 没有监听器时编码线程会自动补静音

            _tap = listener.GetComponent<GameRecorderAudioTap>();
            if (_tap == null) _tap = listener.gameObject.AddComponent<GameRecorderAudioTap>();
            _tap.hideFlags = HideFlags.DontSave;
            _tap.Ring = _audioRing;
            _tap.Active = _state == RecorderState.Recording;
        }

        void DetachAudioTap()
        {
            if (_tap != null)
            {
                _tap.Active = false;
                _tap.Ring = null;
                Destroy(_tap);
            }
            _tap = null;
        }

        static AudioListener FindActiveListener()
        {
#if UNITY_2023_1_OR_NEWER
            AudioListener[] all = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
#else
            AudioListener[] all = FindObjectsOfType<AudioListener>();
#endif
            for (int i = 0; i < all.Length; i++)
                if (all[i].isActiveAndEnabled) return all[i];
            return null;
        }

        // ------------------------------------------------------------------ 工具

        static string BuildOutputPath(GameRecorderSettings s, string requested, string ext)
        {
            if (!string.IsNullOrEmpty(requested))
            {
                string d = Path.GetDirectoryName(requested);
                if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d);
                return requested;
            }
            string dir = string.IsNullOrEmpty(s.outputDirectory)
                ? Path.Combine(Application.persistentDataPath, "Recordings")
                : s.outputDirectory;
            Directory.CreateDirectory(dir);
            string prefix = string.IsNullOrEmpty(s.fileNamePrefix) ? "Recording" : s.fileNamePrefix;
            string baseName = string.Format("{0}_{1:yyyyMMdd_HHmmss}", prefix, DateTime.Now);
            string path = Path.Combine(dir, baseName + ext);
            int n = 1;
            while (File.Exists(path)) path = Path.Combine(dir, baseName + "_" + (n++) + ext);
            return path;
        }

        static void TryDelete(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
