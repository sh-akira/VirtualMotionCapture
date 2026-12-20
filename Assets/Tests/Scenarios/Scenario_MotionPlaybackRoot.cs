using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityMemoryMappedFile;

namespace VMC.Tests
{
    /// <summary>
    /// モーション再生中のルート(体の位置・向き)の扱い。腰トラッカーでトラッキングしたまま再生する。
    ///
    ///   絶対座標(既定。ApplyRootPosition/Rotation オン、その場で再生オフ)
    ///     → トラッカーで体を移動・回転させた後に再生しても、記録したときの場所・向きに置かれる
    ///     → 再生中に腰トラッカーを動かしても、アバターは動かず回らない
    ///        (以前は VRIKRootController が動かしたルートを基準に再生していたため、腰トラッカーにつられて回っていた)
    ///   その場で再生(PlayInPlace オン)
    ///     → モーションがどこで記録されたものでも、再生開始時のモーションの腰が
    ///        その時点のアバターの腰の場所・向きに重なる(原点から離れたモーションでも腰が飛ばない)
    ///     → 再生中に腰トラッカーを動かしても、基準は再生開始時のまま動かない
    ///   ルートを適用しない(ApplyRootPosition/Rotation オフ)
    ///     → VRIK(トラッカー)の値をそのまま使うので、腰トラッカーを動かすとアバターがついてくる
    ///
    /// 原点付近で記録したモーションと、原点から離れ違う向きで記録したモーションのそれぞれを、
    /// VRMA と BVH の両方で確認する(ここまではポーズ適用 ApplyPoseByPath で1フレームを表示し続ける)。
    ///
    /// さらに体ごと移動・回転するモーションを通常の連続再生(Play)で再生し、
    ///   → 一覧に登録しただけの未読み込みのファイルでも、その場で再生が再生開始時の場所から始まるか
    ///   → 連続再生中に腰トラッカーを動かしても、動かさなかったときと同じ姿勢になるか(絶対座標/その場で再生)
    /// を確認する。
    ///
    /// 最後に、
    ///   → 停止せずに別のモーション・ポーズへ切り替えても、その場で再生が今の場所から始まるか
    ///   → 読み込み中に停止・一時停止・同じファイルのポーズ呼び出しをしたときに正しく扱われるか
    ///   → 開始時の腰が傾いていても、その場で再生の向きが合うか(基準姿勢の計算)
    /// を確認する。
    /// </summary>
    public sealed class Scenario_MotionPlaybackRoot : VMCTestScenario
    {
        public override string Name => "MotionPlaybackRoot";

        public override string Description => "再生中のルートの扱い(絶対座標/その場で再生/ルート非適用)";

        public override IReadOnlyList<string> Models => new[] { VMCTestModels.Vrm0 };

        //2つ目のモーションを記録する場所(原点から離れ、違う方向を向く)
        private static readonly Vector3 FarMove = new Vector3(-1.2f, 0f, -0.8f);
        private const float FarTurn = -60f;
        //再生前にトラッカーで体を動かしておく量(どちらの記録位置からも十分離す)
        private static readonly Vector3 BodyMove = new Vector3(0f, 0f, 1.0f);
        private const float BodyTurn = 90f;
        //再生中にさらに動かす量
        private static readonly Vector3 ExtraMove = new Vector3(0.5f, 0f, 0.5f);
        private const float ExtraTurn = 45f;

        //置かれる場所の許容誤差(リターゲットで腰の位置が多少ずれるので緩めに見る)
        private const float PlaceToleranceMeters = 0.15f;
        private const float PlaceToleranceDegrees = 10f;
        //再生中に動いてはいけない量の許容誤差
        private const float StillToleranceMeters = 0.03f;
        private const float StillToleranceDegrees = 2f;
        //連続再生で比べるフレーム数(移動しながら記録したモーションの途中まで)
        private const int ContinuousFrames = 120;
        //初回再生の開始位置の許容誤差(重ねた後に2フレーム分だけモーションが進む分を見込む)
        private const float FirstFrameToleranceMeters = 0.04f;
        private const float FirstFrameToleranceDegrees = 4f;
        //読み込み完了直後の再生位置の上限(秒)。読み込み中は時間を止めるので先頭から数フレーム以内のはず。
        //時間が進んでしまうと読み込み待ちの分(VRMAで約12フレーム=0.2秒)先から始まる
        private const float FirstFrameMaxTime = 3f / 60f;

        private ExternalReceiverForVMC receiver;
        private Vector3 pivot;

