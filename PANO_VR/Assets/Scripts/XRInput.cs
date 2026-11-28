using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.XR;

namespace Pano
{
    /// <summary>
    /// 输入桥接。有头显时走 XR 输入子系统（PICO Legacy SDK 把 G2 遥控器注册成标准 XR 设备），
    /// 编辑器里退化成键盘，上层逻辑不分叉。
    ///
    /// 五条来自实机的约束（照抄 PICO-G2-DEV-ENV 手册，换项目同样成立）：
    ///   1. G2 遥控器只有触摸板（摇杆+按键一体）、扳机、菜单键三类输入；
    ///   2. 触摸板「按下」绝不能绑动作 —— 推杆时手指必然会压到它，一推就触发；
    ///      本项目把它绑成「切画质」，所以额外加了「杆必须回中」的前置条件；
    ///   3. 按键要用 UnityEngine.XR.InputDevices + CommonUsages 读，PXR_Input 只给手性和电量；
    ///   4. TryGetFeatureValue 没有泛型重载，bool / Vector2 只能各写一份；
    ///   5. 手柄只报姿态、位置恒在脚下（3DoF 没有位移），所以射线只能
    ///      「从头部出发、朝手柄指的方向走」，不能从手柄位置出发。
    ///
    /// 【关于「指向轴」—— 这一块是三轮实机反馈换来的】
    /// G2 这根遥控器只有一根杆身轴线，理论上「指向」就是它；但固件把遥控器
    /// 挂在哪根局部轴上，没有文档保证。三轮反馈分别是：
    ///   v1.2 用 +Z 再翻 y → 用户说「上下方向是反的」
    ///   v1.3 用 +Z 不翻   → 用户说「方向线实际成 90 度」
    ///   v1.8 六轴投票     → 用户说「遥感方向也不正常」
    /// 三次都靠猜，第三次更糟：投票在 20 帧后就草率定案，用户还没把手柄举起来
    /// 就把一个错的轴锁死了。
    ///
    /// 所以这一版改成「自动校准只给建议，用户能自己改」：
    ///   · 投票要求更高的置信度（平均点积 ≥ 0.70，且比次优高 ≥ 0.12），不够就继续等；
    ///   · 长按触摸板 0.8 秒循环切换 6 根候选轴 + 一个「视线」档，屏幕上实时显示当前轴；
    ///   · 选好的轴写进文件，下次启动直接沿用；
    ///   · 六根轴的实时点积全部打在状态行上 —— 头显里没有 logcat，
    ///     这是唯一能反推「哪根轴是哪根轴」的办法。
    /// </summary>
    public static class XRInput
    {
        static int evalFrame = -1;
        static Vector2 stick;
        static bool triggerDown, menuDown, padDown, padHeld;
        static bool menuHeld;               // 菜单键当前是否按住（长按动作用）
        static bool prevTrigger, prevMenu, prevPad;

        // ---- 手柄朝向（射线用）
        static bool ptrReady;
        static Vector3 ptrDir = Vector3.forward;
        static string hand = "-";
        static string devName = "-";

        /// <summary>
        /// 「指向」是手柄局部坐标系的哪根轴。六根候选 + 一个「视线」兜底档。
        /// 名称必须和顺序一一对应，否则状态行显示的轴名是错的，上机判读会被带偏。
        /// </summary>
        static readonly Vector3[] Axes =
        {
            Vector3.up, Vector3.back, Vector3.right,
            Vector3.down, Vector3.forward, Vector3.left,
        };
        static readonly string[] AxisName = { "+Y", "-Z", "+X", "-Y", "+Z", "-X" };

        /// <summary>「视线」档：不看手柄，光标跟着头走。手指仍然靠触摸板选。</summary>
        public const int GazeAxis = 6;

        static int axis = 0;                     // 当前用的轴
        static bool axisManual;                 // 用户手动锁定的，不再被自动校准覆盖

        /// <summary>
        /// 校准用的累计分（决定选哪根轴）。
        /// 失败时不清零（保留数据供判读）；下一轮重新累积时从这里接着数。
        /// </summary>
        static readonly float[] calSum = new float[6];
        static int calSumN, calTry;

