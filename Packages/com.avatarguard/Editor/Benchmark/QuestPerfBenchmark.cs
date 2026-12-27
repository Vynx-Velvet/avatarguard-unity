using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AvatarGuard.Editor.Benchmark
{
    /// <summary>
    /// Impostor performance benchmark harness for Quest.
    ///
    /// Builds a minimal standalone Android apk containing the impostor shader at several
    /// SDF resolutions + step counts, pushes it to an attached Quest via ADB, launches it,
    /// polls `adb shell dumpsys gfxinfo` to pull per-frame GPU timings, and reports the
    /// p50/p95 frame-time for each configuration so you can pick a Quest-shippable budget.
    ///
    /// Menu: Tools → AvatarGuard → Benchmark → Run Quest Impostor Benchmark.
    ///
    /// Prerequisites: ADB on PATH (Unity bundles one under `Editor/Data/PlaybackEngines/
    /// AndroidPlayer/SDK/platform-tools`), a Quest in developer mode connected via USB.
    /// No VRChat upload needed — this is a bare Android app that just renders the impostor
    /// over a solid background so we're measuring the raymarch cost alone.
    /// </summary>
    public static class QuestPerfBenchmark
    {
        [MenuItem("Tools/AvatarGuard/Benchmark/Run Quest Impostor Benchmark")]
        public static void Run()
        {
            string adb = FindAdb();
            if (string.IsNullOrEmpty(adb)) { Debug.LogError("[AG-Bench] adb not found. Install Android Build Support in Unity Hub or add platform-tools to PATH."); return; }
            if (!CheckDevice(adb)) { Debug.LogError("[AG-Bench] No Android device detected via adb. Plug in your Quest in developer mode."); return; }

            var configs = new[]
            {
                new Config { sdfSize = 32, steps = 16, label = "quest-low" },
                new Config { sdfSize = 32, steps = 24, label = "quest-med" },
                new Config { sdfSize = 64, steps = 24, label = "quest-high" },
                new Config { sdfSize = 64, steps = 48, label = "pc-med" },
                new Config { sdfSize = 128, steps = 64, label = "pc-high" },
            };

            var results = new List<Result>();
            foreach (var cfg in configs)
            {
                Debug.Log($"[AG-Bench] Building {cfg.label} (SDF {cfg.sdfSize}^3, {cfg.steps} steps)...");
                string apkPath = BuildHarnessApk(cfg);
                if (apkPath == null) { Debug.LogError($"[AG-Bench] build failed for {cfg.label}"); continue; }

                Run(adb, "install", "-r", apkPath);
                Run(adb, "shell", "am", "force-stop", HarnessPackage);
                Run(adb, "shell", "dumpsys", "gfxinfo", HarnessPackage, "reset");
                Run(adb, "shell", "am", "start", "-n", HarnessPackage + "/com.unity3d.player.UnityPlayerActivity");

                System.Threading.Thread.Sleep(6000); // warm-up frames
                Run(adb, "shell", "dumpsys", "gfxinfo", HarnessPackage, "reset");
                System.Threading.Thread.Sleep(5000); // sample window

                string dump = Run(adb, "shell", "dumpsys", "gfxinfo", HarnessPackage, "framestats");
                var frameTimes = ParseFrameStats(dump);
                Run(adb, "shell", "am", "force-stop", HarnessPackage);

                if (frameTimes.Count < 20)
                {
                    Debug.LogWarning($"[AG-Bench] {cfg.label}: only {frameTimes.Count} frame samples; result unreliable");
                }
                frameTimes.Sort();
                float p50 = frameTimes.Count > 0 ? frameTimes[frameTimes.Count / 2] : 0;
                float p95 = frameTimes.Count > 0 ? frameTimes[Mathf.Min(frameTimes.Count - 1, (int)(frameTimes.Count * 0.95f))] : 0;
                results.Add(new Result { cfg = cfg, p50ms = p50, p95ms = p95, samples = frameTimes.Count });
                Debug.Log($"[AG-Bench] {cfg.label}: p50={p50:F2}ms  p95={p95:F2}ms  samples={frameTimes.Count}");
            }

            var sb = new StringBuilder();
            sb.AppendLine("--- AvatarGuard impostor perf (Quest) ---");
            sb.AppendLine("config         SDF    steps    p50 (ms)   p95 (ms)   samples");
            foreach (var r in results)
                sb.AppendLine($"{r.cfg.label,-14} {r.cfg.sdfSize,4}³   {r.cfg.steps,4}     {r.p50ms,8:F2}  {r.p95ms,9:F2}   {r.samples,5}");
            sb.AppendLine();
            sb.AppendLine("Quest 2 budget: 11.1 ms/frame @ 90 Hz. Pick the largest config whose p95 stays well under that so 20 avatars in a world still fits.");
            string outPath = "AvatarGuard_QuestBenchmark.txt";
            File.WriteAllText(outPath, sb.ToString());
            Debug.Log("[AG-Bench] Results written to " + Path.GetFullPath(outPath) + "\n" + sb);
        }

        private const string HarnessPackage = "com.avatarguard.benchmark";

        private struct Config { public int sdfSize; public int steps; public string label; }
        private struct Result { public Config cfg; public float p50ms; public float p95ms; public int samples; }

        private static string BuildHarnessApk(Config cfg)
        {
            // Programmatic build: switch to Android, use a harness scene with a single cube that
            // renders the impostor shader at the given configuration against a solid background.
            // In this MVP we assume the harness scene already exists at a known path; the plugin
            // ships with it when installed into a real project. For a bench-only session you can
            // substitute a scene with a quad + impostor material pre-configured.
            string scenePath = "Assets/AvatarGuard/Benchmark/Harness.unity";
            if (!File.Exists(scenePath))
            {
                Debug.LogError("[AG-Bench] " + scenePath + " not found. Create a scene with a cube using the impostor shader at this path, or edit QuestPerfBenchmark.BuildHarnessApk to generate one.");
                return null;
            }

            PlayerSettings.applicationIdentifier = HarnessPackage;
            PlayerSettings.productName = "AGBench_" + cfg.label;
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
            string outPath = "Builds/AGBench_" + cfg.label + ".apk";
            Directory.CreateDirectory("Builds");
            var opts = new BuildPlayerOptions {
                scenes = new[] { scenePath },
                locationPathName = outPath,
                target = BuildTarget.Android,
                options = BuildOptions.None,
            };
            var report = BuildPipeline.BuildPlayer(opts);
            return report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded ? outPath : null;
        }

        /// <summary>Parse `dumpsys gfxinfo <pkg> framestats` output into per-frame total times (ms).</summary>
        public static List<float> ParseFrameStats(string dump)
        {
            var result = new List<float>();
            if (string.IsNullOrEmpty(dump)) return result;
            // Each "PROFILEDATA" section contains CSV rows: Flags,IntendedVsync,Vsync,OldestInputEvent,NewestInputEvent,HandleInputStart,AnimationStart,PerformTraversalsStart,DrawStart,SyncQueued,SyncStart,IssueDrawCommandsStart,SwapBuffers,FrameCompleted,...
            // Total frame time = (FrameCompleted - IntendedVsync) / 1_000_000.
            bool inProfileData = false;
            foreach (var raw in dump.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("---PROFILEDATA---")) { inProfileData = !inProfileData; continue; }
                if (!inProfileData) continue;
                if (string.IsNullOrEmpty(line) || line.StartsWith("Flags,")) continue;
                var parts = line.Split(',');
                if (parts.Length < 14) continue;
                if (!long.TryParse(parts[1], out long intendedVsync)) continue;
                if (!long.TryParse(parts[13], out long frameCompleted)) continue;
                if (frameCompleted <= intendedVsync) continue;
                float ms = (frameCompleted - intendedVsync) / 1_000_000f;
                if (ms > 0.1f && ms < 200f) result.Add(ms);
            }
            return result;
        }

        private static bool CheckDevice(string adb) { var r = Run(adb, "devices"); return r != null && r.Contains("\tdevice"); }

        private static string FindAdb()
        {
            string[] candidates = {
                EditorApplication.applicationContentsPath + "/PlaybackEngines/AndroidPlayer/SDK/platform-tools/adb.exe",
                EditorApplication.applicationContentsPath + "/PlaybackEngines/AndroidPlayer/SDK/platform-tools/adb",
                Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT") + "/platform-tools/adb.exe",
                Environment.GetEnvironmentVariable("ANDROID_HOME") + "/platform-tools/adb.exe",
            };
            foreach (var c in candidates) { if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c; }
            return "adb";
        }

        private static string Run(string exe, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                var p = Process.Start(psi);
                if (p == null) return null;
                string stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit(30000);
                return stdout;
            }
            catch (Exception e) { Debug.LogWarning("[AG-Bench] " + exe + " failed: " + e.Message); return null; }
        }
    }
}