        public override IEnumerator Run(VMCTestContext context, VMCTestResult result)
        {
            context.Log("1. VRM読み込みとキャリブレーション");
            context.ResetSettings();
            yield return context.LoadModel(context.Config.GetModelPath(context.ModelKey));

            receiver = context.CreateReceiver(setting => setting.ApplyTracker = true);
            context.InjectTrackerRig(receiver, VMCTestTrackerRig.IPose);
            yield return context.WaitTrackingWarmup();
            yield return context.Calibrate(PipeCommands.CalibrateType.Ipose);
            context.InjectTrackerRig(receiver, VMCTestTrackerRig.IPose);
            yield return context.Step(20);

            var model = context.CurrentModel;
            var hips = model.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
            pivot = VMCTestTrackerRig.IPose.First(d => d.Name == VMCTestTrackerRig.WaistTracker).Position;

            Settings.Current.MotionRecord_Fps = 30;
            Settings.Current.MotionRecord_CountdownSeconds = 0;
            Settings.Current.MotionRecord_SaveMotion = true;

            //--- 2. 立ったままのモーションを2か所で記録し、VRMA/BVHに書き出す ---
            //  原点付近: VMCで普通に記録したモーション
            //  離れた場所: 原点から離れ、違う方向を向いた位置で記録したモーション(他のソフトで作ったBVHなどを想定)。
            //              その場で再生でモーションの腰の位置・向きを差し引いていないと、ここで腰が飛ぶ
            var motions = new List<RecordedMotion>();
            context.Log("2. 原点付近で静止したモーションを記録");
            yield return RecordMotion(context, result, hips, "origin", "原点", motions);

            context.Log("2. 離れた場所で静止したモーションを記録");
            yield return VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                Vector3.zero, 0f, FarMove, FarTurn);
            yield return RecordMotion(context, result, hips, "far", "離れた場所", motions);
            if (motions.Count == 0) yield break;

            //--- 3. トラッカーで体を再生位置へ動かす(どちらの記録位置とも離す) ---
            //この移動中も記録して「体ごと移動・回転するモーション」とし、後の連続再生の確認に使う
            context.Log("3. トラッカーで体を再生位置へ移動・回転(移動しながら記録)");
            var movingMotions = new List<RecordedMotion>();
            yield return RecordMotion(context, result, hips, "moving", "移動中", movingMotions,
                VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                    FarMove, FarTurn, BodyMove, BodyTurn, moveFrames: 150));
            var movedHips = new VMCTestBodyPose(hips);
            foreach (var place in motions.GroupBy(d => d.PlaceLabel).Select(d => d.First()))
            {
                var movedDistance = place.RecordedHips.HorizontalDistanceTo(movedHips);
                var movedTurn = place.RecordedHips.YawDeltaTo(movedHips);
                Debug.Log($"[VMCTest] 再生前の体: {place.PlaceLabel}の記録時 {place.RecordedHips} → 再生位置 {movedHips} (水平移動 {movedDistance:F3}m / 回転 {movedTurn:F1}度)");
                //記録位置との区別がつくだけ離れていないと、後の「どこに置かれたか」の判定に意味がない
                result.CheckThat($"再生前に体が{place.PlaceLabel}の記録位置から離れたか(前提)",
                    movedDistance > PlaceToleranceMeters * 2f && Mathf.Abs(movedTurn) > PlaceToleranceDegrees * 2f,
                    $"アバターが記録位置から十分に離れていません(移動 {movedDistance:F3}m / 回転 {movedTurn:F1}度)");
            }

            var player = context.MotionPlayer;
            foreach (var motion in motions)
            {
                var path = motion.Path;
                var label = motion.Label;
                var recordedHips = motion.RecordedHips;

                //--- 4. 絶対座標(既定) ---
                context.Log($"4. {label}: 絶対座標で再生");
                ApplyPlaybackSetting(player, applyRoot: true, playInPlace: false);
                yield return ApplyPose(context, player, path);
                var absoluteStart = new VMCTestBodyPose(hips);
                yield return MoveExtra(context);
                var absoluteEnd = new VMCTestBodyPose(hips);
                Debug.Log($"[VMCTest] {label} 絶対座標: 記録時 {recordedHips} / 再生開始 {absoluteStart} / トラッカー移動後 {absoluteEnd}");

                CheckPlaced(result, $"{label} 絶対座標: 記録した場所に置かれるか", recordedHips, absoluteStart, "記録時");
                CheckStill(result, $"{label} 絶対座標: 再生中に腰トラッカーを動かしても動かないか", absoluteStart, absoluteEnd);

                yield return StopAndReturn(context, player);

                //--- 5. その場で再生 ---
                context.Log($"5. {label}: その場で再生");
                ApplyPlaybackSetting(player, applyRoot: true, playInPlace: true);
                var beforeInPlace = new VMCTestBodyPose(hips);
                yield return ApplyPose(context, player, path);
                var inPlaceStart = new VMCTestBodyPose(hips);
                yield return MoveExtra(context);
                var inPlaceEnd = new VMCTestBodyPose(hips);
                Debug.Log($"[VMCTest] {label} その場で再生: 再生前 {beforeInPlace} / 再生開始 {inPlaceStart} / トラッカー移動後 {inPlaceEnd}");

                CheckPlaced(result, $"{label} その場で再生: 再生開始時の場所に置かれるか", beforeInPlace, inPlaceStart, "再生前");
                CheckStill(result, $"{label} その場で再生: 再生中に腰トラッカーを動かしても動かないか", inPlaceStart, inPlaceEnd);

                yield return StopAndReturn(context, player);

                //--- 6. ルートを適用しない ---
                context.Log($"6. {label}: ルートを適用せずに再生");
                ApplyPlaybackSetting(player, applyRoot: false, playInPlace: false);
                yield return ApplyPose(context, player, path);
                var noRootStart = new VMCTestBodyPose(hips);
                yield return MoveExtra(context);
                var noRootEnd = new VMCTestBodyPose(hips);
                var followDistance = noRootStart.HorizontalDistanceTo(noRootEnd);
                var followTurn = noRootStart.YawDeltaTo(noRootEnd);
                Debug.Log($"[VMCTest] {label} ルート非適用: 再生開始 {noRootStart} / トラッカー移動後 {noRootEnd} (水平移動 {followDistance:F3}m / 回転 {followTurn:F1}度)");

                CheckPlaced(result, $"{label} ルート非適用: トラッカーの場所のままか", movedHips, noRootStart, "再生前のトラッキング");
                result.CheckThat($"{label} ルート非適用: 腰トラッカーについてくるか",
                    followDistance > PlaceToleranceMeters * 2f && Mathf.Abs(Mathf.DeltaAngle(followTurn, ExtraTurn)) < PlaceToleranceDegrees,
                    $"腰トラッカーを{ExtraTurn:F0}度回したのにアバターがついてきていません(移動 {followDistance:F3}m / 回転 {followTurn:F1}度)");

                yield return StopAndReturn(context, player);
            }

