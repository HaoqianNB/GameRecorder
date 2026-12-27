using UnityEngine;
using GameRecorderKit;

/// <summary>
/// 演示用：屏幕左上角的录制按钮 + 实时统计，F9 开始/停止。
/// 正式项目里直接调用 GameRecorder API，用自己的 UI 即可。
/// 注意：IMGUI 会被录进视频，录制中只显示一个很小的按钮。
/// </summary>
public sealed class GameRecorderDemoUI : MonoBehaviour
{
    public GameRecorderSettings settings = new GameRecorderSettings();
    public KeyCode toggleKey = KeyCode.F9;
    public bool showStats = true;

    GameRecorder _recorder;
    string _message = "";

    void Start()
    {
        _recorder = GameRecorder.GetOrCreate();
        _recorder.settings = settings;
        _recorder.RecordingFinished += OnFinished;
        _recorder.RecordingFailed += OnFailed;
    }

    void OnDestroy()
    {
        if (_recorder == null) return;
        _recorder.RecordingFinished -= OnFinished;
        _recorder.RecordingFailed -= OnFailed;
    }

    void OnFinished(string path) { _message = "已保存: " + path; }
    void OnFailed(string error) { _message = "失败: " + error; }

    void Update()
    {
#if ENABLE_LEGACY_INPUT_MANAGER || !UNITY_2019_3_OR_NEWER
        if (Input.GetKeyDown(toggleKey)) Toggle();
#endif
    }

    void Toggle()
    {
        if (_recorder.IsRecording) _recorder.StopRecording();
        else if (!_recorder.IsBusy) _recorder.StartRecording();
    }

    void OnGUI()
    {
        float scale = Mathf.Max(1f, Screen.height / 720f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));

        if (_recorder.IsRecording)
        {
            if (GUI.Button(new Rect(10, 10, 90, 30), "■ 停止")) _recorder.StopRecording();
            return;
        }

        GUILayout.BeginArea(new Rect(10, 10, 420, 400), GUI.skin.box);
        if (_recorder.IsBusy) GUILayout.Label("正在写入文件…");
        else if (GUILayout.Button("● 开始录制 (" + toggleKey + ")", GUILayout.Height(36))) _recorder.StartRecording();

        if (showStats)
        {
            RecorderStats s = _recorder.GetStats();
            GUILayout.Label(string.Format("{0}x{1} @ {2}fps  {3:0.0} Mbps", s.Width, s.Height, s.FrameRate, s.VideoBitrate / 1e6));
            GUILayout.Label(string.Format("采集 {0}  编码 {1}  丢帧 {2}", s.CapturedFrames, s.EncodedFrames, s.DroppedFrames));
            GUILayout.Label("后端: " + s.Backend + "   模式: " + s.CaptureMode);
        }
        if (!string.IsNullOrEmpty(_message)) GUILayout.Label(_message);
        GUILayout.EndArea();
    }
}
