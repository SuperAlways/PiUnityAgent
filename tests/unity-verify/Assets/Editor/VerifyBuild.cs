using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace PiUnityAgent.Verify.EditorTools
{
    /// <summary>验收工程构建脚本：生成场景并分别产出 Mono / IL2CPP 的 Windows 64 位 Player。</summary>
    public static class VerifyBuild
    {
        private const string ScenePath = "Assets/Scenes/Verify.unity";

        public static void BuildMono()
        {
            Build("mono", ScriptingImplementation.Mono2x);
        }

        public static void BuildIl2cpp()
        {
            Build("il2cpp", ScriptingImplementation.IL2CPP);
        }

        private static void EnsureScene()
        {
            Directory.CreateDirectory("Assets/Scenes");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var runner = new GameObject("VerifyRunner");
            runner.AddComponent<VerifyRunner>();
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        }

        private static void Build(string name, ScriptingImplementation backend)
        {
            try
            {
                EnsureScene();

                PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, backend);
                PlayerSettings.SetApiCompatibilityLevel(NamedBuildTarget.Standalone, ApiCompatibilityLevel.NET_Standard);
                if (backend == ScriptingImplementation.IL2CPP)
                {
                    PlayerSettings.SetIl2CppCompilerConfiguration(NamedBuildTarget.Standalone, Il2CppCompilerConfiguration.Release);
#if UNITY_2022_1_OR_NEWER
                    PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.Standalone, Il2CppCodeGeneration.OptimizeSize);
#else
                    EditorUserBuildSettings.il2CppCodeGeneration = UnityEditor.Build.Il2CppCodeGeneration.OptimizeSpeed;
#endif
                }

                var projectRoot = Path.GetDirectoryName(Application.dataPath);
                var outputDir = Path.Combine(projectRoot, "Builds", name);
                Directory.CreateDirectory(outputDir);
                var exe = Path.Combine(outputDir, "Verify.exe");

                var options = new BuildPlayerOptions
                {
                    scenes = new[] { ScenePath },
                    locationPathName = exe,
                    target = BuildTarget.StandaloneWindows64,
                    options = BuildOptions.None,
                };
                var report = BuildPipeline.BuildPlayer(options);
                Debug.Log("VERIFY_BUILD|" + name + "|" + report.summary.result +
                          "|errors=" + report.summary.totalErrors +
                          "|warnings=" + report.summary.totalWarnings +
                          "|out=" + exe);
                EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
            }
            catch (Exception ex)
            {
                Debug.Log("VERIFY_BUILD_EXCEPTION|" + name + "|" + ex);
                EditorApplication.Exit(2);
            }
        }
    }
}
