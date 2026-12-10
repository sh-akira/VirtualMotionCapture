using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace VMC.Tests
{
    /// <summary>
    /// 体(腰やモデルのルート)の水平位置と向き(ヨー)を比較するための値。
    /// 体ごとの移動・回転を扱うシナリオ(MotionRecordRootMotion / MotionPlaybackRoot)で使う。
    /// </summary>
    public readonly struct VMCTestBodyPose
    {
        public readonly Vector3 Position;
        public readonly Quaternion Rotation;

        public VMCTestBodyPose(Vector3 position, Quaternion rotation)
        {
            Position = position;
            Rotation = rotation;
        }

        public VMCTestBodyPose(Transform transform) : this(transform.position, transform.rotation) { }

        public float Yaw
        {
            get
            {
                var forward = Rotation * Vector3.forward;
                return Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            }
        }

        public float HorizontalDistanceTo(VMCTestBodyPose other)
        {
            var d = other.Position - Position;
            d.y = 0f;
            return d.magnitude;
        }

        public float YawDeltaTo(VMCTestBodyPose other) => Mathf.DeltaAngle(Yaw, other.Yaw);

        public override string ToString() => $"位置({Position.x:F2}, {Position.z:F2}) 向き{Yaw:F1}度";
    }

    /// <summary>トラッカー一式を体ごと動かすための補助</summary>
    public static class VMCTestRigMotion
    {
        /// <summary>トラッカー一式を、pivotを中心にY軸回転させてから平行移動する</summary>
        public static IEnumerable<VMCTestTrackerRig.Entry> MoveRig(IEnumerable<VMCTestTrackerRig.Entry> rig, Vector3 pivot, Vector3 move, float turnDegrees)
        {
            var turn = Quaternion.Euler(0f, turnDegrees, 0f);
            pivot.y = 0f;
            foreach (var entry in rig)
            {
                yield return new VMCTestTrackerRig.Entry
                {
                    Name = entry.Name,
                    DeviceClass = entry.DeviceClass,
                    Position = pivot + turn * (entry.Position - pivot) + move,
                    Rotation = turn * entry.Rotation,
                };
            }
        }

        /// <summary>
        /// トラッカー一式を (fromMove, fromTurn) から (toMove, toTurn) へ少しずつ動かし、その位置でしばらく保持する。
        /// 一度に動かすとトラッキングの飛びに見えるので、moveFrames かけて補間する。
        /// </summary>
        public static IEnumerator MoveGradually(VMCTestContext context, ExternalReceiverForVMC receiver,
            IEnumerable<VMCTestTrackerRig.Entry> rig, Vector3 pivot,
            Vector3 fromMove, float fromTurn, Vector3 toMove, float toTurn,
            int moveFrames = 90, int holdFrames = 30)
        {
            for (int i = 1; i <= moveFrames; i++)
            {
                var t = (float)i / moveFrames;
                context.InjectTrackerRig(receiver, MoveRig(rig, pivot, Vector3.Lerp(fromMove, toMove, t), Mathf.Lerp(fromTurn, toTurn, t)));
                yield return context.Step(1);
            }
            var finalRig = new List<VMCTestTrackerRig.Entry>(MoveRig(rig, pivot, toMove, toTurn));
            for (int i = 0; i < holdFrames; i++)
            {
                context.InjectTrackerRig(receiver, finalRig);
                yield return context.Step(1);
            }
        }
    }
}
