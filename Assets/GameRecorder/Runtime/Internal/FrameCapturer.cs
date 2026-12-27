using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
#if !UNITY_2018_2_OR_NEWER
using UnityEngine.Experimental.Rendering;
#endif

namespace GameRecorderKit.Internal
{
    /// <summary>
    /// 主线程上的采集管线（每帧在 WaitForEndOfFrame 之后调用）：
    ///   1. 取到最终画面（ScreenCapture / 相机 CommandBuffer / 2018 下 ReadPixels）
    ///   2. GPU 上逐级缩放到输出分辨率
    ///   3. GPU 上做 RGB → YUV420(BT.709) 转换并打包成紧密排列的 NV12/I420
    ///      回读数据量是 RGBA 的 37.5%，CPU 端不需要做任何颜色转换
    ///   4. AsyncGPUReadback 异步回读，不阻塞渲染；不支持时退化为同步 ReadPixels
    /// </summary>
    internal sealed class FrameCapturer
    {
        struct PendingReadback
        {
            public AsyncGPUReadbackRequest Request;
            public long PtsUs;
        }

        static readonly int s_OutSize = Shader.PropertyToID("_OutSize");
        static readonly int s_FlipY = Shader.PropertyToID("_FlipY");
        static readonly int s_Layout = Shader.PropertyToID("_Layout");
        static readonly int s_ToGamma = Shader.PropertyToID("_ToGamma");

        readonly int _outW, _outH, _packedW, _packedH;
        readonly int _layout;
        readonly bool _invert, _toGamma, _useAsync;
        readonly int _maxPending;
        readonly List<PendingReadback> _pending = new List<PendingReadback>(8);

        Material _packMat;
        RenderTexture _captureRT, _scaledRT, _packedRT;
        Texture2D _screenTex, _syncTex;
        RecorderCaptureSource _source;
        Camera _camera;
        CommandBuffer _cmd;
        bool _prevForceIntoRT;
        string _mode;

        public int PendingCount { get { return _pending.Count; } }
        public string ModeDescription { get { return _mode; } }

        public static bool IsScriptableRenderPipelineActive()
        {
#if UNITY_2019_3_OR_NEWER
            return GraphicsSettings.currentRenderPipeline != null;
#else
            return GraphicsSettings.renderPipelineAsset != null;
#endif
        }

        public static FrameCapturer Create(ResolvedConfig cfg, GameRecorderSettings s, Camera camera, int layout, out string error)
        {
            Shader shader = Resources.Load<Shader>("GameRecorder/YuvPack");
            if (shader == null) { error = "找不到着色器 Resources/GameRecorder/YuvPack.shader"; return null; }
            if (!shader.isSupported) { error = "YuvPack 着色器不被当前图形 API 支持"; return null; }
            error = null;
            return new FrameCapturer(cfg, s, camera, layout, shader);
        }

        FrameCapturer(ResolvedConfig cfg, GameRecorderSettings s, Camera camera, int layout, Shader shader)
        {
            _outW = cfg.Width;
            _outH = cfg.Height;
            _packedW = _outW / 4;
            _packedH = _outH * 3 / 2;
            _layout = layout;
            _invert = s.invertVertical;
            _maxPending = Mathf.Max(1, s.maxPendingReadbacks);
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            _toGamma = s.colorMode == RecorderColorMode.ConvertLinearToGamma || (s.colorMode == RecorderColorMode.Auto && linear);
            _useAsync = SystemInfo.supportsAsyncGPUReadback;

            _packMat = new Material(shader);
            _packMat.hideFlags = HideFlags.HideAndDontSave;

            _scaledRT = NewRT(_outW, _outH, RenderTextureReadWrite.sRGB, FilterMode.Bilinear, "GameRecorder.Scaled");
            // 打包结果是原始字节，必须用 Linear 避免写入时被做 sRGB 编码
            _packedRT = NewRT(_packedW, _packedH, RenderTextureReadWrite.Linear, FilterMode.Point, "GameRecorder.Packed");
            if (!_useAsync)
            {
                _syncTex = new Texture2D(_packedW, _packedH, TextureFormat.RGBA32, false, true);
                _syncTex.hideFlags = HideFlags.HideAndDontSave;
            }

            _source = s.captureSource;
            if (_source == RecorderCaptureSource.Camera)
            {
                if (camera == null || IsScriptableRenderPipelineActive())
                {
                    Debug.LogWarning("[GameRecorder] Camera 采集模式只支持内置渲染管线且需要有效相机，已切换为 Screen 模式");
                    _source = RecorderCaptureSource.Screen;
                }
                else
                {
                    _camera = camera;
                    // 强制相机渲染到中间 RT，保证各图形 API 下方向一致
                    _prevForceIntoRT = camera.forceIntoRenderTexture;
                    camera.forceIntoRenderTexture = true;
                    _cmd = new CommandBuffer();
                    _cmd.name = "GameRecorder.Grab";
                    RebuildCameraGrab();
                    camera.AddCommandBuffer(CameraEvent.AfterEverything, _cmd);
                }
            }

            string src;
            if (_source == RecorderCaptureSource.Camera) src = "Camera";
            else
            {
#if UNITY_2019_1_OR_NEWER
                src = "Screen";
#else
                src = "Screen(ReadPixels)";
#endif
            }
            _mode = string.Format("{0} / {1} / {2}", src, _useAsync ? "AsyncReadback" : "SyncReadback", _layout == 0 ? "NV12" : "I420");
        }

