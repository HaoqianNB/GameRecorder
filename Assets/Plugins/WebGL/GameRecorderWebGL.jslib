// GameRecorder - WebGL backend: records the Unity canvas with canvas.captureStream + MediaRecorder.
// No GPU readback, so the game itself pays almost nothing. The file is downloaded when recording stops.
var GameRecorderWebGLLib = {
  $GRWeb: { recorder: null, stream: null, chunks: [], fileName: 'Recording', state: 0 },

  $GRWebCanvas: function () {
    if (typeof Module !== 'undefined' && Module['canvas']) return Module['canvas'];
    return document.querySelector('#unity-canvas') || document.querySelector('canvas');
  },

  GameRecWeb_IsSupported: function () {
    try {
      if (typeof MediaRecorder === 'undefined') return 0;
      var c = GRWebCanvas();
      return (c && typeof c.captureStream === 'function') ? 1 : 0;
    } catch (e) { return 0; }
  },

  GameRecWeb_Start: function (fps, videoBitrate, fileNamePtr) {
    try {
      if (GRWeb.state !== 0) return 0;
      var canvas = GRWebCanvas();
      if (!canvas || typeof canvas.captureStream !== 'function') return 0;
      var stream = canvas.captureStream(fps);
      var candidates = ['video/mp4;codecs=avc1.640028', 'video/mp4;codecs=avc1', 'video/mp4',
                        'video/webm;codecs=vp9', 'video/webm;codecs=vp8', 'video/webm'];
      var mime = '';
      for (var i = 0; i < candidates.length; i++) {
        if (MediaRecorder.isTypeSupported(candidates[i])) { mime = candidates[i]; break; }
      }
      var opts = { videoBitsPerSecond: videoBitrate };
      if (mime) opts.mimeType = mime;
      var rec = new MediaRecorder(stream, opts);
      GRWeb.chunks = [];
      GRWeb.fileName = UTF8ToString(fileNamePtr) || 'Recording';
      rec.ondataavailable = function (e) { if (e.data && e.data.size > 0) GRWeb.chunks.push(e.data); };
      rec.onstop = function () {
        var type = rec.mimeType || mime || 'video/webm';
        var ext = type.indexOf('mp4') >= 0 ? 'mp4' : 'webm';
        var blob = new Blob(GRWeb.chunks, { type: type.split(';')[0] });
        GRWeb.chunks = [];
        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.style.display = 'none';
        a.href = url;
        a.download = GRWeb.fileName + '.' + ext;
        document.body.appendChild(a);
        a.click();
        setTimeout(function () { document.body.removeChild(a); URL.revokeObjectURL(url); }, 4000);
        stream.getTracks().forEach(function (t) { t.stop(); });
        GRWeb.recorder = null; GRWeb.stream = null; GRWeb.state = 0;
      };
      rec.onerror = function (e) { console.error('[GameRecorder] MediaRecorder error', e); };
      rec.start(1000);
      GRWeb.recorder = rec; GRWeb.stream = stream; GRWeb.state = 1;
      return 1;
    } catch (e) {
      console.error('[GameRecorder] ' + e);
      GRWeb.state = 0;
      return 0;
    }
  },

  GameRecWeb_Pause: function () {
    if (GRWeb.recorder && GRWeb.state === 1) { GRWeb.recorder.pause(); GRWeb.state = 2; }
  },

  GameRecWeb_Resume: function () {
    if (GRWeb.recorder && GRWeb.state === 2) { GRWeb.recorder.resume(); GRWeb.state = 1; }
  },

  GameRecWeb_Stop: function () {
    if (GRWeb.recorder && (GRWeb.state === 1 || GRWeb.state === 2)) { GRWeb.state = 3; GRWeb.recorder.stop(); }
  },

  GameRecWeb_GetState: function () { return GRWeb.state; }
};
autoAddDeps(GameRecorderWebGLLib, '$GRWeb');
autoAddDeps(GameRecorderWebGLLib, '$GRWebCanvas');
mergeInto(LibraryManager.library, GameRecorderWebGLLib);
