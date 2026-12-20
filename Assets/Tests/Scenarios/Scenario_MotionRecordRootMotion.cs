using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityMemoryMappedFile;

namespace VMC.Tests
{
    /// <summary>
    /// 記録中に体ごと移動・回転したとき、その移動・回転がモーションに残るか。
    ///
    ///   腰トラッカーを含むトラッカー一式を、記録中に前へ1m動かしながら90度回す
    ///     → 記録データ(HumanPoseのbodyPosition/bodyRotation)に移動・回転が入っているか
    ///     → VRMA / BVH に書き出して再生したとき、腰が同じだけ動いて回るか
    ///
    /// 腰トラッカーがあると VRIKRootController がモデルのルートを腰の真下・腰の向きに追従させる。
    /// MotionRecorder はモデルのルートを基準に HumanPose を取るため、ルートごと動いた分が
    /// 記録から抜け落ちていないかを確認する。
    /// </summary>
    public sealed class Scenario_MotionRecordRootMotion : VMCTestScenario
    {
        public override string Name => "MotionRecordRootMotion";

        public override string Description => "記録中の体の移動・回転がモーションに残るか";

        public override IReadOnlyList<string> Models => new[] { VMCTestModels.Vrm0 };

        //記録中に与える体の移動と回転(腰トラッカーの位置を中心に回す)
        private static readonly Vector3 MoveOffset = new Vector3(0f, 0f, 1.0f);
        private const float TurnDegrees = 90f;
        private const int MoveFrames = 90;  //一度に動かすとトラッキングの飛びに見えるので少しずつ動かす
        private const int HoldFrames = 30;

        //許容誤差(移動はリターゲットで腰の位置が多少ずれるので緩めに見る)
        private const float MoveToleranceMeters = 0.15f;
        private const float TurnToleranceDegrees = 10f;

        public override IEnumerator Run(VMCTestContext context, VMCTestResult result)
        {
            context.Log("1. VRM読み込みとキャリブレーション");
            context.ResetSettings();
            yield return context.LoadModel(context.Config.GetModelPath(context.ModelKey));

            var receiver = context.CreateReceiver(setting => setting.ApplyTracker = true);
            context.InjectTrackerRig(receiver, VMCTestTrackerRig.IPose);
            yield return context.WaitTrackingWarmup();
            yield return context.Calibrate(PipeCommands.CalibrateType.Ipose);
            context.InjectTrackerRig(receiver, VMCTestTrackerRig.IPose);
            yield return context.Step(20);

            var model = context.CurrentModel;
            var animator = model.GetComponent<Animator>();
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips);

            //--- 2. 記録しながら体ごと移動・回転する ---
            context.Log("2. 体を移動・回転させながら記録");
            Settings.Current.MotionRecord_Fps = 30;
            Settings.Current.MotionRecord_CountdownSeconds = 0;
            Settings.Current.MotionRecord_SaveMotion = true;

            var recorder = context.MotionRecorder;
            recorder.StartRecording();
            yield return context.Step(20);

            var liveStart = new VMCTestBodyPose(hips);
            var rootStart = new VMCTestBodyPose(model.transform);
            var frameStart = recorder.Test_RecordedFrameCount - 1;

            var pivot = VMCTestTrackerRig.IPose.First(d => d.Name == VMCTestTrackerRig.WaistTracker).Position;
            yield return VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                Vector3.zero, 0f, MoveOffset, TurnDegrees, MoveFrames, HoldFrames);

            var liveEnd = new VMCTestBodyPose(hips);
            var rootEnd = new VMCTestBodyPose(model.transform);
            var frameEnd = recorder.Test_RecordedFrameCount - 1;

            recorder.StopRecording();
            yield return context.Step(2);

            result.CheckThat("モーションの記録",
                recorder.Test_State == MotionRecorder.RecordState.Recorded && frameEnd > frameStart && frameStart >= 0,
                $"記録できていません(state={recorder.Test_State} start={frameStart} end={frameEnd})");
            if (recorder.Test_State != MotionRecorder.RecordState.Recorded) yield break;

            //--- 3. 実際のアバターが動いたか(前提の確認) ---
            context.Log("3. 記録中のアバターの動きを確認");
            var liveMove = liveStart.HorizontalDistanceTo(liveEnd);
            var liveTurn = liveStart.YawDeltaTo(liveEnd);
            var rootMove = rootStart.HorizontalDistanceTo(rootEnd);
            var rootTurn = rootStart.YawDeltaTo(rootEnd);
            Debug.Log($"[VMCTest] 記録中のアバター: 腰の水平移動 {liveMove:F3}m / 腰の回転 {liveTurn:F1}度 " +
                      $"(モデルのルート: 水平移動 {rootMove:F3}m / 回転 {rootTurn:F1}度)");