        /// <summary>采集一帧并提交 GPU 处理。返回 false 表示本帧未采集（在途回读已满或源不可用）。</summary>
        public bool Capture(long ptsUs, EncoderWorker worker)
        {
            if (_useAsync && _pending.Count >= _maxPending) return false;

            Texture src;
            bool srcFlipped;
            if (!AcquireSource(out src, out srcFlipped)) return false;

            RenderTexture prevActive = RenderTexture.active;
            if (!_packedRT.IsCreated()) _packedRT.Create();

            Texture packSrc = Downscale(src);
            bool flip = !srcFlipped;
            if (_invert) flip = !flip;

            _packMat.SetVector(s_OutSize, new Vector4(_outW, _outH, 0f, 0f));
            _packMat.SetFloat(s_FlipY, flip ? 1f : 0f);
            _packMat.SetFloat(s_Layout, _layout);
            _packMat.SetFloat(s_ToGamma, _toGamma ? 1f : 0f);
            Graphics.Blit(packSrc, _packedRT, _packMat);

            bool ok = true;
            if (_useAsync)
            {
                PendingReadback p;
                p.Request = AsyncGPUReadback.Request(_packedRT, 0, TextureFormat.RGBA32);
                p.PtsUs = ptsUs;
                _pending.Add(p);
            }
            else
            {
                byte[] buf = worker.TryRentBuffer();
                if (buf == null) ok = false;
                else
                {
                    RenderTexture.active = _packedRT;
                    _syncTex.ReadPixels(new Rect(0, 0, _packedW, _packedH), 0, 0, false);
                    CopySyncData(buf);
                    worker.SubmitVideo(buf, ptsUs);
                }
            }
            RenderTexture.active = prevActive;
            return ok;
        }

        /// <summary>按提交顺序处理已完成的回读，拷贝到编码缓冲并入队。</summary>
        public void Poll(EncoderWorker worker, ref int submitted, ref int dropped)
        {
            while (_pending.Count > 0)
            {
                PendingReadback p = _pending[0];
                if (!p.Request.done) break;
                _pending.RemoveAt(0);
                if (p.Request.hasError) { dropped++; continue; }

                byte[] buf = worker.TryRentBuffer();
                if (buf == null) { dropped++; continue; } // 编码器跟不上，丢帧保游戏帧率

                NativeArray<byte> data = p.Request.GetData<byte>();
                if (data.Length != buf.Length) { worker.ReturnBuffer(buf); dropped++; continue; }
                data.CopyTo(buf);
                worker.SubmitVideo(buf, p.PtsUs);
                submitted++;
            }
        }

        bool AcquireSource(out Texture src, out bool srcFlipped)
        {
            src = null;
            srcFlipped = false;

            if (_source == RecorderCaptureSource.Camera)
            {
                if (_camera == null)
                {
                    Debug.LogWarning("[GameRecorder] 采集相机已被销毁，切换为 Screen 模式");
                    _cmd = null;
                    _source = RecorderCaptureSource.Screen;
                }
                else
                {
                    if (_captureRT == null || _captureRT.width != _camera.pixelWidth || _captureRT.height != _camera.pixelHeight)
                    {
                        RebuildCameraGrab(); // 尺寸变化，本帧内容无效，下一帧开始采集
                        return false;
                    }
                    src = _captureRT;
                    return true;
                }
            }

            int sw = Screen.width, sh = Screen.height;
            if (sw <= 0 || sh <= 0) return false;
#if UNITY_2019_1_OR_NEWER
            EnsureRT(ref _captureRT, sw, sh, RenderTextureReadWrite.sRGB, FilterMode.Bilinear, "GameRecorder.Capture");
            ScreenCapture.CaptureScreenshotIntoRenderTexture(_captureRT);
            src = _captureRT;
            // 在 D3D/Metal/Vulkan 等纹理原点在左上的 API 上，截屏结果是上下颠倒的
            srcFlipped = SystemInfo.graphicsUVStartsAtTop;
#else
            if (_screenTex == null || _screenTex.width != sw || _screenTex.height != sh)
            {
                DestroyObj(_screenTex);
                _screenTex = new Texture2D(sw, sh, TextureFormat.RGBA32, false, false);
                _screenTex.hideFlags = HideFlags.HideAndDontSave;
                _screenTex.filterMode = FilterMode.Bilinear;
                _screenTex.wrapMode = TextureWrapMode.Clamp;
            }
            RenderTexture.active = null;
            _screenTex.ReadPixels(new Rect(0, 0, sw, sh), 0, 0, false);
            _screenTex.Apply(false);
            src = _screenTex;
#endif
            return true;
        }

