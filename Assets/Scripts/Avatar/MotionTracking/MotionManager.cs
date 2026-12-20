using RootMotion.FinalIK;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace VMC
{
    public class MotionManager : MonoBehaviour
    {
        [SerializeField]
        private ControlWPFWindow controlWPFWindow;

        private GameObject currentModel;

        [SerializeField]
        private List<VirtualAvatar> VirtualAvatars = new List<VirtualAvatar>();

        private static MotionManager instance;
        public static MotionManager Instance => instance;

        private Dictionary<HumanBodyBones, Pose> defaultPoses;

        /// <summary>
        /// モーション再生(MotionSource.MotionPlayback)を「その場で再生」するか。
        /// false: VMCProtocol受信と同じく、モーションの座標をそのまま絶対座標として使う(モデルルートをモーションのルートで上書き)
        /// true : 再生開始時のモデルルートの位置・向きを基準に、その場でモーションを再生する
        /// </summary>
        public bool MotionPlaybackInPlace { get; set; }

        //「その場で再生」時の基準姿勢(再生が有効になった最初のフレームのモデルルート姿勢)
        private readonly Dictionary<VirtualAvatar, Pose> inPlaceRootPoses = new Dictionary<VirtualAvatar, Pose>();

        /// <summary>
        /// 「その場で再生」の基準姿勢を捨て、次に適用するフレームで取り直させる。
        /// 別のモーションへの切り替えやポーズの呼び出しなど、再生が無効にならないまま新しい再生が始まるときに
        /// 再生側(MotionPlayer)から呼ぶ。一時停止からの再開やシークでは呼ばない(基準を保つ)。
        /// </summary>
        public void ResetMotionPlaybackReference(VirtualAvatar virtualAvatar)
        {
            if (virtualAvatar != null) inPlaceRootPoses.Remove(virtualAvatar);
        }

        private Guid eventId;

        private void Awake()
        {
            instance = this;
            if (controlWPFWindow == null) controlWPFWindow = GameObject.Find("ControlWPFWindow").GetComponent<ControlWPFWindow>();
            VMCEvents.OnCurrentModelChanged += OnCurrentModelChanged;
            VMCEvents.OnModelUnloading += OnModelUnloading;
            VirtualAvatar.EnableChanged += OnVirtualAvatarEnableChanged;
        }

        private void Start()
        {
            eventId = IKManager.Instance.AddOnPostUpdate(100, ApplyMotion);
        }

        private void OnDestroy()
        {
            IKManager.Instance.RemoveOnPostUpdate(eventId);
            VirtualAvatar.EnableChanged -= OnVirtualAvatarEnableChanged;
        }

        /// <summary>
        /// 外部デバイスプラグイン(mocopi等)のモーションが今アバターへ適用されているか。
        /// 全身が動くかどうかで挙動を変えたい箇所(カメラの注視点など)から参照する。
        /// </summary>
        public bool IsExternalDeviceMotionActive
            => VirtualAvatars.Any(d => d.MotionSource == MotionSource.ExternalDevice && d.Enable);

        /// <summary>IsExternalDeviceMotionActive が変わったときに呼ばれる</summary>
        public event Action ExternalDeviceMotionActiveChanged;

        private void OnVirtualAvatarEnableChanged(VirtualAvatar virtualAvatar)
        {
            if (virtualAvatar.MotionSource != MotionSource.ExternalDevice) return;
            ExternalDeviceMotionActiveChanged?.Invoke();
        }

        public void AddVirtualAvatar(VirtualAvatar virtualAvatar)
        {
            if (VirtualAvatars.Contains(virtualAvatar) == false)
            {
                if (currentModel != null)
                {
                    var currentPose = GetModelPoses(currentModel);
                    SetModelPoses(currentModel, defaultPoses);
                    virtualAvatar.ImportAvatar(currentModel);
                    SetModelPoses(currentModel, currentPose);

                }
                VirtualAvatars.Add(virtualAvatar);

                VirtualAvatars = VirtualAvatars.OrderBy(d => (int)d.MotionSource).ToList();
            }
        }

        public void RemoveVirtualAvatar(VirtualAvatar virtualAvatar)
        {
            if (VirtualAvatars.Contains(virtualAvatar) == true)
            {
                VirtualAvatars.Remove(virtualAvatar);
            }
        }


        private void OnCurrentModelChanged(GameObject model)
        {
            if (model != null)
            {
                currentModel = model;
                inPlaceRootPoses.Clear(); //モデルが変わったら記録した基準姿勢は使えない

                defaultPoses = GetModelPoses(model);

                foreach (var virtualAvatar in VirtualAvatars)
                {
                    virtualAvatar.ImportAvatar(model);
                }
            }
        }

        public Dictionary<HumanBodyBones, Pose> GetModelPoses(GameObject model)
        {
            var animator = model.GetComponent<Animator>();
            if (animator == null) return null;

            var poses = new Dictionary<HumanBodyBones, Pose>();
            var rootPose = new Pose(model.transform.localPosition, model.transform.localRotation);
            poses.Add(VirtualAvatar.HumanBodyBonesRoot, rootPose);

            foreach(var bone in VirtualAvatar.ReverseBodyBones)
            {
                var boneTransform = animator.GetBoneTransform(bone);
                if (boneTransform == null) continue;
                var pose = new Pose(boneTransform.localPosition, boneTransform.localRotation);
                poses.Add(bone, pose);
            }

            return poses;
        }

        public void SetModelPoses(GameObject model, Dictionary<HumanBodyBones, Pose> poses)
        {
            var animator = model.GetComponent<Animator>();
            if (animator == null) return;

            foreach(var kv in poses)
            {
                var bone = kv.Key;
                var pose = kv.Value;

                var boneTransform = bone == VirtualAvatar.HumanBodyBonesRoot ? model.transform : animator.GetBoneTransform(bone);
                if (boneTransform == null) continue;
                boneTransform.localPosition = pose.position;
                boneTransform.localRotation = pose.rotation;
            }
        }

        public void ResetVirtualAvatarPose(VirtualAvatar virtualAvatar) => SetModelPoses(virtualAvatar.animator.gameObject, defaultPoses);

        private void OnModelUnloading(GameObject model)
        {
            //前回の生成物の削除
            if (currentModel != null)
            {
                currentModel = null;
            }
        }

        private void ApplyMotion()
        {
            if (currentModel == null) return;

            //無効になってる時は適用しない
            if (enabled == false) return;

            VMCEvents.BeforeApplyMotion?.Invoke(currentModel);
            
            Transform ikHeadBone = null;

            foreach (var virtualAvatar in VirtualAvatars)
            {
                if (virtualAvatar.BoneTransformCache == null) continue;
                if (virtualAvatar.MotionSource == MotionSource.VRIK) ikHeadBone = virtualAvatar.BoneTransformCache[HumanBodyBones.Head].cloneBone;
                if (virtualAvatar.Enable == false)
                {
                    inPlaceRootPoses.Remove(virtualAvatar); //停止したら次の再生開始時に基準姿勢を取り直す
                    continue;
                }

                //キャリブレーション中は適用しない
                if (virtualAvatar.MotionSource != MotionSource.VRIK &&
                    (IKManager.Instance.CalibrationState == CalibrationState.WaitingForCalibrating ||
                     IKManager.Instance.CalibrationState == CalibrationState.Calibrating))
                {
                    inPlaceRootPoses.Clear(); //キャリブレーションで位置・向きが変わるため、終了後に取り直す
                    return;
                }

                if (ikHeadBone == null) continue;

                Transform headBone = virtualAvatar.BoneTransformCache[HumanBodyBones.Head].modelBone;
                Transform hipBone = null;
                Transform spineBone = null;
                Vector3 defaultHeadPosition = ikHeadBone.position;
                Quaternion defaultHeadRotation = ikHeadBone.rotation;

                foreach (var (bone, (cloneBone, modelBone)) in virtualAvatar.BoneTransformCache)
                {
                    bool apply = false;
                    switch (bone)
                    {
                        case VirtualAvatar.HumanBodyBonesRoot:
                        case HumanBodyBones.Hips:
                            if (virtualAvatar.MotionSource == MotionSource.MotionPlayback)
                            {
                                //モーション再生はRootの処理時にHipsもまとめて適用する
                                if (bone == VirtualAvatar.HumanBodyBonesRoot) ApplyMotionPlaybackRoot(virtualAvatar, cloneBone, modelBone);
                                else hipBone = modelBone;
                            }
                            else if (virtualAvatar.IgnoreDefaultBone && IsDefaultPose(virtualAvatar, bone, cloneBone))
                            {
                                apply = false;
                            }
                            else
                            {
                                if ((virtualAvatar.MotionSource == MotionSource.VRIK && bone == VirtualAvatar.HumanBodyBonesRoot) ||
                                (virtualAvatar.MotionSource != MotionSource.VRIK && bone == HumanBodyBones.Hips))
                                {
                                    hipBone = modelBone;
                                    if (virtualAvatar.ApplyRootRotation)
                                    {
                                        modelBone.localRotation = cloneBone.localRotation;
                                        modelBone.Rotate(new Vector3(0, virtualAvatar.CenterOffsetRotationY, 0), Space.World);
                                    }
                                    if (virtualAvatar.ApplyRootPosition)
                                    {
                                        modelBone.localPosition = cloneBone.localPosition + virtualAvatar.CenterOffsetPosition; //Root位置だけは同期
                                    }
                                }
                                else if ((virtualAvatar.MotionSource == MotionSource.VRIK && bone == HumanBodyBones.Hips) ||
                                    (virtualAvatar.MotionSource == MotionSource.VMCProtocol && bone == VirtualAvatar.HumanBodyBonesRoot))
                                {
                                    if (virtualAvatar.ApplyRootRotation)
                                    {
                                        modelBone.localRotation = cloneBone.localRotation;
                                    }
                                    if (virtualAvatar.ApplyRootPosition)
                                    {
                                        modelBone.localPosition = cloneBone.localPosition;
                                    }
                                }
                            }
                            break;
                        case HumanBodyBones.Spine:
                            spineBone = modelBone;
                            apply = virtualAvatar.ApplySpine;
                            break;
                        case HumanBodyBones.Chest:
                        case HumanBodyBones.UpperChest:
                            apply = virtualAvatar.ApplyChest;
                            break;
                        case HumanBodyBones.Neck:
                        case HumanBodyBones.Head:
                        case HumanBodyBones.Jaw:
                            apply = virtualAvatar.ApplyHead;
                            break;
                        case HumanBodyBones.LeftShoulder:
                        case HumanBodyBones.LeftUpperArm:
                        case HumanBodyBones.LeftLowerArm:
                            apply = virtualAvatar.ApplyLeftArm;
                            break;
                        case HumanBodyBones.RightShoulder:
                        case HumanBodyBones.RightUpperArm:
                        case HumanBodyBones.RightLowerArm:
                            apply = virtualAvatar.ApplyRightArm;
                            break;
                        case HumanBodyBones.LeftHand:
                            apply = virtualAvatar.ApplyLeftHand;
                            break;
                        case HumanBodyBones.RightHand:
                            apply = virtualAvatar.ApplyRightHand;
                            break;
                        case HumanBodyBones.LeftUpperLeg:
                        case HumanBodyBones.LeftLowerLeg:
                            apply = virtualAvatar.ApplyLeftLeg;
                            break;
                        case HumanBodyBones.RightUpperLeg:
                        case HumanBodyBones.RightLowerLeg:
                            apply = virtualAvatar.ApplyRightLeg;
                            break;
                        case HumanBodyBones.LeftFoot:
                        case HumanBodyBones.LeftToes:
                            apply = virtualAvatar.ApplyLeftFoot;
                            break;
                        case HumanBodyBones.RightFoot:
                        case HumanBodyBones.RightToes:
                            apply = virtualAvatar.ApplyRightFoot;
                            break;
                        case HumanBodyBones.LeftEye:
                        case HumanBodyBones.RightEye:
                            apply = virtualAvatar.ApplyEye;
                            break;
                        case HumanBodyBones.LeftThumbProximal:
                        case HumanBodyBones.LeftThumbIntermediate:
                        case HumanBodyBones.LeftThumbDistal:
                        case HumanBodyBones.LeftIndexProximal:
                        case HumanBodyBones.LeftIndexIntermediate:
                        case HumanBodyBones.LeftIndexDistal:
                        case HumanBodyBones.LeftMiddleProximal:
                        case HumanBodyBones.LeftMiddleIntermediate:
                        case HumanBodyBones.LeftMiddleDistal:
                        case HumanBodyBones.LeftRingProximal:
                        case HumanBodyBones.LeftRingIntermediate:
                        case HumanBodyBones.LeftRingDistal:
                        case HumanBodyBones.LeftLittleProximal:
                        case HumanBodyBones.LeftLittleIntermediate:
                        case HumanBodyBones.LeftLittleDistal:
                            apply = virtualAvatar.ApplyLeftFinger;
                            break;
                        case HumanBodyBones.RightThumbProximal:
                        case HumanBodyBones.RightThumbIntermediate:
                        case HumanBodyBones.RightThumbDistal:
                        case HumanBodyBones.RightIndexProximal:
                        case HumanBodyBones.RightIndexIntermediate:
                        case HumanBodyBones.RightIndexDistal:
                        case HumanBodyBones.RightMiddleProximal:
                        case HumanBodyBones.RightMiddleIntermediate:
                        case HumanBodyBones.RightMiddleDistal:
                        case HumanBodyBones.RightRingProximal:
                        case HumanBodyBones.RightRingIntermediate:
                        case HumanBodyBones.RightRingDistal:
                        case HumanBodyBones.RightLittleProximal:
                        case HumanBodyBones.RightLittleIntermediate:
                        case HumanBodyBones.RightLittleDistal:
                            apply = virtualAvatar.ApplyRightFinger;
                            break;
                        case HumanBodyBones.LastBone:
                        default:
                            break;
                    }

                    if (apply) 
                    {
                        if (virtualAvatar.IgnoreDefaultBone && IsDefaultPose(virtualAvatar, bone, cloneBone))
                        {
                            continue;
                        }
                        modelBone.localPosition = cloneBone.localPosition;
                        modelBone.localRotation = cloneBone.localRotation; 
                    }
                }

                if (virtualAvatar.CorrectHipBone && virtualAvatar.ApplyHead == false && hipBone != null && spineBone != null)
                {
                    //頭の回転無効の時、VR機器優先するために最後に元の位置に戻るように腰を動かす
                    var rotdiff = defaultHeadRotation * Quaternion.Inverse(headBone.rotation);
                    spineBone.rotation = rotdiff * spineBone.rotation;
                    var posdiff = defaultHeadPosition - headBone.position;
                    hipBone.position = posdiff + hipBone.position;
                }
            }

            VMCEvents.AfterApplyMotion?.Invoke(currentModel);
        }

        /// <summary>
        /// モーション再生のRoot/Hipsを適用する。
        /// モーションの移動・向きはHipsに入っているため、Hipsだけを上書きするとモデルルート(VRIKのルート)が
        /// 腰トラッカーやlocomotionに追従したままになり、トラッカーの回転に合わせてアバター全体が回ってしまう。
        /// そこでモデルルートを基準姿勢で上書きしてから、Hipsをその基準からの相対で置く。
        /// 基準姿勢は通常はモーションのルート(=原点・正面)で、VMCProtocol受信と同じく絶対座標になる。
        /// 「その場で再生」時は、再生開始時のモーションの腰をその時点のアバターの腰に重ねる基準姿勢を使う
        /// (CalculateInPlaceReference)。
        /// ルート位置/回転の適用がオフの成分は、直前(VRIK)の値を維持する。
        /// </summary>
        private void ApplyMotionPlaybackRoot(VirtualAvatar virtualAvatar, Transform cloneRoot, Transform modelRoot)
        {
            var (cloneHips, modelHips) = virtualAvatar.GetBoneTransformPair(HumanBodyBones.Hips);
            if (cloneHips == null || modelHips == null) return;

            Pose reference;
            if (MotionPlaybackInPlace)
            {
                //再生が有効になった最初のフレーム、または新しい再生が始まったフレーム(ResetMotionPlaybackReference)で
                //基準を決め(このフレームでVRIKが書き込んだ姿勢に重ねる)、以降は固定する
                if (inPlaceRootPoses.TryGetValue(virtualAvatar, out reference) == false)
                {
                    reference = CalculateInPlaceReference(cloneRoot, cloneHips, modelRoot, modelHips, GetHipsForwardAxis(modelRoot, modelHips));
                    inPlaceRootPoses[virtualAvatar] = reference;
                }
            }
            else
            {
                inPlaceRootPoses.Remove(virtualAvatar); //再生中にその場で再生をオンにした場合はその時点の姿勢を基準にする
                reference = new Pose(cloneRoot.localPosition, cloneRoot.localRotation);
            }

            var applyPosition = virtualAvatar.ApplyRootPosition;
            var applyRotation = virtualAvatar.ApplyRootRotation;
            if (applyPosition == false && applyRotation == false) return;

            var currentRootRotation = modelRoot.localRotation;
            var currentHipsPosition = modelHips.position;

            //ルートを基準姿勢にして、モーションのHipsを基準からの相対で置く
            modelRoot.localRotation = reference.rotation;
            if (applyPosition)
            {
                modelRoot.localPosition = reference.position;
                modelHips.localPosition = cloneHips.localPosition;
            }
            if (applyRotation)
            {
                modelHips.localRotation = cloneHips.localRotation;
            }
            if (applyPosition && applyRotation) return;

            //片方だけ適用する場合、適用しない成分は直前(VRIK)のワールド姿勢を維持する
            //回転オフ: ルートの向きをVRIKに戻し、Hipsの位置はモーション(基準姿勢からの相対)のまま
            //位置オフ: Hipsの位置をVRIKのワールド位置に戻す
            var hipsPosition = applyPosition ? modelHips.position : currentHipsPosition;
            if (applyRotation == false) modelRoot.localRotation = currentRootRotation;
            modelHips.position = hipsPosition;
        }

        /// <summary>
        /// 「その場で再生」の基準姿勢(モデルルートに入れる姿勢)を求める。
        /// モーションの腰は原点から離れた場所にあることがある(他のソフトで作ったBVHなど)ため、
        /// 単に再生開始時のモデルルートを基準にすると、その分だけ腰が飛んでしまう。
        /// そこで再生開始時点のモーションの腰の水平位置(XZ)と向き(ヨー)を、
        /// その時点のアバター(VRIK)の腰の水平位置と向きに重ねる。
        /// 高さ(Y)はモーションの値をそのまま使う(しゃがみ・ジャンプを残すため)。
        /// 以降のフレームはこの基準の上で、開始時点からの移動・回転がそのまま再現される。
        /// hipsForwardAxis は、レスト姿勢で体の正面(ルートの+Z)を向いていた腰ボーンのローカル軸(GetHipsForwardAxis)。
        /// </summary>
        private static Pose CalculateInPlaceReference(Transform cloneRoot, Transform cloneHips, Transform modelRoot, Transform modelHips, Vector3 hipsForwardAxis)
        {
            //それぞれのルートから見た腰の姿勢(クローンはモデルの複製なのでルート〜腰の構成は同じ)
            var cloneRootInverse = Quaternion.Inverse(cloneRoot.rotation);
            var motionHipsPosition = cloneRootInverse * (cloneHips.position - cloneRoot.position);
            var motionHipsRotation = cloneRootInverse * cloneHips.rotation;

            var modelRootInverse = Quaternion.Inverse(modelRoot.rotation);
            var avatarHipsPosition = modelRootInverse * (modelHips.position - modelRoot.position);
            var avatarHipsRotation = modelRootInverse * modelHips.rotation;

            //モーションの腰の向きをアバターの腰の向きへ回すヨー回転。
            //それぞれの体の正面を水平面に投影した向きの差を使う
            //(差分回転からヨーを取り出す方法は、腰に前傾・横傾きがあると向きの差と一致しない)
            var motionHeading = GetYaw(motionHipsRotation * hipsForwardAxis);
            var avatarHeading = GetYaw(avatarHipsRotation * hipsForwardAxis);
            var turn = Quaternion.Euler(0f, Mathf.DeltaAngle(motionHeading, avatarHeading), 0f);

            //ルート座標系で、モーションの腰(水平成分)をアバターの腰(水平成分)へ移す
            var motionHipsHorizontal = new Vector3(motionHipsPosition.x, 0f, motionHipsPosition.z);
            var avatarHipsHorizontal = new Vector3(avatarHipsPosition.x, 0f, avatarHipsPosition.z);
            var offset = avatarHipsHorizontal - turn * motionHipsHorizontal;

            //再生開始時のモデルルートに、上の補正を重ねたものが基準姿勢
            var rootPosition = modelRoot.localPosition;
            var rootRotation = modelRoot.localRotation;
            return new Pose(rootPosition + rootRotation * offset, rootRotation * turn);
        }

        /// <summary>
        /// レスト姿勢で体の正面(ルートの+Z)を向いていた腰ボーンのローカル軸。
        /// 正規化されていないモデル(VRM1.0など)では腰ボーンのローカル+Zが体の正面とは限らないため、
        /// モデル読み込み時の姿勢(defaultPoses)から求める。腰の親〜ルートの間のノードは動かない前提。
        /// </summary>
        private Vector3 GetHipsForwardAxis(Transform modelRoot, Transform modelHips)
        {
            if (defaultPoses == null || defaultPoses.TryGetValue(HumanBodyBones.Hips, out var restHips) == false || modelHips.parent == null)
            {
                return Vector3.forward;
            }
            var restHipsInRoot = Quaternion.Inverse(modelRoot.rotation) * modelHips.parent.rotation * restHips.rotation;
            return Quaternion.Inverse(restHipsInRoot) * Vector3.forward;
        }

        /// <summary>方向ベクトルの水平方向(ヨー)の角度。真上・真下を向いている場合は0</summary>
        private static float GetYaw(Vector3 direction)
        {
            if (direction.x * direction.x + direction.z * direction.z < 0.0001f) return 0f;
            return Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
        }

        /// <summary>テスト用: 「その場で再生」の基準姿勢の計算(CalculateInPlaceReference)をそのまま呼ぶ</summary>
        internal static Pose Test_CalculateInPlaceReference(Transform cloneRoot, Transform cloneHips, Transform modelRoot, Transform modelHips, Vector3 hipsForwardAxis)
            => CalculateInPlaceReference(cloneRoot, cloneHips, modelRoot, modelHips, hipsForwardAxis);

        private bool IsDefaultPose(VirtualAvatar virtualAvatar, HumanBodyBones bone, Transform cloneBone)
        {
            if (cloneBone == null) return true;
            if (virtualAvatar.GetPoseChanged(bone) == true)
            {
                // 過去に変動していたら現在の値に関わらずデフォルトじゃない扱い
                return false;
            }
            var pose = defaultPoses[bone];
            bool isDefault = ((cloneBone.localRotation == pose.rotation && cloneBone.localPosition == pose.position) ||
                              (cloneBone.localRotation == Quaternion.identity && cloneBone.localPosition == Vector3.zero));
            if (isDefault == false)
            {
                // ボーンの変動を見つけたとき、デフォルトじゃない扱いする
                virtualAvatar.SetPoseChanged(bone);
            }
            return isDefault;
        }
    }    
}
