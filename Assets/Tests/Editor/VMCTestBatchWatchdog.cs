using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;

namespace VMC.Tests.EditorTools
{
    /// <summary>
    /// コマンドライン(-vmctest)でEditor実行したときの監視役。
    /// ランナー側のタイムアウトはコルーチンが1歩進んだときにしか判定されないため、
    /// 再生モードのフレーム自体が止まったり、WaitForEndOfFrame等のUnity側の待ちから戻らなかったりすると
    /// 永久に止まったままになる。そこでエディタの更新(再生モードとは別に回る)から定期的に状態をログへ出し、
    /// 進まなくなったら失敗としてEditorを終了させる(終了コード2)。
    /// 再生モードに入るとドメインリロードで登録が消えるので、InitializeOnLoadで毎回登録し直す。
    /// </summary>
    [InitializeOnLoad]
    public static class VMCTestBatchWatchdog
    {
        /// <summary>状態をログに出す間隔(秒)</summary>
        private const double HeartbeatSeconds = 30;
        /// <summary>再生中にフレームがこれ以上進まなければ固まったとみなす(秒)</summary>
        private const double FrameStallSeconds = 120;
        /// <summary>シナリオのコルーチンがこれ以上進まなければ止まったとみなす(秒)。ランナーの制限時間(既定180秒)より長くとる</summary>
        private const float ScenarioStallSeconds = 300;
        /// <summary>Editor起動からの上限(秒)。初回のLibrary再インポートも含むので長めにとる</summary>
        private const double TotalLimitSeconds = 2 * 60 * 60;

        private static int lastFrame = -1;
        private static double lastFrameProgressTime;
        private static double lastHeartbeatTime;
        private static bool exiting;

        public static bool IsCommandLineTest =>
            Environment.GetCommandLineArgs().Any(d => string.Equals(d, "-vmctest", StringComparison.OrdinalIgnoreCase));

        static VMCTestBatchWatchdog()
        {
            if (IsCommandLineTest == false) return;

            lastFrameProgressTime = EditorApplication.timeSinceStartup;
            EditorApplication.update -= Update;
            EditorApplication.update += Update;
        }

        private static void Update()
        {
            if (exiting) return;

            var now = EditorApplication.timeSinceStartup;
            var frame = Time.frameCount;
            var playing = EditorApplication.isPlaying;

            //再生中以外(インポート・コンパイル・再生モードへの切り替え中)は停止判定をしない
            if (playing == false || frame != lastFrame)
            {
                lastFrame = frame;
                lastFrameProgressTime = now;
            }

            var scenarioIdle = (playing && VMCTestRunner.IsRunning)
                ? Time.realtimeSinceStartup - VMCTestRunner.LastProgressRealtime
                : 0f;

            if (now - lastHeartbeatTime >= HeartbeatSeconds)
            {
                lastHeartbeatTime = now;
                var memoryMB = Profiler.GetTotalReservedMemoryLong() / (1024 * 1024);
                Debug.Log($"[VMCTest] 監視: 起動から{now:F0}秒 再生中={playing} フレーム={frame} " +
                          $"シナリオ無進行={scenarioIdle:F0}秒 メモリ={memoryMB}MB");
            }

            if (playing && now - lastFrameProgressTime > FrameStallSeconds)
            {
                Fail($"再生モードのフレームが{FrameStallSeconds:F0}秒以上進んでいません(フレーム={frame})。固まったとみなして終了します");
                return;
            }

            if (scenarioIdle > ScenarioStallSeconds)
            {
                Fail($"シナリオが{ScenarioStallSeconds:F0}秒以上進んでいません(フレームは{frame}まで進行)。" +
                     "WaitForEndOfFrame等のUnity側の待ちから戻っていない可能性があります。終了します");
                return;
            }

            if (now > TotalLimitSeconds)
            {
                Fail($"Editor起動から{TotalLimitSeconds / 60:F0}分を超えたため終了します");
            }
        }

        private static void Fail(string message)
        {
            exiting = true;
            Debug.LogError($"[VMCTest] 監視: {message}");
            EditorApplication.Exit(2);
        }
    }
}