            //--- 7, 8. 体ごと移動・回転するモーションを、通常の連続再生(Play)で確認する ---
            foreach (var motion in movingMotions)
            {
                var path = motion.Path;
                var label = motion.Label;

                //--- 7. 初回再生 ---
                //コントロールパネルでファイルを追加したときと同じく一覧に登録だけして再生し、
                //実体の読み込みを待つ間も「その場で再生」の基準がずれないか
                context.Log($"7. {label}: 読み込み前のファイルをその場で連続再生");
                //直前に別のポーズ(原点の静止モーション)をクローンに残しておく。
                //読み込み待ちの間にこの古いポーズで基準を決めてしまうと、ここで差が出る
                ApplyPlaybackSetting(player, applyRoot: true, playInPlace: false);
                yield return ApplyPose(context, player, motions[0].Path);
                player.Stop();
                yield return HoldBody(context, 2);

                ApplyPlaybackSetting(player, applyRoot: true, playInPlace: true);
                var beforePlay = new VMCTestBodyPose(hips);
                yield return context.Await(player.Test_AddMotionAsync(path));
                var loadedBeforePlay = player.Test_IsLoaded(path);
                player.PlayByPath(path);
                var waitFrames = 0;
                while (player.Test_IsLoaded(path) == false && waitFrames < 600)
                {
                    yield return HoldBody(context, 1);
                    waitFrames++;
                }
                var timeAtLoaded = player.Test_CurrentTime;
                yield return HoldBody(context, 2);
                var firstShown = new VMCTestBodyPose(hips);
                Debug.Log($"[VMCTest] {label} 初回のその場で再生: 再生前 {beforePlay} / 読み込み後 {firstShown} (読み込み待ち {waitFrames}フレーム / 読み込み完了時の再生位置 {timeAtLoaded:F3}秒)");

                result.CheckThat($"{label} 初回再生: 一覧に登録しただけで未読み込みか(前提)", loadedBeforePlay == false,
                    "再生前に読み込み済みになっていて、初回再生の確認になっていません");
                result.CheckThat($"{label} 初回再生: 読み込まれて再生されたか",
                    player.Test_IsLoaded(path) && player.Test_IsPlaying,
                    $"読み込み・再生されていません(loaded={player.Test_IsLoaded(path)} playing={player.Test_IsPlaying})");
                result.CheckThat($"{label} 初回再生: 読み込み中は再生時間が進まず先頭から始まるか", timeAtLoaded <= FirstFrameMaxTime,
                    $"読み込みが終わった時点で再生位置が{timeAtLoaded:F3}秒まで進んでいます(読み込み待ち {waitFrames}フレーム / 上限 {FirstFrameMaxTime:F3}秒)");
                //読み込み完了後の最初のフレームでその時点のアバターに重なり、その後2フレーム分だけモーションが進んでいる
                CheckPlaced(result, $"{label} 初回のその場で再生: 再生開始時の場所から始まるか", beforePlay, firstShown, "再生前",
                    FirstFrameToleranceMeters, FirstFrameToleranceDegrees);

                player.Stop();
                yield return HoldBody(context, 2);

                //--- 8. 連続再生中に腰トラッカーを動かしても、動かさなかったときと同じ姿勢になるか ---
                foreach (var (playInPlace, modeLabel) in new[] { (false, "絶対座標"), (true, "その場で再生") })
                {
                    context.Log($"8. {label}: {modeLabel}で連続再生しながら腰トラッカーを動かす");
                    ApplyPlaybackSetting(player, applyRoot: true, playInPlace: playInPlace);

                    //腰トラッカーを動かさずに再生
                    player.PlayByPath(path);
                    yield return HoldBody(context, 1);
                    var stillStart = new VMCTestBodyPose(hips);
                    yield return HoldBody(context, ContinuousFrames - 1);
                    var stillEnd = new VMCTestBodyPose(hips);
                    player.Stop();
                    yield return HoldBody(context, 2);

                    //同じフレーム数だけ、腰トラッカーを動かしながら再生
                    player.PlayByPath(path);
                    yield return VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                        BodyMove, BodyTurn, BodyMove + ExtraMove, BodyTurn + ExtraTurn, moveFrames: ContinuousFrames, holdFrames: 0);
                    var movedEnd = new VMCTestBodyPose(hips);
                    var playing = player.Test_IsPlaying;
                    yield return StopAndReturn(context, player);

                    var progressDistance = stillStart.HorizontalDistanceTo(stillEnd);
                    var progressTurn = stillStart.YawDeltaTo(stillEnd);
                    Debug.Log($"[VMCTest] {label} {modeLabel}の連続再生: 開始 {stillStart} → {ContinuousFrames}フレーム後 動かさない {stillEnd} / 動かした {movedEnd} " +
                              $"(モーションによる移動 {progressDistance:F3}m / 回転 {progressTurn:F1}度)");

                    //モーションが実際に進んでいること(止まったままだと比較の意味がない)
                    result.CheckThat($"{label} {modeLabel}: 連続再生でモーションが進んだか(前提)",
                        playing && (progressDistance > PlaceToleranceMeters || Mathf.Abs(progressTurn) > PlaceToleranceDegrees),
                        $"再生中にアバターが動いていません(playing={playing} 移動 {progressDistance:F3}m / 回転 {progressTurn:F1}度)");
                    CheckStill(result, $"{label} {modeLabel}: 連続再生中に腰トラッカーを動かしても影響しないか", stillEnd, movedEnd);
                }
            }

            var originVrma = motions.FirstOrDefault(d => d.PlaceLabel == "原点" && d.Path.EndsWith(".vrma"));
            var farVrma = motions.FirstOrDefault(d => d.PlaceLabel == "離れた場所" && d.Path.EndsWith(".vrma"));
            var movingVrma = movingMotions.FirstOrDefault(d => d.Path.EndsWith(".vrma"));
            result.CheckThat("切り替え・読み込み中の確認に使うVRMAがそろっているか(前提)",
                originVrma != null && farVrma != null && movingVrma != null, "VRMAの記録・書き出しに失敗しています");
            if (originVrma != null && farVrma != null && movingVrma != null)
            {
                yield return CheckSwitching(context, result, player, hips, originVrma, farVrma, movingVrma);
                yield return CheckLoadingOperations(context, result, player, hips, farVrma, movedHips);
            }

            //--- 11. 腰が傾いた開始姿勢での向き合わせ(基準姿勢の計算そのものを確認する) ---
            CheckTiltedHeading(context, result);

            //後続のシナリオに影響しないよう既定に戻す
            ApplyPlaybackSetting(player, applyRoot: true, playInPlace: false);
        }

        /// <summary>
        /// 9. 停止せずに別のモーション・ポーズへ切り替えても、その場で再生が今の場所から始まるか。
        /// 再生が無効にならないまま新しい再生が始まるので、基準を明示的に取り直さないと前のモーションの基準のまま置かれる
        /// (原点で記録したモーションの基準のまま、離れた場所で記録したモーションを置くと大きくずれる)
        /// </summary>
        private IEnumerator CheckSwitching(VMCTestContext context, VMCTestResult result, MotionPlayer player, Transform hips,
            RecordedMotion originVrma, RecordedMotion farVrma, RecordedMotion movingVrma)
        {
            ApplyPlaybackSetting(player, applyRoot: true, playInPlace: true);

            context.Log("9. その場で再生: ポーズを続けて呼ぶ(原点→離れた場所)");
            var before = new VMCTestBodyPose(hips);
            yield return ApplyPose(context, player, originVrma.Path);
            yield return ApplyPose(context, player, farVrma.Path);
            var poseToPose = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] ポーズの切り替え: 再生前 {before} / 2つ目のポーズ {poseToPose}");
            CheckPlaced(result, "その場で再生: ポーズを続けて呼んでも今の場所に置かれるか", before, poseToPose, "再生前");
            player.Stop();
            yield return HoldBody(context, 2);

            //移動中のモーションは離れた場所から始まるので、切り替え先は開始位置の違う原点のモーションにする
            //(同じ開始位置だと、前の基準のままでも同じ場所に置かれて差が出ない)
            context.Log("9. その場で再生: 再生中に別のファイルを再生する(移動中→原点)");
            player.PlayByPath(movingVrma.Path);
            yield return HoldBody(context, 30);
            player.PlayByPath(originVrma.Path);
            yield return HoldBody(context, 3);
            var playToPlay = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] 再生中の切り替え: 再生前 {before} / 切り替え後 {playToPlay}");
            CheckPlaced(result, "その場で再生: 再生中に別のファイルへ切り替えても今の場所から始まるか", before, playToPlay, "再生前");
            player.Stop();
            yield return HoldBody(context, 2);

            context.Log("9. その場で再生: 停止して同じフレームで別のファイルを再生する(移動中→原点)");
            player.PlayByPath(movingVrma.Path);
            yield return HoldBody(context, 30);
            player.Stop();
            player.PlayByPath(originVrma.Path);
            yield return HoldBody(context, 3);
            var stopAndPlay = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] 停止直後の再生: 再生前 {before} / 再生後 {stopAndPlay}");
            CheckPlaced(result, "その場で再生: 停止した同じフレームで再生しても今の場所から始まるか", before, stopAndPlay, "再生前");
            player.Stop();
            yield return HoldBody(context, 2);
        }

        /// <summary>
        /// 10. 読み込み中の操作。未読み込みのファイルが必要なので、離れた場所のVRMAを別名でコピーして使う
        /// (BVHは読み込みがすぐ終わり「読み込み中」を作れないのでVRMAだけで確認する)。
        /// 絶対座標で再生するので、モーションが適用されていれば記録した離れた場所に、されていなければトラッカーの場所にいる
        /// </summary>
        private IEnumerator CheckLoadingOperations(VMCTestContext context, VMCTestResult result, MotionPlayer player, Transform hips,
            RecordedMotion farVrma, VMCTestBodyPose trackingHips)
        {
            ApplyPlaybackSetting(player, applyRoot: true, playInPlace: false);

            //一覧に未登録のファイルのポーズを呼び、ファイル情報の読み取り中(実体の読み込み前)に停止したら、
            //読み取りが終わった後にポーズが適用されないこと
            context.Log("10. ファイル情報の読み取り中のポーズを停止する");
            var infoStopPath = CopyMotion(context, farVrma.Path, "infostop");
            var infoTask = player.ApplyPoseByPathAsync(infoStopPath, 0);
            var readingInfoWhenStopped = player.Test_IsPoseHold == false && infoTask.IsCompleted == false;
            player.Stop();
            for (int i = 0; i < 600 && infoTask.IsCompleted == false; i++)
            {
                yield return HoldBody(context, 1);
            }
            yield return HoldBody(context, 5);
            var afterInfoStop = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] ファイル情報の読み取り中に停止: トラッキング {trackingHips} / 読み取り後 {afterInfoStop} (stopped={player.Test_IsStopped})");
            result.CheckThat("ファイル情報の読み取り中のポーズを停止: 停止時にまだ読み取り中だったか(前提)", readingInfoWhenStopped,
                "停止した時点でファイル情報の読み取りが終わっていて、読み取り中の停止の確認になっていません");
            result.CheckThat("ファイル情報の読み取り中のポーズを停止: 停止したままか", player.Test_IsStopped && infoTask.IsCompleted,
                $"停止状態になっていません(stopped={player.Test_IsStopped} poseHold={player.Test_IsPoseHold} completed={infoTask.IsCompleted})");
            CheckPlaced(result, "ファイル情報の読み取り中のポーズを停止: 読み取り後もポーズが適用されずトラッカーの場所にいるか", trackingHips, afterInfoStop, "トラッキング");

            //再生して数フレーム読み込みを待ってから一時停止したとき、読み込み完了時の適用とコントロールパネルへの送信が
            //1回で済むこと(待ちがフレームごとに増えると、完了時に何度も適用・送信され、コントロールパネルが詰まる)
            context.Log("10. 再生中の読み込みを数フレーム待ってから一時停止する");
            var coalescePath = CopyMotion(context, farVrma.Path, "loadcoalesce");
            yield return context.Await(player.Test_AddMotionAsync(coalescePath));
            player.PlayByPath(coalescePath);
            yield return HoldBody(context, 4);
            var loadingWhenPaused = player.Test_IsLoaded(coalescePath) == false;
            var sendsBeforePause = player.Test_StatusSendCount;
            player.Pause();
            for (int i = 0; i < 600 && player.Test_IsLoaded(coalescePath) == false; i++)
            {
                yield return HoldBody(context, 1);
            }
            yield return HoldBody(context, 5);
            var sendsAfterPause = player.Test_StatusSendCount - sendsBeforePause;
            var afterCoalesce = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] 読み込みを待ってから一時停止: 一時停止〜読み込み完了後の送信 {sendsAfterPause}回 / 記録時 {farVrma.RecordedHips} / 読み込み後 {afterCoalesce}");
            result.CheckThat("読み込みを待ってから一時停止: 一時停止時にまだ読み込み中だったか(前提)", loadingWhenPaused,
                "一時停止した時点で読み込みが終わっていて、読み込み中の確認になっていません");
            //一時停止の通知1回 + 読み込み完了後にフレームを表示した通知1回
            result.CheckThat("読み込みを待ってから一時停止: コントロールパネルへの送信が増えないか", sendsAfterPause <= 2,
                $"一時停止から読み込み完了までにコントロールパネルへ{sendsAfterPause}回送信しています(上限 2回)");
            CheckPlaced(result, "読み込みを待ってから一時停止: 読み込み後にそのフレームが表示されるか", farVrma.RecordedHips, afterCoalesce, "記録時");
            player.Stop();
            yield return HoldBody(context, 2);

            //読み込み中に停止したら、読み込み後にポーズが適用されないこと
            context.Log("10. 読み込み中のポーズを停止する");
            var stopPath = CopyMotion(context, farVrma.Path, "loadstop");
            var poseTask = player.ApplyPoseByPathAsync(stopPath, 0);
            for (int i = 0; i < 60 && player.Test_IsPoseHold == false && poseTask.IsCompleted == false; i++)
            {
                yield return HoldBody(context, 1);
            }
            var loadingWhenStopped = player.Test_IsPoseHold && player.Test_IsLoaded(stopPath) == false;
            player.Stop();
            for (int i = 0; i < 600 && poseTask.IsCompleted == false; i++)
            {
                yield return HoldBody(context, 1);
            }
            yield return HoldBody(context, 5);
            var afterStop = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] 読み込み中に停止: トラッキング {trackingHips} / 読み込み後 {afterStop} (loaded={player.Test_IsLoaded(stopPath)} stopped={player.Test_IsStopped})");
            result.CheckThat("読み込み中のポーズを停止: 停止時にまだ読み込み中だったか(前提)", loadingWhenStopped,
                "停止した時点で読み込みが終わっていて、読み込み中の停止の確認になっていません");
            result.CheckThat("読み込み中のポーズを停止: 停止したままか", player.Test_IsStopped && poseTask.IsCompleted,
                $"停止状態になっていません(stopped={player.Test_IsStopped} completed={poseTask.IsCompleted})");
            CheckPlaced(result, "読み込み中のポーズを停止: 読み込み後もポーズが適用されずトラッカーの場所にいるか", trackingHips, afterStop, "トラッキング");

            //読み込み中に一時停止したら、読み込み後にそのフレームが表示されること
            context.Log("10. 初回の読み込み中に一時停止する");
            var pausePath = CopyMotion(context, farVrma.Path, "loadpause");
            yield return context.Await(player.Test_AddMotionAsync(pausePath));
            player.PlayByPath(pausePath);
            var loadedBeforePause = player.Test_IsLoaded(pausePath);
            player.Pause();
            for (int i = 0; i < 600 && player.Test_IsLoaded(pausePath) == false; i++)
            {
                yield return HoldBody(context, 1);
            }
            yield return HoldBody(context, 5);
            var afterPause = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] 読み込み中に一時停止: 記録時 {farVrma.RecordedHips} / 読み込み後 {afterPause} (paused={player.Test_IsPaused})");
            result.CheckThat("読み込み中に一時停止: 一時停止時にまだ読み込み中だったか(前提)", loadedBeforePause == false,
                "一時停止した時点で読み込みが終わっていて、読み込み中の一時停止の確認になっていません");
            result.CheckThat("読み込み中に一時停止: 一時停止のままか", player.Test_IsPaused, "一時停止状態になっていません");
            CheckPlaced(result, "読み込み中に一時停止: 読み込み後にそのフレームが表示されるか", farVrma.RecordedHips, afterPause, "記録時");
            player.Stop();
            yield return HoldBody(context, 2);

            //再生で読み込みが始まった直後に同じファイルのポーズを呼んでも、読み込み完了を待って適用されること
            context.Log("10. 読み込み中のファイルのポーズを呼ぶ");
            var samePath = CopyMotion(context, farVrma.Path, "loadsame");
            yield return context.Await(player.Test_AddMotionAsync(samePath));
            player.PlayByPath(samePath);
            var loadedBeforePose = player.Test_IsLoaded(samePath);
            yield return context.Await(player.ApplyPoseByPathAsync(samePath, 0));
            yield return HoldBody(context, 5);
            var afterSamePose = new VMCTestBodyPose(hips);
            Debug.Log($"[VMCTest] 読み込み中のファイルのポーズ: 記録時 {farVrma.RecordedHips} / ポーズ後 {afterSamePose} (poseHold={player.Test_IsPoseHold})");
            result.CheckThat("読み込み中のファイルのポーズ: ポーズを呼んだ時点でまだ読み込み中だったか(前提)", loadedBeforePose == false,
                "ポーズを呼んだ時点で読み込みが終わっていて、読み込み中の確認になっていません");
            CheckPlaced(result, "読み込み中のファイルのポーズ: 読み込みを待ってポーズが適用されるか", farVrma.RecordedHips, afterSamePose, "記録時");
            player.Stop();
            yield return HoldBody(context, 2);
        }

        /// <summary>
        /// 11. 開始時の腰に前傾がある場合の向き合わせ。VRIKで任意の前傾を作るのは難しいので、
        /// 基準姿勢の計算(MotionManager.CalculateInPlaceReference)に作った姿勢を渡して、
        /// 再生開始時のモーションの腰が、アバターの腰と同じ水平位置・同じ向きに重なるかを確認する。
        /// 腰ボーンのローカル+Zが体の正面を向くモデル(正規化済み)と、向かないモデル(VRM1.0など)の両方を見る
        /// </summary>
        private static void CheckTiltedHeading(VMCTestContext context, VMCTestResult result)
        {
            context.Log("11. 腰が傾いた開始姿勢での向き合わせ(計算)");
            //腰ボーンのレスト姿勢での回転(ルート基準)。正規化済みは無回転、正規化されていない例はローカル+Zが上を向く
            foreach (var (restHips, restLabel) in new[] { (Quaternion.identity, "正規化済みの腰"), (Quaternion.Euler(-90f, 0f, 0f), "正規化されていない腰") })
            {
                var cloneRoot = new GameObject("TiltTest_CloneRoot").transform;
                var modelRoot = new GameObject("TiltTest_ModelRoot").transform;
                try
                {
                    var cloneHips = new GameObject("Hips").transform;
                    cloneHips.SetParent(cloneRoot, false);
                    var modelHips = new GameObject("Hips").transform;
                    modelHips.SetParent(modelRoot, false);

                    //モーション: 原点から離れた場所で45度を向き、腰が60度前傾
                    cloneHips.localPosition = new Vector3(0.3f, 0.9f, -0.2f);
                    cloneHips.localRotation = Quaternion.Euler(0f, 45f, 0f) * Quaternion.Euler(60f, 0f, 0f) * restHips;
                    //アバター: ルートは別の場所で30度を向き、腰はまっすぐ立っている
                    modelRoot.SetPositionAndRotation(new Vector3(2f, 0f, 1f), Quaternion.Euler(0f, 30f, 0f));
                    modelHips.localPosition = new Vector3(0.1f, 1.0f, 0.4f);
                    modelHips.localRotation = restHips;

                    var hipsForwardAxis = Quaternion.Inverse(restHips) * Vector3.forward;
                    var avatarHips = new VMCTestBodyPose(modelHips.position, modelHips.rotation * Quaternion.Inverse(restHips));

                    //基準姿勢をルートに入れ、モーションの腰をそのまま置く(ApplyMotionPlaybackRootと同じ)
                    var reference = MotionManager.Test_CalculateInPlaceReference(cloneRoot, cloneHips, modelRoot, modelHips, hipsForwardAxis);
                    modelRoot.SetPositionAndRotation(reference.position, reference.rotation);
                    modelHips.localPosition = cloneHips.localPosition;
                    modelHips.localRotation = cloneHips.localRotation;
                    var placedHips = new VMCTestBodyPose(modelHips.position, modelHips.rotation * Quaternion.Inverse(restHips));

                    var distance = avatarHips.HorizontalDistanceTo(placedHips);
                    var turn = avatarHips.YawDeltaTo(placedHips);
                    Debug.Log($"[VMCTest] 傾いた開始姿勢({restLabel}): アバター {avatarHips} / 重ねた後 {placedHips} ({distance:F4}m / {turn:F2}度)");
                    result.CheckThat($"腰が前傾した開始姿勢({restLabel}): アバターの腰と同じ位置・向きに重なるか",
                        distance < 0.001f && Mathf.Abs(turn) < 0.5f,
                        $"アバターの腰から{distance:F4}m / {turn:F2}度ずれています(アバター {avatarHips} / 重ねた後 {placedHips})");
                }
                finally
                {
                    Object.Destroy(cloneRoot.gameObject);
                    Object.Destroy(modelRoot.gameObject);
                }
            }
        }

        /// <summary>未読み込みの状態で使うために、モーションファイルを別名でコピーする</summary>
        private string CopyMotion(VMCTestContext context, string sourcePath, string key)
        {
            var path = context.OutputPath($"{Name}.{context.ModelKey}.{key}{Path.GetExtension(sourcePath)}");
            File.Copy(sourcePath, path, true);
            return path;
        }

        private sealed class RecordedMotion
        {
            public string Path;
            public string Label;        //例: 原点VRMA
            public string PlaceLabel;   //例: 原点
            public VMCTestBodyPose RecordedHips;
        }

        /// <summary>
        /// モーションを記録し、VRMA/BVHに書き出して motions に加える。
        /// during を省略すると今の場所で立ったまま、指定するとその間(体を動かす処理など)を記録する
        /// </summary>
        private IEnumerator RecordMotion(VMCTestContext context, VMCTestResult result, Transform hips,
            string placeKey, string placeLabel, List<RecordedMotion> motions, IEnumerator during = null)
        {
            var recorder = context.MotionRecorder;
            recorder.StartRecording();
            yield return during ?? context.Step(30);
            var recordedHips = new VMCTestBodyPose(hips);
            recorder.StopRecording();
            yield return context.Step(2);
            Debug.Log($"[VMCTest] {placeLabel}で記録: 腰 {recordedHips}");

            var recorded = recorder.Test_State == MotionRecorder.RecordState.Recorded && recorder.Test_RecordedFrameCount > 0;
            result.CheckThat($"{placeLabel}でのモーションの記録", recorded,
                $"記録できていません(state={recorder.Test_State} frames={recorder.Test_RecordedFrameCount})");
            if (recorded == false) yield break;

            foreach (var (format, ext, formatLabel) in new[] { (0, "vrma", "VRMA"), (1, "bvh", "BVH") })
            {
                var label = $"{placeLabel}{formatLabel}";
                var path = context.OutputPath($"{Name}.{context.ModelKey}.{placeKey}.{ext}");
                recorder.Test_SaveRecording(path, format, 0, recorder.Test_RecordedFrameCount - 1);
                yield return context.Step(2);
                var exists = File.Exists(path);
                result.CheckThat($"{label}の書き出し", exists, $"{label}が書き出されていません({path})");
                if (exists)
                {
                    motions.Add(new RecordedMotion { Path = path, Label = label, PlaceLabel = placeLabel, RecordedHips = recordedHips });
                }
            }
        }

        /// <summary>コントロールパネルから設定を変えたときと同じ経路で、ルートの扱いを切り替える</summary>
        private static void ApplyPlaybackSetting(MotionPlayer player, bool applyRoot, bool playInPlace)
        {
            var setting = player.Test_CreateSettingCommand();
            setting.ApplyRootPosition = applyRoot;
            setting.ApplyRootRotation = applyRoot;
            setting.PlayInPlace = playInPlace;
            player.Test_ApplySetting(setting);
        }

        private static IEnumerator ApplyPose(VMCTestContext context, MotionPlayer player, string path)
        {
            yield return context.Await(player.ApplyPoseByPathAsync(path, 0));
            yield return context.Step(5);
        }

        /// <summary>再生(ポーズ保持)中に、トラッカーで体をさらに動かす</summary>
        private IEnumerator MoveExtra(VMCTestContext context)
        {
            yield return VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                BodyMove, BodyTurn, BodyMove + ExtraMove, BodyTurn + ExtraTurn);
        }

        /// <summary>再生を止め、トラッカーを再生前の位置(BodyMove/BodyTurn)へ戻す</summary>
        private IEnumerator StopAndReturn(VMCTestContext context, MotionPlayer player)
        {
            player.Stop();
            yield return context.Step(2);
            yield return VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                BodyMove + ExtraMove, BodyTurn + ExtraTurn, BodyMove, BodyTurn);
        }

        /// <summary>再生位置(BodyMove/BodyTurn)のトラッカーを送り続けながらフレームを進める</summary>
        private IEnumerator HoldBody(VMCTestContext context, int frames)
        {
            yield return VMCTestRigMotion.MoveGradually(context, receiver, VMCTestTrackerRig.IPose, pivot,
                BodyMove, BodyTurn, BodyMove, BodyTurn, moveFrames: frames, holdFrames: 0);
        }

        private static void CheckPlaced(VMCTestResult result, string label, VMCTestBodyPose expected, VMCTestBodyPose actual, string expectedName,
            float toleranceMeters = PlaceToleranceMeters, float toleranceDegrees = PlaceToleranceDegrees)
        {
            var distance = expected.HorizontalDistanceTo(actual);
            var turn = expected.YawDeltaTo(actual);
            result.CheckThat(label,
                distance < toleranceMeters && Mathf.Abs(turn) < toleranceDegrees,
                $"{expectedName}の腰({expected})から{distance:F3}m / {turn:F1}度ずれています(実際 {actual})");
        }

        private static void CheckStill(VMCTestResult result, string label, VMCTestBodyPose start, VMCTestBodyPose end)
        {
            var distance = start.HorizontalDistanceTo(end);
            var turn = start.YawDeltaTo(end);
            result.CheckThat(label,
                distance < StillToleranceMeters && Mathf.Abs(turn) < StillToleranceDegrees,
                $"腰トラッカーにつられて腰が{distance:F3}m / {turn:F1}度動きました({start} → {end})");
        }
    }
}