        /// <summary>
        /// 实时点积分（给人看的）：当前姿态下，每根候选轴与「相机前向」的夹角余弦。
        /// 指向哪根轴，哪根的分就最高 —— 这就是选轴面板里显示的数字。
        /// 用指数平滑，避免手抖让数字乱跳。
        /// </summary>
        static readonly float[] liveScore = new float[6];
        static bool liveValid;

        static float calStart = -1f;
        static bool calDone;
        static bool calArmed;
        static bool prefLoaded;

        static bool XrActive
        {
            get { return XRSettings.isDeviceActive || !string.IsNullOrEmpty(XRSettings.loadedDeviceName); }
        }

        static bool Button(InputDevice d, InputFeatureUsage<bool> usage)
        {
            // InputDevice 是结构体，不是类：取不到时是默认实例，用 isValid 判断
            if (!d.isValid) return false;
            bool v;
            return d.TryGetFeatureValue(usage, out v) && v;
        }

        /// <summary>设备上到底有没有这个特性（不管当前按没按下）。</summary>
        static bool HasFeature(InputDevice d, InputFeatureUsage<bool> usage)
        {
            if (!d.isValid) return false;
            bool v;
            return d.TryGetFeatureValue(usage, out v);
        }

        // ------------------------------------------------------------ 设备发现

        static readonly List<InputDevice> _ctrls = new List<InputDevice>(4);
        static readonly List<InputDevice> _allDevices = new List<InputDevice>(16);

        /// <summary>
        /// 找出所有能用的手柄。
        ///
        /// 【为什么要兜底遍历】
        /// 实机诊断里右手柄始终是 `R:-`（取不到），只有 `L:PicoXR Controller-Left`。
        /// 也就是说这台固件**只把遥控器注册成了左手设备** —— 用户明明拿在右手。
        /// 只认 XRNode.RightHand 的话，这台机器上等于没有手柄。
        /// 所以：先按手性取，取不到就遍历全部设备，谁报了 deviceRotation 谁就是它。
        /// </summary>
        static void RefreshDevices()
        {
            _ctrls.Clear();

            var d = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            if (d.isValid) _ctrls.Add(d);
            d = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            if (d.isValid) _ctrls.Add(d);
            if (_ctrls.Count > 0) return;

            // Unity 2020.3 的 GetDevices 必须传一个 List（无参重载是 2021.2 才加的），
            // 所以这里复用同一个 List，别每帧 new 一个。
            InputDevices.GetDevices(_allDevices);
            for (int i = 0; i < _allDevices.Count; i++)
            {
                var dev = _allDevices[i];
                if (!dev.isValid) continue;
                Quaternion q;
                if (!dev.TryGetFeatureValue(CommonUsages.deviceRotation, out q)) continue;
                _ctrls.Add(dev);
            }
        }

        static InputDevice DeviceAt(XRNode node)
        {
            return InputDevices.GetDeviceAtXRNode(node);
        }

        static bool Button(XRNode node, InputFeatureUsage<bool> usage)
        {
            var d = DeviceAt(node);
            return d.isValid && Button(d, usage);
        }

        static bool HasFeature(XRNode node, InputFeatureUsage<bool> usage)
        {
            var d = DeviceAt(node);
            return d.isValid && HasFeature(d, usage);
        }

        // ------------------------------------------------------------ 特性读取

        /// <summary>
        /// 这台固件支持哪些键，压成一小串贴在状态行上。
        /// 头显里看不到 logcat，「触摸板按下没反应」这种问题时，先看这串字母。
        /// </summary>
        public static string Keys
        {
            get
            {
                Evaluate();
                var sb = new StringBuilder();
                for (int i = 0; i < _ctrls.Count; i++)
                {
                    var device = _ctrls[i];
                    if (!device.isValid) continue;
                    if (sb.Length > 0) sb.Append('/');
                    Append(device, CommonUsages.triggerButton, "trig", sb);
                    Append(device, CommonUsages.menuButton, "menu", sb);
                    Append(device, CommonUsages.primary2DAxisClick, "pad", sb);
                    Append(device, CommonUsages.primaryButton, "btn1", sb);
                    Append(device, CommonUsages.secondaryButton, "btn2", sb);
                    Append(device, CommonUsages.primary2DAxis, "axis", sb);
                    Append(device, CommonUsages.deviceRotation, "rot", sb);
                }
                return sb.Length == 0 ? "-" : sb.ToString();
            }
        }