        /// <summary>逐级减半缩放（每级 ≤ 2 倍），避免大比例缩小时的锯齿和闪烁。</summary>
        Texture Downscale(Texture src)
        {
            if (src.width == _outW && src.height == _outH) return src;
            if (!_scaledRT.IsCreated()) _scaledRT.Create();

            Texture cur = src;
            RenderTexture tmp = null;
            int w = src.width, h = src.height;
            while (w > _outW * 2 || h > _outH * 2)
            {
                w = Mathf.Max(w / 2, _outW);
                h = Mathf.Max(h / 2, _outH);
                RenderTexture next = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                next.filterMode = FilterMode.Bilinear;
                Graphics.Blit(cur, next);
                if (tmp != null) RenderTexture.ReleaseTemporary(tmp);
                tmp = next;
                cur = next;
            }
            Graphics.Blit(cur, _scaledRT);
            if (tmp != null) RenderTexture.ReleaseTemporary(tmp);
            return _scaledRT;
        }

        void RebuildCameraGrab()
        {
            if (_camera == null || _cmd == null) return;
            int w = Mathf.Max(16, _camera.pixelWidth), h = Mathf.Max(16, _camera.pixelHeight);
            EnsureRT(ref _captureRT, w, h, RenderTextureReadWrite.sRGB, FilterMode.Bilinear, "GameRecorder.CameraGrab");
            _cmd.Clear();
            _cmd.Blit(BuiltinRenderTextureType.CurrentActive, _captureRT);
        }

        void CopySyncData(byte[] dst)
        {
#if UNITY_2019_1_OR_NEWER
            NativeArray<byte> raw = _syncTex.GetRawTextureData<byte>();
            NativeArray<byte>.Copy(raw, dst, Math.Min(raw.Length, dst.Length));
#else
            byte[] raw = _syncTex.GetRawTextureData();
            Buffer.BlockCopy(raw, 0, dst, 0, Math.Min(raw.Length, dst.Length));
#endif
        }

        public void Dispose()
        {
            _pending.Clear();
            if (_cmd != null)
            {
                if (_camera != null)
                {
                    _camera.RemoveCommandBuffer(CameraEvent.AfterEverything, _cmd);
                    _camera.forceIntoRenderTexture = _prevForceIntoRT;
                }
                _cmd.Release();
                _cmd = null;
            }
            ReleaseRT(ref _captureRT);
            ReleaseRT(ref _scaledRT);
            ReleaseRT(ref _packedRT);
            DestroyObj(_screenTex); _screenTex = null;
            DestroyObj(_syncTex); _syncTex = null;
            DestroyObj(_packMat); _packMat = null;
        }

        static RenderTexture NewRT(int w, int h, RenderTextureReadWrite rw, FilterMode filter, string name)
        {
            RenderTexture rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, rw);
            rt.name = name;
            rt.hideFlags = HideFlags.HideAndDontSave;
            rt.filterMode = filter;
            rt.wrapMode = TextureWrapMode.Clamp;
            rt.useMipMap = false;
            rt.Create();
            return rt;
        }

        static void EnsureRT(ref RenderTexture rt, int w, int h, RenderTextureReadWrite rw, FilterMode filter, string name)
        {
            if (rt != null && rt.width == w && rt.height == h)
            {
                if (!rt.IsCreated()) rt.Create();
                return;
            }
            ReleaseRT(ref rt);
            rt = NewRT(w, h, rw, filter, name);
        }

        static void ReleaseRT(ref RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            DestroyObj(rt);
            rt = null;
        }

        static void DestroyObj(UnityEngine.Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(o);
            else UnityEngine.Object.DestroyImmediate(o);
        }
    }
}