            //トラッカー空間はキャリブレーションでアバターの体格に合わせてスケールされるので、
            //トラッカーを1m動かしてもアバターが1m動くとは限らない(標準リグ+テスト用VRM0では約0.66m)。
            //ここでは後続の比較に意味があるだけ十分に動いたことだけを確認し、移動量そのものは実際の値を基準にする
            result.CheckThat("記録中にアバターが移動・回転したか(前提)",
                liveMove > MoveOffset.magnitude * 0.3f && Mathf.Abs(liveTurn - TurnDegrees) < TurnToleranceDegrees,
                $"トラッカーを動かしてもアバターが期待どおり動いていません(移動 {liveMove:F3}m / 回転 {liveTurn:F1}度)");

            //--- 4. 記録データそのもの ---
            context.Log("4. 記録データの移動・回転を確認");
            var (startBodyPosition, startBodyRotation) = recorder.Test_GetRecordedBodyPose(frameStart);
            var (endBodyPosition, endBodyRotation) = recorder.Test_GetRecordedBodyPose(frameEnd);
            var humanScale = animator.humanScale;
            var recordedStart = new VMCTestBodyPose(startBodyPosition * humanScale, startBodyRotation);
            var recordedEnd = new VMCTestBodyPose(endBodyPosition * humanScale, endBodyRotation);
            var recordedMove = recordedStart.HorizontalDistanceTo(recordedEnd);
            var recordedTurn = recordedStart.YawDeltaTo(recordedEnd);
            Debug.Log($"[VMCTest] 記録データ(bodyPosition/bodyRotation): 水平移動 {recordedMove:F3}m / 回転 {recordedTurn:F1}度 " +
                      $"(start pos={startBodyPosition} end pos={endBodyPosition} humanScale={humanScale:F3})");

            CheckBodyMotion(result, "記録データ", liveMove, liveTurn, recordedMove, recordedTurn);

            //--- 5. VRMA / BVH に書き出して再生 ---
            context.SetReceiverActive(receiver, false);
            yield return context.Step(2);

            var player = context.MotionPlayer;
            var formats = new[] { (format: 0, ext: "vrma", label: "VRMA"), (format: 1, ext: "bvh", label: "BVH") };
            foreach (var (format, ext, label) in formats)
            {
                context.Log($"5. {label}に書き出して再生");
                var path = context.OutputPath($"{Name}.{context.ModelKey}.{ext}");
                recorder.Test_SaveRecording(path, format, 0, recorder.Test_RecordedFrameCount - 1);
                yield return context.Step(2);

                var exists = File.Exists(path);
                result.CheckThat($"{label}の書き出し", exists, $"{label}が書き出されていません({path})");
                if (exists == false) continue;

                yield return context.Await(player.ApplyPoseByPathAsync(path, frameStart));
                yield return context.Step(5);
                var replayStart = new VMCTestBodyPose(hips);

                yield return context.Await(player.ApplyPoseByPathAsync(path, frameEnd));
                yield return context.Step(5);
                var replayEnd = new VMCTestBodyPose(hips);

                var replayMove = replayStart.HorizontalDistanceTo(replayEnd);
                var replayTurn = replayStart.YawDeltaTo(replayEnd);
                Debug.Log($"[VMCTest] {label}再生: 腰の水平移動 {replayMove:F3}m / 腰の回転 {replayTurn:F1}度");

                CheckBodyMotion(result, $"{label}再生", liveMove, liveTurn, replayMove, replayTurn);

                player.Stop();
                yield return context.Step(2);
            }
        }

        private static void CheckBodyMotion(VMCTestResult result, string label,
            float expectedMove, float expectedTurn, float actualMove, float actualTurn)
        {
            result.CheckThat($"{label}に移動が残るか",
                Mathf.Abs(actualMove - expectedMove) < MoveToleranceMeters,
                $"記録中は腰が{expectedMove:F3}m動いたのに、{label}では{actualMove:F3}mしか動いていません");
            result.CheckThat($"{label}に回転が残るか",
                Mathf.Abs(Mathf.DeltaAngle(actualTurn, expectedTurn)) < TurnToleranceDegrees,
                $"記録中は腰が{expectedTurn:F1}度回ったのに、{label}では{actualTurn:F1}度しか回っていません");
        }

    }
}