        /// <summary>
        /// 每个按键**当前的实时状态**（0/1），贴在诊断行上。
        ///
        /// 【为什么需要它 —— 别再靠猜】
        /// 这台固件只把遥控器注册成 `L:PicoXR Controller-Left`，
        /// 特性列表是 `[trig,menu,axis,pad,btn1,rot]`。
        /// 但 Unity 的 CommonUsages 是按名字映射的，PICO 的 `btn1` 到底落到
        /// primaryButton 还是 secondaryButton、`primary2DAxisClick` 会不会常亮，
        /// 光看特性列表判断不出来 —— 之前就是因为「pad 状态恒为 true」
        /// 导致长按手势被误触发，自动打开导入面板 → 读剪贴板 → 进程崩溃。
        ///
        /// 所以让用户按一下各个键，直接看这串数字的变化，一次就把映射搞清楚。
        /// 格式：trig=1 menu=0 p0=0 s0=0 p2d=1 grip=0 ax=(0.12,-0.30)
        /// </summary>
        public static string Buttons
        {
            get
            {
                Evaluate();
                var sb = new StringBuilder(96);
                InputDevice d = _ctrls.Count > 0 ? _ctrls[0] : default(InputDevice);
                if (!d.isValid) return "无手柄";

                sb.Append("trig=").Append(Bit(d, CommonUsages.triggerButton));
                sb.Append(" menu=").Append(Bit(d, CommonUsages.menuButton));
                sb.Append(" p0=").Append(Bit(d, CommonUsages.primaryButton));
                sb.Append(" s0=").Append(Bit(d, CommonUsages.secondaryButton));
                sb.Append(" p2d=").Append(Bit(d, CommonUsages.primary2DAxisClick));
                sb.Append(" grip=").Append(Bit(d, CommonUsages.gripButton));
                sb.Append(" ax=(").Append(stick.x.ToString("0.00")).Append(',')
                  .Append(stick.y.ToString("0.00")).Append(')');
                return sb.ToString();
            }
        }

        /// <summary>读一个按键的当前状态，没有这个特性就报 -1（区别于「有但没按」的 0）。</summary>
        static string Bit(InputDevice d, InputFeatureUsage<bool> usage)
        {
            bool v;
            if (!d.isValid || !d.TryGetFeatureValue(usage, out v)) return "-1";
            return v ? "1" : "0";
        }

        static Vector2 AxisOf(InputDevice d)
        {
            Vector2 v;
            if (d.isValid && d.TryGetFeatureValue(CommonUsages.primary2DAxis, out v)) return v;
            return Vector2.zero;
        }

        static Vector2 Axis(XRNode node)
        {
            return AxisOf(DeviceAt(node));
        }

