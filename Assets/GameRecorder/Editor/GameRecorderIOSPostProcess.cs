#if UNITY_IOS || UNITY_TVOS
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;

namespace GameRecorderKit.Editor
{
    /// <summary>确保 Xcode 工程链接 AVFoundation / CoreMedia / CoreVideo。</summary>
    public static class GameRecorderIOSPostProcess
    {
        [PostProcessBuild(100)]
        public static void OnPostprocessBuild(BuildTarget target, string path)
        {
            if (target != BuildTarget.iOS && target != BuildTarget.tvOS) return;
            string projPath = PBXProject.GetPBXProjectPath(path);
            PBXProject proj = new PBXProject();
            proj.ReadFromFile(projPath);
#if UNITY_2019_3_OR_NEWER
            string targetGuid = proj.GetUnityFrameworkTargetGuid();
#else
            string targetGuid = proj.TargetGuidByName(PBXProject.GetUnityTargetName());
#endif
            proj.AddFrameworkToProject(targetGuid, "AVFoundation.framework", false);
            proj.AddFrameworkToProject(targetGuid, "CoreMedia.framework", false);
            proj.AddFrameworkToProject(targetGuid, "CoreVideo.framework", false);
            proj.WriteToFile(projPath);
        }
    }
}
#endif
