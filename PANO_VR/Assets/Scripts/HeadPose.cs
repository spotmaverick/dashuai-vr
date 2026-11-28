using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace Pano
{
    /// <summary>
    /// 头显姿态驱动。替代 Unity 自带的 TrackedPoseDriver。
    ///
    /// 为什么不用 TrackedPoseDriver（实机踩过）：它把 TrackedPose.Center 写死映射到
    /// XRNode.CenterEye，拿不到该节点时返回 NoData，**整帧一个字节都不写给相机**。
    /// PICO 的 Legacy XR 输入子系统在 G2 上只上报 XRNode.Head，于是相机永远停在初始朝向 ——
    /// 全景会被钉在脸上：转头画面不动，看哪儿都是同一块画面，几分钟就想吐。
    ///
    /// 这里按 CenterEye → Head → 左右眼 依次找，谁能给出旋转就用谁。3DoF 只取旋转：
    /// 位置恒为 0，写进去只会把相机拽回世界原点。
    ///
    /// 【姿态一帧只写一次，而且只写在一个地方 —— 「转头有残留」的根因之三】
    /// 上一版在 OnBeforeRender() 里又调了一次 Apply()。MultiPass 下这个回调是
    /// **每只眼各来一次**的，于是姿态被写了两次：
    ///   · 第一次写在渲染循环已经启动之后，Unity 本帧的相机姿态早已锁定，
    ///     这次写入实际只对下一帧生效 —— 画面永远比头慢一帧，快速转头就是一层拖影；
    ///   · 若第一次写入恰好被第二只眼取用，两眼朝向就差了零点几度，重影撕不开。
    /// 现在只有 LateUpdate 写一次。[DefaultExecutionOrder(32000)] 保证它排在所有
    /// LateUpdate 的最后、紧接着就是渲染，既拿到本帧最新的预测姿态，又不会写两遍。
    /// </summary>
    [DefaultExecutionOrder(32000)]      // 本帧最后一次写相机，别被别的脚本盖掉
    public class HeadPose : MonoBehaviour
    {
        /// <summary>实际生效的节点名，诊断行直接显示，一眼看出姿态有没有进来。</summary>
        public static string Source = "-";
        public static int Nodes;
        public static Vector3 Euler;

        /// <summary>
        /// 最近一次把姿态写进相机的帧号（-1 = 还从没写过）。
        ///
        /// 【为什么必须对外暴露这个】
        /// 从系统播放器返回时，OnApplicationFocus 回调跑在 Update 之前，
        /// 那一刻 cam.transform 里的旋转还是**挂起前**那一帧的旧值 ——
        /// 用户在播放器里转了 180°，相机却还以为自己在原方向。
        /// 谁要拿「当前视线」做一次性摆放（比如把画布摆到视野正中），
        /// 必须先确认本帧姿态已经落进相机，否则摆的是上一次的视线。
        /// </summary>
        public static int AppliedFrame = -1;

        /// <summary>本帧的姿态是否已经写进相机。</summary>
        public static bool Fresh { get { return AppliedFrame == Time.frameCount; } }

        static readonly XRNode[] Candidates =
        {
            XRNode.CenterEye, XRNode.Head, XRNode.LeftEye, XRNode.RightEye,
        };

        readonly List<XRNodeState> _states = new List<XRNodeState>(16);
        bool _tracking;
        int _frame = -1;

        // 原生姿态 vs Unity 姿态的自动判定
        bool _poseCalDone;
        bool _useNative;
        int _poseCalFrames;
        float _poseCalSum;
        Quaternion _rot;
        bool _hasRot;

        // 只在这里写，绝不放到 OnBeforeRender：那里每只眼调一次，写两次就是延迟一帧 + 两眼不一致。
        void LateUpdate() { Apply(); }

        void Apply()
        {
            if (!enabled) return;
            if (!_tracking && !XRInput.Active) return;

            Sample();
            if (_hasRot)
            {
                transform.localRotation = _rot;
                AppliedFrame = Time.frameCount;
            }
        }

        /// <summary>
        /// 强制采一次最新姿态并立刻写进相机，不等本帧的 LateUpdate。
        ///
        /// 给「回到画布要按当前视线摆画布」这类一次性动作调用 —— 那些动作发生在
        /// OnApplicationFocus 里，比 LateUpdate 早整整一帧。不在这里补采，
        /// 拿到的就是挂起前的旧姿态（用户转头 180° 回来，画布会摆到背后去）。
        /// 返回 true 表示姿态已经可用了。
        /// </summary>
        public bool SampleNow()
        {
            if (!enabled) return false;
            _frame = -1;          // 拆掉本帧缓存，强制重采
            Apply();
            return _hasRot && AppliedFrame == Time.frameCount;
        }

        void Sample()
        {
            if (_frame == Time.frameCount) return;
            _frame = Time.frameCount;
            _hasRot = false;

            // ---- 路 1：PICO 原生传感器（和系统播放器同一条路径）
            Quaternion native;
            bool hasNative = TryNative(out native);

            // ---- 路 2：Unity XR 输入子系统（历史实现）
            Quaternion unity;
            bool hasUnity = TryUnity(out unity);

            // 【两路方向是否一致 —— 头 40 帧自动判定，不靠猜】
            //
            // 原生接口给的是 PICO 传感器**预测到显示时刻**的姿态，Unity 的 InputTracking
            // 走的是另一条更新链路，两者坐标系也可能不同（左右手 / 轴序）。
            // 直接切换风险太大：方向错一眼就能看出来，但那时已经出包了。
            // 所以前 40 帧同时读两路、累计夹角：
            //   · 夹角很小 → 坐标系一致，用原生（预测姿态，更跟手）
            //   · 夹角很大 → 坐标系不同，继续用 Unity，绝不冒险
            // 阈值取 5°：坐标系完全一致时静止差应小于 1°，5° 已经能容忍预测带来的动态偏差，
            // 又能挡住任何系统性轴偏。
            if (!_poseCalDone && hasNative && hasUnity)
            {
                _poseCalSum += Quaternion.Angle(native, unity);
                _poseCalFrames++;
                if (_poseCalFrames >= 40)
                {
                    _poseCalDone = true;
                    float avg = _poseCalSum / _poseCalFrames;
                    _useNative = avg < 5f;
                    Debug.Log("[Pano] POSE 校准 · 两路平均差 " + avg.ToString("0.0") + "° → "
                              + (_useNative ? "改用原生预测姿态（更跟手）" : "保持 Unity 姿态（坐标系不同）"));
                }
            }

            if (hasNative && (_useNative || !hasUnity))
            {
                _rot = native;
                _hasRot = true;
                _tracking = true;
                Euler = native.eulerAngles;
                Source = "native";
                return;
            }

            if (hasUnity)
            {
                _rot = unity;
                _hasRot = true;
                _tracking = true;
                Euler = unity.eulerAngles;
                return;
            }

            if (!hasNative) Source = "none/" + Nodes;
        }

        /// <summary>
        /// PICO 原生主传感器姿态。返回的四元数是传感器直出、已做显示时刻预测的，
        /// 也就是系统全景播放器用的那一份 —— 这是「原生应用更跟手」的技术来源。
        /// </summary>
        static bool TryNative(out Quaternion q)
        {
            q = Quaternion.identity;
            try
            {
                float x = 0f, y = 0f, z = 0f, w = 0f;
                float px = 0f, py = 0f, pz = 0f, vfov = 0f, hfov = 0f;
                int view = 0;
                Unity.XR.PXR.PXR_Plugin.Sensor.UPxr_GetMainSensorState(
                    ref x, ref y, ref z, ref w, ref px, ref py, ref pz, ref vfov, ref hfov, ref view);

                // 归一化校验：拿不到数据时四个分量通常是 0，直接 reject
                float n = x * x + y * y + z * z + w * w;
                if (n < 0.25f || n > 4f) return false;

                q = new Quaternion(x, y, z, w).normalized;
                return true;
            }
            catch (System.Exception) { return false; }
        }

        /// <summary>Unity XR 输入子系统里的头部旋转，按 CenterEye → Head → 左右眼找。</summary>
        bool TryUnity(out Quaternion q)
        {
            q = Quaternion.identity;

            _states.Clear();
            try { InputTracking.GetNodeStates(_states); }
            catch (System.Exception) { return false; }

            Nodes = _states.Count;
            if (Nodes == 0) return false;

            for (int c = 0; c < Candidates.Length; c++)
            {
                var want = Candidates[c];
                for (int i = 0; i < _states.Count; i++)
                {
                    if (_states[i].nodeType != want) continue;

                    Quaternion r;
                    if (!_states[i].TryGetRotation(out r)) continue;

                    q = r;
                    Source = want.ToString();
                    return true;
                }
            }

            Source = "none/" + Nodes;
            return false;
        }
    }
}