        static void Evaluate()
        {
            int frame = Time.frameCount;
            if (frame == evalFrame) return;
            evalFrame = frame;

            LoadAxis();

            bool trigger = false, menu = false, pad = false;

            if (XrActive)
            {
                // 设备列表每帧都刷一次太浪费（GetDevices 会分配 List）。
                // 只在空了的时候重找，找到就一直用着。
                if (_ctrls.Count == 0) RefreshDevices();

                // 两只手都读，不假设主手是哪只
                Vector2 r = Axis(XRNode.RightHand);
                Vector2 l = Axis(XRNode.LeftHand);
                if (r.sqrMagnitude == 0f && l.sqrMagnitude == 0f)
                {
                    // 兜底：按手性读不到就从设备列表里挑幅度最大的那个
                    Vector2 best = Vector2.zero;
                    for (int i = 0; i < _ctrls.Count; i++)
                    {
                        Vector2 v = AxisOf(_ctrls[i]);
                        if (v.sqrMagnitude > best.sqrMagnitude) best = v;
                    }
                    stick = best;
                }
                else
                {
                    stick = r.sqrMagnitude > l.sqrMagnitude ? r : l;
                }

                trigger = Button(XRNode.RightHand, CommonUsages.triggerButton)
                          || Button(XRNode.LeftHand, CommonUsages.triggerButton);
                if (!trigger)
                    for (int i = 0; i < _ctrls.Count; i++)
                        if (Button(_ctrls[i], CommonUsages.triggerButton)) { trigger = true; break; }

                // 触摸板按下（切画质）优先用「触摸板点击」，这是它的本名。
                bool padClick = HasFeature(XRNode.RightHand, CommonUsages.primary2DAxisClick)
                                || HasFeature(XRNode.LeftHand, CommonUsages.primary2DAxisClick);
                pad = padClick
                      ? (Button(XRNode.RightHand, CommonUsages.primary2DAxisClick)
                         || Button(XRNode.LeftHand, CommonUsages.primary2DAxisClick))
                      : (Button(XRNode.RightHand, CommonUsages.primaryButton)
                         || Button(XRNode.LeftHand, CommonUsages.primaryButton));
                if (!pad)
                    for (int i = 0; i < _ctrls.Count; i++)
                    {
                        // 【这里不能把 primaryButton 混进来】
                        // PICO 的 primaryButton 映射到遥控器侧键（btn1），不是触摸板。
                        // 混进来的话，按侧键会被当成「按住触摸板」，0.8 秒后触发长按，
                        // 自动打开导入面板 —— 之前就是这么把 App 弄崩的。
                        bool v = Button(_ctrls[i], CommonUsages.primary2DAxisClick);
                        if (v) { pad = true; break; }
                    }

                // 菜单键：有 menuButton 就只用它，别再把 primaryButton 也算进来 ——
                // 那会跟「触摸板按下」抢同一个键：想切画质结果退回列表。
                bool hasMenu = HasFeature(XRNode.RightHand, CommonUsages.menuButton)
                               || HasFeature(XRNode.LeftHand, CommonUsages.menuButton);
                menu = Button(XRNode.RightHand, CommonUsages.menuButton)
                       || Button(XRNode.LeftHand, CommonUsages.menuButton)
                       || Button(XRNode.RightHand, CommonUsages.secondaryButton)
                       || Button(XRNode.LeftHand, CommonUsages.secondaryButton);
                if (!hasMenu && !padClick)
                    menu = menu || Button(XRNode.RightHand, CommonUsages.primaryButton)
                                || Button(XRNode.LeftHand, CommonUsages.primaryButton);

                SampleHand();
            }
            else
            {
                float h = 0f, v = 0f;
                if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) h += 1f;
                if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) h -= 1f;
                if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow)) v += 1f;
                if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow)) v -= 1f;
                stick = new Vector2(h, v);

                trigger = Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.Space);
                menu = Input.GetKey(KeyCode.Escape) || Input.GetKey(KeyCode.M);
                pad = Input.GetKey(KeyCode.F);
            }

            triggerDown = trigger && !prevTrigger;
            menuDown = menu && !prevMenu;
            padDown = pad && !prevPad;
            padHeld = pad;
            menuHeld = menu;
            prevTrigger = trigger;
            prevMenu = menu;
            prevPad = pad;
        }

        // ------------------------------------------------------------ 手柄朝向

        /// <summary>
        /// 采手柄姿态并算出「指向」。三点：
        ///   · 从设备列表里挑「转得最开」的那只（拿着的那只一定是转过来的）；
        ///   · 指向轴取 <see cref="Axes"/> 里当前选中的那根；
        ///   · 姿态本身直接用，不做任何分量翻转 —— deviceRotation 与 Unity 是同一套约定
        ///     （左手系、+Z 前、+Y 上）。上一版把 y 取反，实机就是「手往上抬、光标往下走」。
        /// </summary>
        static void SampleHand()
        {
            Quaternion best = Quaternion.identity;
            float bestAngle = -1f;
            string bestName = "-";
            string bestDev = "-";

            // 先按手性找（这样状态行能显示到底是哪只手被识别了）
            Probe(XRNode.RightHand, "R", ref best, ref bestAngle, ref bestName, ref bestDev);
            Probe(XRNode.LeftHand, "L", ref best, ref bestAngle, ref bestName, ref bestDev);

            // 再扫设备列表。实机上右手柄在 XRNode 上取不到，只在设备列表里。
            for (int i = 0; i < _ctrls.Count; i++)
            {
                var dev = _ctrls[i];
                if (!dev.isValid) continue;
                Quaternion q;
                if (!dev.TryGetFeatureValue(CommonUsages.deviceRotation, out q)) continue;
                float a = Quaternion.Angle(Quaternion.identity, q);
                if (a <= bestAngle) continue;
                best = q;
                bestAngle = a;
                bestName = dev.name.Contains("Left") ? "L" : (dev.name.Contains("Right") ? "R" : "C");
                bestDev = dev.name;
            }

            // 有些固件不在 InputDevice 上暴露 deviceRotation，只在 InputTracking 的节点里报。
            // 两条路都试，谁的旋转更「转过来了」就用谁。
            if (bestAngle < 0f) ProbeNodes(ref best, ref bestAngle, ref bestName, ref bestDev);

            if (bestAngle < 0f)
            {
                ptrReady = false;
                hand = "off";
                devName = "-";
                return;
            }

            ptrReady = true;
            hand = bestName;
            devName = bestDev;

            // 实时点积：不管校准有没有在跑，都持续更新。
            // 这是选轴面板显示的数字 —— 用户把手柄对着想点的卡片，
            // 哪根轴的分最高就选哪根，不用盲试。
            SampleLive(best);

            if (!axisManual) Calibrate(best);   // 可能改掉 axis

            if (axis == GazeAxis)
            {
                var cam0 = Camera.main;
                ptrDir = cam0 != null ? cam0.transform.forward : Vector3.forward;
                return;
            }

            Vector3 d = best * Axes[axis];
            if (d.sqrMagnitude < 1e-4f) return;
            ptrDir = d.normalized;
        }

        static void Probe(XRNode node, string label, ref Quaternion best, ref float bestAngle,
                          ref string bestName, ref string bestDev)
        {
            var d = DeviceAt(node);
            if (d == null) return;
            Quaternion q;
            if (!d.TryGetFeatureValue(CommonUsages.deviceRotation, out q)) return;

            float a = Quaternion.Angle(Quaternion.identity, q);
            if (a <= bestAngle) return;
            best = q;
            bestAngle = a;
            bestName = label;
            bestDev = d.name;
        }

        static readonly List<XRNodeState> _states = new List<XRNodeState>(16);

        static void ProbeNodes(ref Quaternion best, ref float bestAngle, ref string bestName, ref string bestDev)
        {
            _states.Clear();
            try { InputTracking.GetNodeStates(_states); }
            catch (System.Exception) { return; }

            for (int i = 0; i < _states.Count; i++)
            {
                var node = _states[i].nodeType;
                if (node != XRNode.RightHand && node != XRNode.LeftHand) continue;

                Quaternion q;
                if (!_states[i].TryGetRotation(out q)) continue;

                float a = Quaternion.Angle(Quaternion.identity, q);
                if (a <= bestAngle) continue;
                best = q;
                bestAngle = a;
                bestName = node == XRNode.RightHand ? "R" : "L";
                bestDev = "node";
            }
        }

        /// <summary>
        /// 画廊出来的那一刻再开始校准。启动阶段用户还盯着载入条，手柄可能扔在腿上，
        /// 那时候测出来的朝向没有意义 —— 校准错了比不校准更糟。
        /// </summary>
        public static void ArmCalibration()
        {
            if (axisManual) { calDone = true; return; }
            calArmed = true;
            calDone = false;
            calStart = Time.unscaledTime;
            calTry = 0;
            calSumN = 0;
            for (int i = 0; i < calSum.Length; i++) calSum[i] = 0f;
        }

        /// <summary>
        /// 实时点积采样：每根候选轴与相机前向的夹角余弦，用指数平滑。
        ///
        /// 【为什么必须独立于校准】
        /// 校准是一次性的：成功了就把 axis 定死、之后不再投票。
        /// 但用户随时可能想确认「现在这根轴对不对」—— 手换了姿势、
        /// 或者干脆想换一根。没有实时数据就只能盲切，而盲切是这一版
        /// 之前「遥感方向不正常」的真正帮凶：用户连哪根轴最接近都看不到。
        ///
        /// 平滑系数 0.15：约 10 帧的窗口（60fps 下 0.17 秒），
        /// 手抖不会让数字乱跳，但转动手柄时又跟得上。
        /// </summary>
        static void SampleLive(Quaternion q)
        {
            var cam = Camera.main;
            if (cam == null) return;

            Vector3 f = cam.transform.forward;
            for (int i = 0; i < Axes.Length; i++)
            {
                Vector3 a = q * Axes[i];
                float d = a.sqrMagnitude < 1e-4f ? 0f : Vector3.Dot(a.normalized, f);
                liveScore[i] = liveValid ? Mathf.Lerp(liveScore[i], d, 0.15f) : d;
            }
            liveValid = true;
        }

        /// <summary>
        /// 给六根候选轴投票：人举着手柄时，会把「指向」对着眼前要看的东西，
        /// 所以与世界前向点积最大的那根轴就是指向轴。
        ///
        /// 【这一版比上一版严在哪】
        /// 上一版是「采够 20 帧就定案，平均点积 ≥ 0.55 就算过」。两个问题：
        ///   ① 20 帧在 60fps 下只有 0.33 秒，用户根本来不及把手柄举起来，
        ///      那一瞬间的随机姿态就被当成了结论；
        ///   ② 0.55 的阈值太松：手柄随便歪一下也能过。
        /// 现在改成：至少 30 个样本、窗口 3 秒、阈值 0.70，而且必须比次优高出 0.12，
        /// 否则就重开一轮（最多 4 轮）。定不下来就保留 +Y 的先验，并提示用户可以长按触摸板手选。
        ///
        /// 【这一版还改了什么】
        /// 校准失败时**保留累计分不清零**，并且这一版把「实时点积」独立出来了
        /// （见 <see cref="SampleLive"/>）：上一版每轮失败就把 axisScore 清空，
        /// 结果诊断行里「轴」永远是空的 —— 上机连「到底哪根轴最接近」都判断不了，
        /// 只能盲试。有了可视化的选轴面板（见 PanoApp.OpenAxisPicker），
        /// 实时点积直接显示在屏幕上，用户自己一眼就能选出对的那根。
        /// </summary>
        static void Calibrate(Quaternion q)
        {
            if (!calArmed || calDone || axisManual) return;

            var cam = Camera.main;
            if (cam == null) return;

            Vector3 f = cam.transform.forward;

            for (int i = 0; i < Axes.Length; i++)
            {
                Vector3 a = q * Axes[i];
                if (a.sqrMagnitude < 1e-4f) continue;
                calSum[i] += Vector3.Dot(a.normalized, f);
            }
            calSumN++;

            bool enough = calSumN >= 30;
            bool timeout = Time.unscaledTime - calStart > 3f;
            if (!enough && !timeout) return;

            int pick = 0;
            float pickAvg = -2f, secondAvg = -2f;
            for (int i = 0; i < Axes.Length; i++)
            {
                float avg = calSum[i] / Mathf.Max(calSumN, 1);
                if (avg > pickAvg) { secondAvg = pickAvg; pickAvg = avg; pick = i; }
                else if (avg > secondAvg) secondAvg = avg;
            }

            if (pickAvg >= 0.70f && pickAvg - secondAvg >= 0.12f)
            {
                axis = pick;
                calDone = true;

                // 【自动校准也必须落盘 —— 这是「上一版还好好的，这一版指向变了」的根因】
                // 以前只有手动选轴才 SaveAxis()，自动校准只在内存里生效。
                // 于是每次冷启动 LoadAxis() 找不到文件 → 重新校准 → 手柄摆放角度不同，
                // 选出来的轴就可能从 +Z 变成 -X 之类，用户感知就是「指向突然变了」。
                //
                // 只在**高置信度**时保存：点积够大、且和第二名拉得够开。
                // 阈值放 0.80/0.15 是因为历史上正常指向的点积在 0.84~0.99；
                // 手柄扔在腿上那种半吊子校准（0.7 左右）不固化，下次还会重来，
                // 避免把错误轴永久钉死（这个坑已经踩过一次）。
                if (pickAvg >= 0.80f && pickAvg - secondAvg >= 0.15f)
                {
                    SaveAxis();
                    Debug.Log("[Pano] 手柄指向轴 = " + AxisName[axis] + "（平均点积 "
                              + pickAvg.ToString("0.00") + "，已固化）");
                }
                else
                {
                    Debug.Log("[Pano] 手柄指向轴 = " + AxisName[axis] + "（平均点积 "
                              + pickAvg.ToString("0.00") + "，置信度不足，不固化）");
                }
                return;
            }

            // 没投出来：这 3 秒手柄压根没朝前（放在腿上、指着地面），换一轮再来。
            calTry++;
            calStart = Time.unscaledTime;

            if (calTry >= 4)
            {
                calDone = true;
                Debug.Log("[Pano] 手柄指向轴未校准，沿用 " + AxisName[axis]
                    + "（点积 " + pickAvg.ToString("0.00") + "）· 短按触摸板可手选");
            }
        }

        // ------------------------------------------------------------ 轴切换

        /// <summary>
        /// 循环切换指向轴。用户自己试出来的最准 —— 自动投票只是建议。
        /// 切换后写进文件，下次启动沿用。
        /// </summary>
        public static string CyclePointerAxis()
        {
            axis = (axis + 1) % (Axes.Length + 1);
            axisManual = true;
            calDone = true;
            SaveAxis();
            return AxisLabel();
        }

        /// <summary>当前轴的名字（给屏幕提示用）。</summary>
        public static string AxisLabel()
        {
            return axis == GazeAxis ? "视线" : AxisName[axis];
        }

        static string AxisPrefPath()
        {
            return System.IO.Path.Combine(Application.persistentDataPath, "pointer_axis.txt");
        }

        static void SaveAxis()
        {
            try { System.IO.File.WriteAllText(AxisPrefPath(), axis.ToString()); }
            catch (System.Exception) { }
        }

        static void LoadAxis()
        {
            if (prefLoaded) return;
            prefLoaded = true;
            try
            {
                string p = AxisPrefPath();
                if (!System.IO.File.Exists(p)) return;
                int v;
                if (!int.TryParse(System.IO.File.ReadAllText(p).Trim(), out v)) return;
                if (v < 0 || v > GazeAxis) return;
                axis = v;
                axisManual = true;
                calDone = true;
            }
            catch (System.Exception) { }
        }

        // ------------------------------------------------------------ 对外接口

        public static Vector2 Stick { get { Evaluate(); return stick; } }
        public static bool TriggerDown { get { Evaluate(); return triggerDown; } }
        public static bool MenuDown { get { Evaluate(); return menuDown; } }
        public static bool PadDown { get { Evaluate(); return padDown; } }

        /// <summary>触摸板是否一直按着。长按动作（切轴、加链接）靠它计时。</summary>
        public static bool PadHeld { get { Evaluate(); return padHeld; } }

        /// <summary>菜单键是否一直按着。长按动作（批量同步）靠它计时。</summary>
        public static bool MenuHeld { get { Evaluate(); return menuHeld; } }

        public static bool Active { get { return XrActive; } }

        /// <summary>手柄有没有给出可用姿态。没有时上层退回「凝视点选」，不至于完全不能点。</summary>
        public static bool PointerReady { get { Evaluate(); return ptrReady; } }

        /// <summary>世界空间的指向（rig 不旋转，所以和场景坐标同向）。</summary>
        public static Vector3 PointerDir
        {
            get
            {
                Evaluate();
                if (ptrReady) return ptrDir;
                var cam = Camera.main;
                return cam != null ? cam.transform.forward : Vector3.forward;
            }
        }

        public static string PointerStatus
        {
            get
            {
                Evaluate();
                if (!ptrReady) return "ptr:off";
                return "ptr:" + hand + "/" + AxisLabel();
            }
        }

        /// <summary>
        /// 六根轴的实时平均点积，格式化成 "Y+.62 Z-.81 ..." 贴在状态行上。
        ///
        /// 【这是定位「方向不正常」的唯一手段】
        /// 头显里没有 logcat，只能把数字画在屏幕上。当用户把手柄指向某张卡片时，
        /// 哪一根轴的点积接近 1.0，哪一根就是它 —— 不需要猜，也不需要反复打包。
        /// </summary>
        public static string AxisScores
        {
            get
            {
                Evaluate();
                if (!liveValid) return "";
                var sb = new StringBuilder();
                for (int i = 0; i < Axes.Length; i++)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    float a = liveScore[i];
                    sb.Append(AxisName[i]);
                    sb.Append(a >= 0f ? '+' : '-');
                    sb.Append(Mathf.Abs(a).ToString("0.00"));
                }
                return sb.ToString();
            }
        }

        /// <summary>
        /// 某根候选轴的实时点积。选轴面板用它逐行显示「这根轴有多正对屏幕」。
        /// </summary>
        public static float LiveScore(int i)
        {
            Evaluate();
            if (i < 0 || i >= liveScore.Length) return 0f;
            return liveScore[i];
        }

        /// <summary>实时点积是否已经有效（手柄姿态拿到了没有）。</summary>
        public static bool LiveValid { get { Evaluate(); return liveValid; } }

        /// <summary>
        /// 当前实时点积最高的那根轴。选轴面板用它标「推荐」——
        /// 用户把手柄对着想点的卡片，最高分那根就是对的。
        /// </summary>
        public static int BestLiveAxis
        {
            get
            {
                Evaluate();
                if (!liveValid) return 0;
                int best = 0;
                for (int i = 1; i < liveScore.Length; i++)
                    if (liveScore[i] > liveScore[best]) best = i;
                return best;
            }
        }

        /// <summary>候选轴总数（六根方向轴）。</summary>
        public static int AxisCount { get { return Axes.Length; } }

        /// <summary>当前正在用的轴号（0~5 为方向轴，6 = 视线）。</summary>
        public static int CurrentAxis { get { Evaluate(); return axis; } }

        /// <summary>第 i 根候选轴的名字。</summary>
        public static string AxisNameOf(int i)
        {
            if (i < 0 || i >= AxisName.Length) return "?";
            return AxisName[i];
        }

        /// <summary>
        /// 手动选定指向轴。选中后写进文件，下次启动沿用。
        /// 传入 <see cref="GazeAxis"/> 表示「视线」档。
        /// </summary>
        public static void SetPointerAxis(int i)
        {
            if (i < 0 || i > GazeAxis) return;
            axis = i;
            axisManual = true;
            calDone = true;
            SaveAxis();
        }

        /// <summary>
        /// 回到自动校准：清掉手动锁定与已存的偏好，重新开始投票。
        /// 用户觉得「怎么都不对」时的逃生口 —— 不然会被上一次的
        /// 错误选择永久锁死（这正是上一版「遥感方向不正常」的根因）。
        /// </summary>
        public static void ResetToAuto()
        {
            axisManual = false;
            calDone = false;
            calArmed = true;
            calTry = 0;
            calStart = Time.unscaledTime;
            for (int i = 0; i < calSum.Length; i++) calSum[i] = 0f;
            calSumN = 0;
            try { if (System.IO.File.Exists(AxisPrefPath())) System.IO.File.Delete(AxisPrefPath()); }
            catch (System.Exception) { }
            Debug.Log("[Pano] 指向轴恢复自动校准");
        }

        /// <summary>
        /// 把两只手各自支持哪些特性打到屏幕上。设备上没 logcat，
        /// 这是唯一能确认「这台机器到底有几个键、哪个键真的能用」的办法。
        /// </summary>
        public static string Describe()
        {
            Evaluate();
            var sb = new StringBuilder();
            sb.Append(XrActive ? "XR:ok" : "XR:off");
            sb.Append(" dev=").Append(devName);
            for (int i = 0; i < _ctrls.Count; i++)
            {
                var device = _ctrls[i];
                if (!device.isValid) continue;
                var has = new StringBuilder();
                Append(device, CommonUsages.triggerButton, "trig", has);
                Append(device, CommonUsages.menuButton, "menu", has);
                Append(device, CommonUsages.primary2DAxis, "axis", has);
                Append(device, CommonUsages.primary2DAxisClick, "pad", has);
                Append(device, CommonUsages.primaryButton, "btn1", has);
                Append(device, CommonUsages.deviceRotation, "rot", has);
                sb.Append("  ").Append(device.name)
                  .Append("[").Append(has.Length == 0 ? "-" : has.ToString()).Append("]");
            }
            return sb.ToString();
        }

        static void Append(InputDevice device, InputFeatureUsage<bool> usage, string label, StringBuilder sb)
        {
            bool v;
            if (!device.TryGetFeatureValue(usage, out v)) return;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(label);
        }

        static void Append(InputDevice device, InputFeatureUsage<Vector2> usage, string label, StringBuilder sb)
        {
            Vector2 v;
            if (!device.TryGetFeatureValue(usage, out v)) return;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(label);
        }

        static void Append(InputDevice device, InputFeatureUsage<Quaternion> usage, string label, StringBuilder sb)
        {
            Quaternion v;
            if (!device.TryGetFeatureValue(usage, out v)) return;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(label);
        }
    }
}
