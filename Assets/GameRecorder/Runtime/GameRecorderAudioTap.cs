using UnityEngine;
using GameRecorderKit.Internal;

namespace GameRecorderKit
{
    /// <summary>
    /// 挂在 AudioListener 所在物体上，抓取游戏最终混音。
    /// 由 GameRecorder 自动添加和移除，不需要手动使用。
    /// </summary>
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    public sealed class GameRecorderAudioTap : MonoBehaviour
    {
        internal volatile AudioRingBuffer Ring;
        internal volatile bool Active;

        // 在音频线程调用，只读取数据，不修改，不影响玩家听到的声音
        void OnAudioFilterRead(float[] data, int channels)
        {
            AudioRingBuffer ring = Ring;
            if (Active && ring != null) ring.WriteFromAudioThread(data, channels);
        }
    }
}
