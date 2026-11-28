using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;

namespace Pano
{
    /// <summary>
    /// App 主体：连服务器拿清单 → 画廊选 → 球面全景看。
    ///
    /// 两个界面状态，两套输入：
    ///   画廊：手柄射线指哪张选哪张　扳机 打开　（触摸板 ←→↑↓ 也能选，菜单键 刷新）
    ///   观看：←→ 上一张/下一张　触摸板按下 切画质　菜单键 回列表
    ///         这一屏刻意不留任何常驻 UI、不留指针 —— 画面要干净，
    ///         只有换图/切画质时弹一条 1 秒多就消失的提示。
    ///
    /// G2 的遥控器只有一个触摸板加两个键，没有位置追踪。所以「射线」不是从手柄发的，
    /// 而是「头部为原点、手柄为方向」—— 详见 Pointer.cs。触摸板按下这件事尤其要小心：
    /// 推杆时手指一定会压到它，所以切画质要求「杆回中 + 0.35 s 内没导航」。
    ///
    /// 启动是分段容错的：G2 没有 logcat，一个空引用就会让整个世界静默消失，
    /// 所以每一段都 try/catch，失败累进到一个能显示在眼前的错误面板里。
    /// </summary>
    [DefaultExecutionOrder(33000)]      // 晚于 HeadPose(32000)：等本帧姿态落进相机后再摆画布
    public class PanoApp : MonoBehaviour
    {
        /// <summary>默认取图的服务器目录。改这里，或者把地址写进 persistentDataPath/server.txt。</summary>
        public const string DefaultBase = "http://192.168.1.21:8000/pano/assets/";

        /// <summary>首选失败时再试的地址（换了目录结构/端口也能救回来）。</summary>
        static readonly string[] FallbackBases =
        {
            "http://192.168.1.21:8000/pano/assets/",
            "http://192.168.1.21:8000/assets/",
        };

        /// <summary>
        /// 超过这个字节数就不生成 mipmap。
        ///
        /// 【200 MB → 800 MB：因为这台是 G2 4K Plus，6 GB 内存】
        /// 原来按 4 GB 机型卡的 200 MB，导致 16K 图（512 MB）拿不到 mip 链。
        /// 没有 mip 链时采样被锁在 level 0，带宽是 8K 的 4 倍 —— 实测 16K 图
        /// GPU 98%、帧 19.2ms、拖尾，根子就在这里。
        ///
        /// 6 GB 机型放得下 512 MB + mip（约 683 MB）。有了 mip 链之后，
        /// GPU 会按实际采样比自动选低级别，带宽掉到 1/4，清晰度一点不损失。
        /// 这比「降到 8K」划算得多：不牺牲画面，只换回带宽。
        ///
        /// 实测 dumpsys meminfo total 5.87 GB，留 1 GB 余量给系统和其它纹理。
        /// </summary>
        const long MipBudget = 800L * 1024 * 1024;

        /// <summary>
        /// External = 「全景已经交给系统播放器了」。
        ///
        /// 以前叫 Viewer，那时是自己用球体渲染全景。v1.60 起自渲染整条路下线：
        /// PICO G2 的 Adreno 540 在 16K 等距柱状图上跑不出稳定 75fps（实测 22.3ms），
        /// 各向异性、mip、Multiview 全试过，边际收益越来越小。
        /// 系统相册自带的全景播放器用 PICO 自己的 native 渲染管线，帧率稳定，
        /// 而且是我们无论如何也追不上的 —— 所以这一屏交给它。
        /// 我们的责任只剩两件事：把图准备成本地文件、把 Intent 发出去。
        /// </summary>
        enum Mode { Boot, Gallery, External, Error, Import, AxisPicker }

        Transform _rig;
        Camera _cam;
        Overlay _overlay;
        Hud _textHud;            // 近距文字层（2.2 m），标题/页码/切图提示都在这
        Gallery _gallery;
        Pointer _pointer;

        // ---- 外部播放器（系统全景播放器）状态
        //
        // 【为什么要 _awaiting 这套标志】
        // 拉起播放器之后，我们的进程会被 pause/focus=false。但「拉起成功」这件事
        // 本身没有返回值能证明 —— startActivity 不抛异常只说明 Intent 被系统收下了，
        // 不代表播放器真的起来了（可能立刻崩、可能被固件拦）。
        // 所以落地判据是「我们真的失去焦点了」：
        //   · 失去焦点 → 认定播放器起来了，进入 External；
        //   · 超过 LaunchGrace 秒还在焦点里 → 认定没起来，退回画布并提示。
        bool _awaitingExternal;         // 已经发过 Intent，正等焦点丢失
        float _launchAt;                // 发 Intent 的时刻
        const float LaunchGrace = 4f;   // 等焦点的最长容忍时间
        bool _externalRunning;          // 播放器是否正在前台（焦点在它那边）

        /// <summary>当前正在外部播放的那一条（用于回画布后把选中停在它上面）。</summary>
        int _externalIndex = -1;

        /// <summary>
        /// 回画布后的输入冷却截止时刻。
        ///
        /// 【为什么必须要这个】
        /// 实测发现：从系统播放器按返回键回来，画布会**立刻自己又打开一张图**。
        /// 诊断日志里能看到三次连续的 OPEN-EXT（不同 slug），间隔正好是一次播放。
        ///
        /// 根因在 XRInput 的边沿检测：扳机用的是「本次为 true 且上次为 false」。
        /// 切 Activity 的过程中，手柄输入源会掉线再枚举（`Input.GetAxis` 读到 0/1 乱跳），
        /// 我们的进程在这段时间没跑 Update，prevTrigger 停在旧值（false），
        /// 而回来第一帧读到扳机仍被按着（用户按返回键时手指正好压在扳机上，
        /// 或者 PICO 把它当成一次点击）→ 判定为一次新的 TriggerDown → 打开当前卡。
        ///
        /// 修法不是改边沿检测（那会影响正常手感），而是在「刚回到画布」这个
        /// 明确的时间窗内**忽略所有输入**。0.45 秒足够跨过输入源重枚举，
        /// 又不至于让用户觉得按键没反应 —— 他刚从全景里退出来，本来也在等画面。
        /// </summary>
        float _inputGateUntil;

        /// <summary>
        /// 待执行的「回画布对齐」。非空表示要从播放器回来，但还没按真实视线摆过画布。
        ///
        /// 【为什么不在 ExitExternal 里直接摆】
        /// ExitExternal 由 OnApplicationFocus / OnApplicationPause 触发，
        /// 这两个回调跑在 Update 之前 —— 那一刻 HeadPose 还没跑，
        /// cam.transform 里存的还是**挂起前**那一帧的旋转。
        /// 用户在系统播放器里转身 180°，回来时按旧姿态摆画布，
        /// 画布就落到背后去了（用户实测：退出全屏后画布位置和转动关系都不对）。
        /// 所以这里只记一个意图，等下一帧 LateUpdate、姿态已经写进相机之后再摆。
        /// </summary>
        bool _alignPending;

        /// <summary>对齐开始等待的时刻，超时就用当前姿态硬摆，避免画布永远不出现。</summary>
        float _alignSince;

        List<PanoItem> _items = new List<PanoItem>();

        /// <summary>
        /// 上一次从服务器拉到的清单（不含本地库的部分）。
        ///
        /// 【为什么必须单独留一份】删除本地副本之后要重新合并列表，让那一条回落到远程源。
        /// 但如果重新去请求服务器，一来要等网络、二来服务不可用时就拿不到 ——
        /// 删了本地副本反而把这张图彻底弄丢了（列表里直接没有它）。
        /// 留一份在内存里，删除后的重合并是纯本地的、瞬时的，而且不依赖网络。
        /// </summary>
        List<PanoItem> _remoteItems = new List<PanoItem>();

        /// <summary>
        /// APK 内置资源包的版本号。清空本地库时回填进清单，避免被自动回灌。
        /// 由 EnsureBundledPano 在启动时填。
        /// </summary>
        int _bundledPack;

        readonly List<string> _issues = new List<string>();
        string _base = DefaultBase;
        int _index = -1;
        int _tier;
        Mode _mode = Mode.Boot;
        Coroutine _load;
        Action _retry;
        int _lastSyncHover = -1;        // 上一次同步过的卡片（去重，避免拽走方向键的选择）
        float _navNext;                 // 下一次允许移动的时刻（连发节流）
        float _navAt;                   // 上一次移动的时刻（观看态切画质要避让）
        int _navDir;                    // 本次按住锁定的方向：0 无 / 1 右 / -1 左 / 2 上 / -2 下
        int _navLastDir;
        // 按下前手指最后停的方向（固件按下瞬间会归零，得提前缓存）
        float _navDirSince;             // 本次方向按下的时刻（防设备卡住的连发保护）
        float _statusNext;
        float _webNext;                     // 下一次去问电脑「有链接吗」的时刻
        bool _webPending;                   // 网页端已经有链接在排队（提示过没有）

        // ---- 720yun 导入
        float _padSince;                    // 触摸板按下的时刻，0 = 没按
        bool _padUsed;                      // 这次按住期间是否已经触发过动作
        float _padStuck;                    // 「按下状态卡住」持续多久（设备误报保护）
        float _menuSince;                   // 菜单键按下的时刻，0 = 没按
        bool _menuUsed;                     // 这次按住期间是否已经触发过动作
        Coroutine _sync;                    // 全量同步的协程句柄（独立于 _load，不被开图打断）
        bool _syncing;                      // 是否正在同步
        int _syncTotal;                     // 本轮同步总共要下几张
        int _syncDone;                      // 本轮已经下完几张（给「还剩 N 张」提示用）
        int _importSel;                     // 导入面板第 0 层选中的行：0 网页 / 1 剪贴板 / 2 手动
        string _clipUrl;                    // 剪贴板里的链接（只在内部用，绝不上屏）
        string _webUrl;                     // 网页端提交来的链接（只在内部用，绝不上屏）

        // ---- 导入面板的分层
        //
        // 第 0 层「选来源」→ 第 1 层「逐字键入」。
        // 用户原话：「入口做到画廊上一个可见的按钮，进去一层层输入，
        // 不要显示剪切板内容」—— 所以链接原文一律不上屏，只给状态。
        enum ImportLayer { Source, Keys }
        enum KeyZone { Sets, Grid, Actions }

        ImportLayer _importLayer;
        KeyZone _keyZone;
        int _keySet;                        // 0 数字 / 1 小写 / 2 大写 / 3 符号
        int _keyCell;                       // 字符格 0..29
        int _keyAction;                     // 0 退格 / 1 开始导入 / 2 返回
        string _typedId;                    // 手动敲出来的后半截（默认 "t/"）
        readonly string[] _sourceLabels = new string[3];
        readonly string[] _sourceStatus = new string[3];

        /// <summary>手动输入时的固定前缀。用户只需要敲后面的 t/作品ID。</summary>
        const string ManualPrefix = "https://www.720yun.com/";

        /// <summary>手动输入最多能敲多少个字符。</summary>
        const int MaxTypedId = 24;

        static readonly string[] KeySetNames = { "数字", "小写", "大写", "符号" };
        static readonly string[] KeySetChars =
        {
            "0123456789",
            "abcdefghijklmnopqrstuvwxyz",
            "ABCDEFGHIJKLMNOPQRSTUVWXYZ",
            "-_./",
        };

        // 观看态的帧时间（毫秒）。只有这一屏的负载能说明「抖不抖」：画廊里那张画布
        // 和全景完全是两套东西，拿画廊的帧率判断只会误判。
        float _vSum, _vMax;
        int _vCount;
        float _vAvgShown = -1f, _vMaxShown;

        // GL 错误观测：只统计条数，不再主动探测。
        //
        // 【这一版的结论 —— 探针已撤】
        // v1.12 跑过一轮自动二分探针，结论是：
        //   全开 / 关画廊 / 关 HUD / 关指针 / 全关（只剩相机清屏）
        //   —— 五个阶段的 GL 错误率完全一样，都是每帧 1 次。
        // 画面上什么都不画时错误依然每帧 1 次 → 与我们的 shader、UI、球体
        // 全都无关，是 PICO SDK 1.2.3 插件每帧提交路径的固有问题。
        //
        // 探针本身要每帧调一次 glGetError，而 glGetError 是消费式的、
        // 每次调用都强制一次 GPU 同步 —— 那是货真价实的卡顿源。
        // 既然结论已经有了（改不掉），就把探针撤掉，只留一条零开销的计数。
        float _glNext;
        float _obsNext;                    // 实时观测行的下次写入时刻
        int _glUnityErr;

        // ------------------------------------------------------------ 启动

        void Awake()
        {
            // 第一件事就把日志钩子挂上：后面任何一步抛异常，日志文件里都能看到
            // 停在哪一行。Release 构建的 Debug.Log 不进 logcat，这个文件是唯一的线索。
            LogCapture.Hook();
            Debug.Log("[Pano] A1 Awake 进入");

            // 统计 Unity 自己报出来的 GL 错误条数：和「我们主动清掉的条数」一比，
            // 就能判断错误是本帧绘制产生的，还是上一帧末尾插件提交后残留的。
            Application.logMessageReceivedThreaded += OnUnityLog;

            // 【帧率与 vsync：官方硬性要求是 vSync = "Don't Sync"】
            //
            // PXR Legacy SDK 文档（Chapter 3.3）写死了一条：Unity Player Settings 里
            // vSync Count 必须是 "Don't Sync"（0）。原因是 XR 合成器有自己的重投影节奏，
            // 应用再叠一层 vsync 等于和合成器抢节拍。
            //
            // 之前这里写的是 vSyncCount = 1 —— 那是按「内屏 75Hz」去锁的，可 VR 的
            // 虚拟显示是 2880×1600 @ **60Hz**（PvrShellDisplay 实测值），75 和 60
            // 互质，每隔几秒必然有一次重复帧，合成器再补一次时间扭曲，
            // 表现就是「越看越卡、而且卡得没规律」。
            //
            // targetFrameRate 不能留 -1：Android 上 -1 的含义是「平台默认」，而平台默认
            // 是 30fps。明确写 60（VR 虚拟显示的真实刷新率），让运行时知道我们的预算。
            QualitySettings.vSyncCount = 0;

            // 【75，不是 60 —— 这是本轮最重要的一条修正】
            //
            // 之前按「VR 虚拟显示 PvrShellDisplay = 60Hz」把帧率锁在 60。
            // 但 dumpsys SurfaceFlinger --latency 实测：
            //     刷新周期 13333333 ns = 13.33 ms (75Hz)
            //     帧间隔   13.36 ms  ≈ 75 fps
            // 也就是说面板和合成器都跑 75Hz，PvrShellDisplay 那个 fps=60.0
            // 只是 Android 的 display mode 声明，不是实际呈现节奏。
            //
            // 60 与 75 的最小公倍数是 300：每 5 帧必然重复一帧，
            // 转头时就是「规律地顿一下」—— 这也是系统应用（75fps）明显更丝滑的原因。
            // 锁到 75 之后运动才和面板 1:1 对齐。
            //
            // 代价是 GPU 负载 ×1.25（实测 60fps 时占用 69%），配合 FFR 仍有余量。
            // 若实测帧时间超过 13.3 ms（掉到 60 以下），先升 FFR 档位，别急着降分辨率。
            Application.targetFrameRate = 75;
            // MSAA 关掉。全景是一整片连续曲面，没有几何边缘需要抗锯齿；唯一受益的是 UI 的边，
            // 而观看态现在根本没有 UI。2x MSAA 在 1440×1600 的眼缓冲上要多一份颜色/深度
            // 写带宽、再 resolve 一次，在 Adreno 540 上就是直接的帧率损失（帧率不足＝拖影）。
            QualitySettings.antiAliasing = 0;

            // 【拖影的关键一条：把渲染队列压到 1 帧】
            // 默认值是 2 —— CPU 可以领先 GPU 整整两帧，画面因此多出 16.7~33 ms 延迟。
            // 3DoF 下这直接表现为「头转了，画面过一会儿才跟上」，也就是用户说的拖影。
            // 设成 1 之后 CPU 最多领先一帧，延迟少 16.7 ms。
            // 代价是 CPU/GPU 并行度下降，但实测 GPU 只占 69%、CPU 51.7%，
            // 这点余量完全吃得下。
            QualitySettings.maxQueuedFrames = 1;

            Screen.sleepTimeout = SleepTimeout.NeverSleep;

            // 渲染参数已硬编码（见 TuneCfg），不再读设备文件。
            // 这一行只是把生效值打进日志，方便对照测试。
            Debug.Log("[Pano] 渲染参数(硬编码) " + TuneCfg.Summary());
            Debug.Log("[Pano] A2 画质设置完成");

            // 根节点抬到眼高：3DoF 头显报的位置恒为 0，相机就停在这里
            var rigGo = new GameObject("PanoRig");
            _rig = rigGo.transform;
            _rig.position = new Vector3(0f, 1.6f, 0f);

            Stage("CAM", delegate { _cam = BuildCamera(_rig); });
            if (_cam == null) { Fatal("相机没建起来"); return; }
            Debug.Log("[Pano] A3 相机就绪");

            Stage("HUD", delegate { _overlay = Overlay.Create(_cam.transform, _cam); });
            Stage("PTR", delegate
            {
                var go = new GameObject("Pointer");
                _pointer = go.AddComponent<Pointer>();
                // 射线要汇聚到画廊画布所在的深度，否则「从右手指出来的光」
                // 和「实际命中的点」会差一截 —— 指卡片边缘时会飘。
                _pointer.AimDistance = Gallery.CanvasDist;
                _pointer.Build(_cam);
            });
            Debug.Log("[Pano] A4 HUD/指针就绪");
            Stage("GAL", delegate
            {
                _gallery = new GameObject("Gallery").AddComponent<Gallery>();
                _gallery.transform.SetParent(_rig, false);
                _gallery.Build(_rig, _cam);
                _gallery.SetVisible(false);
            });
            Debug.Log("[Pano] A4b 画廊就绪");

            Stage("TXT", delegate
            {
                // 近距文字层：挂在相机下，始终跟随视线（PICO 菜单也是这个做法）
                _textHud = Hud.Create(_cam.transform, _cam);
                _textHud.SetChromeVisible(false);

                // 指针的射线要在画布平面上精确交汇。注意顺序：Pointer 先建、
                // Gallery 后建，所以这一句必须放在画廊 Build 之后 ——
                // 否则 AimPlane 还是 null，退化回「按相机前向近似」，
                // 转头时落点会偏。
                if (_pointer != null)
                    _pointer.AimPlane = _gallery.Canvas.transform;
            });
            Debug.Log("[Pano] A5 画廊就绪");

            // 【v1.60 起不再创建 Viewer】
            // 自渲染全景整条路下线，全景交给系统播放器（见 Mode.External 的注释）。
            // 这里原来 new 一个球体 + Viewer 脚本，现在一并省掉：
            // 少了 480 个三角形的网格、一张 _MainTex 绑定、以及每帧一次球体绘制。
            // 画布/覆盖层/指针一个不动 —— 画布那条路本来就没问题。

            _mode = Mode.Boot;

            if (_issues.Count > 0)
            {
                Fatal("启动自检未通过", string.Join("\n", _issues.ToArray()));
                return;
            }

            // 着色器与字体是「编辑器里看不出来、装上才暴露」的两件事，启动就先看一眼。
            // 少了任何一支，UI 会整片洋红 / 中文整片空白，这两行 log 是唯一的事后线索。
            string sc = SelfCheck();
            Debug.Log("[Pano] 自检 " + sc);
            StartCoroutine(Http.PostDiag("[UNITY] BOOT · " + sc));
        }

        /// <summary>
        /// 诊断文件落在公共目录，USB/MTP 都能拉到。路径告知一次就够了，
        /// 之后每次自检、进出画廊、进入全景都会往里追加一行。
        ///
        /// 刻意放在 Start() 而不是 Awake()：写文件要走 JNI 拿真实外部存储路径，
        /// 而 Unity 在 Awake 阶段 JNI 桥接可能尚未完全就绪，一旦在这里抛异常
        /// 会把整条启动链掐断 —— 表现是引擎起来了却一条日志都没有、CPU 占用 0。
        /// 等 Start() 跑，引擎已经完全就绪，这时做 JNI 调用才安全。
        /// </summary>
        void AnnounceDiagFile()
        {
            Http.SaveDiagLocal("[UNITY] DIAG-PATH · " + DiagPath());
            if (_overlay != null)
                _overlay.Toast("诊断文件: " + DiagPath(), 4.0f);
        }

        /// <summary>启动分段容错：任何一段抛异常都不让后面整段不执行。</summary>
        void Stage(string name, Action body)        {
            try { body(); }
            catch (Exception e)
            {
                string msg = name + ":" + e.GetType().Name + " " + e.Message;
                _issues.Add(msg);
                Debug.LogError("[Pano] 启动段失败 " + msg + "\n" + e.StackTrace);
            }
        }

        string SelfCheck()
        {
            return Ui.ShaderStatus
                   + " · 字体:" + (Ui.FontLoaded ? "ok" : "缺")
                   + " · 字体图集:" + (Ui.FontAtlas ? "ok" : "未生成")
                   + " · maxTex:" + SystemInfo.maxTextureSize
                   + " · " + SystemInfo.graphicsDeviceType;
        }

        Camera BuildCamera(Transform parent)
        {
            var go = new GameObject("Main Camera");
            go.tag = "MainCamera";
            go.transform.SetParent(parent, false);

            var cam = go.AddComponent<Camera>();
            // 球体铺满整个视野，清屏色只在下一次 Show() 之前的空档里露一下
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 420f;        // 球半径 240，Viewer 建球时会再按半径收一次
            cam.fieldOfView = 70f;
            cam.allowHDR = false;
            cam.allowMSAA = false;

            go.AddComponent<AudioListener>();

            // 姿态必须由 HeadPose 驱动：Unity 自带的 TrackedPoseDriver 只认 CenterEye，
            // G2 只上报 Head，结果就是「头怎么转画面都不动」。详见 HeadPose.cs 的注释。
            go.AddComponent<HeadPose>();

            return cam;
        }

        void Start()
        {
            // 启动自检没过就别去连服务器了：面板已经摆在眼前，再去跑协程只会在
            // 空引用上继续抛异常，把真正的错误刷掉。
            if (_issues.Count > 0) return;

            // 必须在相机建好之后：PXR_Manager.Awake 里要用 Camera.main。
            EnsurePxrManager();

            // 引擎到这里已经完全就绪，此时做 JNI 调用才安全。
            AnnounceDiagFile();

            // 纹理固定 16K，不再读取历史档位存档（tex_tier.txt 已废弃）

            // 版本号（含构建号）写到画廊右上角。构建号必须从 PackageManager 读，
            // 不能在 C# 里写死 —— 写死的那个迟早和实际安装包对不上。
            if (_gallery != null) _gallery.SetVersion(VersionText());

            // 眼缓冲分辨率要在 PXR_Manager.Start 之后才能钉死，所以走协程延一帧。
            StartCoroutine(ApplyEyeResolution());

            StartCoroutine(BootFlow(true));
        }

        /// <summary>
        /// 统计 Unity 报出来的 GL 错误条数。
        /// 只关心 GL_INVALID_ENUM —— PICO SDK 每帧刷的就是它。
        /// logMessageReceivedThreaded 可能在任意线程触发，所以用 Interlocked。
        /// </summary>
        void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            if (condition != null && condition.IndexOf("GL_INVALID_ENUM", StringComparison.Ordinal) >= 0)
                System.Threading.Interlocked.Increment(ref _glUnityErr);
        }

        /// <summary>
        /// 把 PICO SDK 的 PXR_Manager 组件补上。
        ///
        /// 【为什么以前没有它】SDK 自带的示例场景里都带这个组件，我们这个场景是
        /// 脚本生成的，没带上。缺了它会连带出三件事：
        ///   1. UPxr_SetViewportSize 永远不会被调用 —— 整个 SDK 里只有 PXR_Manager.Start()
        ///      调它（_sdk/picoxr-1.2.3/Runtime/Scripts/PXR_Manager.cs:217）。插件侧的
        ///      渲染视口和 Unity 侧的眼缓冲各走各的，眼缓冲一改尺寸就对不上，
        ///      logcat 里 UnityPlugin.cpp:1574 的 GL_INVALID_ENUM 就每帧刷。
        ///   2. HOME 键回不到桌面 —— 按 HOME 没反应，只能强杀 app。
        ///   3. 控制器空间位置（rein position）不往插件里传，手柄射线没有空间基准。
        ///
        /// 【它带来的副作用要在这里摆平】PXR_Manager.Awake 会：
        ///   - 把 Application.targetFrameRate 改成设备配置里的刷新率（内屏 75Hz）。
        ///     75 和 VR 合成器的 60Hz 互质 → 正好是本轮要治的「卡得没规律」，
        ///     所以必须在它之后重设成 60。
        ///   - 强制 depthTextureMode = Depth，开一个深度预通道。我们 4 支自定义
        ///     shader 一个都不采样深度，这个通道纯属白烧填充率，关掉。
        ///   - showFPS 为真时会 Find("[FPS]")，场景里没有这个对象 → 空引用。
        ///     它默认是 false，保持 false 即可。
        ///
        /// 【为什么放在 Start 而不是 Awake】PXR_Manager.Awake 里 Camera.main 不能为 null，
        /// 而相机是我们自己在 Awake 里建的，必须排在它后面。
        /// </summary>
        void EnsurePxrManager()
        {
            // 【A/B 开关】想复现「不接 PXR_Manager」的旧行为（GL 错误刷屏 + HOME 键失灵）
            // 就把它改成 false 重新出包。默认必须 true。
            const bool UsePxrManager = true;
            if (!UsePxrManager) { Debug.Log("[Pano] PXR_Manager 已按开关跳过"); return; }

            try
            {
                if (FindObjectOfType<Unity.XR.PXR.PXR_Manager>() != null)
                {
                    Debug.Log("[Pano] PXR_Manager 已存在，跳过");
                    return;
                }

                var go = new GameObject("PXR_Manager");
                go.AddComponent<Unity.XR.PXR.PXR_Manager>();

                // PXR_Manager 的 Awake 是 AddComponent 时同步跑的，上面那些副作用
                // 已经在它内部发生，这里必须逐条改回来。
                Application.targetFrameRate = 75;   // 与面板 75Hz 对齐，别改回 60
                QualitySettings.vSyncCount = 0;

                var cam = Camera.main;
                if (cam != null) cam.depthTextureMode = DepthTextureMode.None;

                Debug.Log("[Pano] PXR_Manager 已接入 · fps=" + Application.targetFrameRate
                          + " · vSync=" + QualitySettings.vSyncCount
                          + " · depth=" + (cam != null ? cam.depthTextureMode.ToString() : "无相机"));
            }
            catch (Exception e)
            {
                // 补不上也不能让 App 起不来：PXR_Manager 只影响 viewport 同步、
                // HOME 键和手柄空间基准，缺了还能用，只是 HOME 键会失灵。
                Debug.LogError("[Pano] PXR_Manager 接入失败: " + e.Message + "\n" + e.StackTrace);
            }
        }

        // ------------------------------------------------------------ 分辨率

        /// <summary>
        /// 每眼眼缓冲尺寸。用户指定「双眼 3840×1920」→ 左右各 1920×1920。
        ///
        /// 必须与 PanoSetup.EyeWidth / EyeHeight 保持一致（那边是构建时写进
        /// PXR_Settings.asset 的值，这里是运行时兜底再钉一次）。
        ///
        /// 比例 1.0。用户 2026-11-23 明确指定为 1920×1920，以此为准。
        /// 若左右被挤出屏幕（穿屏），退回 1728×1920（0.9 比例）。
        /// </summary>
        const int EyeW = 1920;
        const int EyeH = 1920;

        /// <summary>
        /// 眼缓冲采样倍率（相对上面的尺寸）。
        ///
        /// 1.0 = 每眼 1920×1920，正好一像素对一像素，也就是用户要的「原始分辨率」。
        /// 这里刻意**不加超采样**：1920×1920 已经是 1440×1600 的 1.6 倍像素，
        /// Adreno 540 的填充率余量不多，再加就是拿帧率换清晰度。
        ///
        /// 【如果实测掉帧】把这行改成 0.85f（每眼 1632×1632，像素回到 1.16×），
        /// 不用动其它任何地方。这也是「卡顿优先还是清晰优先」唯一的旋钮。
        /// </summary>
        /// <summary>
        /// 眼缓冲缩放。改成读 TuneCfg，可以在头显上实时调（见 TuneCfg.cs）。
        /// 默认 1.0 保持原行为。
        /// </summary>
        static float EyeScale { get { return TuneCfg.EyeScale; } }

        /// <summary>
        /// 把眼缓冲钉在面板原生尺寸，并把采样倍率提上去。
        ///
        /// 【这个字段是「每眼」还是「双眼合计」——反汇编确认过】
        /// libUnityPicoVR.so 的 PicoVRSystem::GetEyeBufferResolution 把
        /// eyeRenderTextureResolution **原样**返回（只乘 Unity 下来的 scale），
        /// 没有 ×2。所以它是**每眼**尺寸：要双眼 3840×1920，就填 1920×1920。
        ///
        /// 【为什么还要显式调一次】
        /// 这个值只在 PXR_Manager.Start 里读 asset 设一次。如果 XRGeneralSettings
        /// 引用的不是同一个 settings 实例，就会悄悄用上默认值（2048×2048）。
        /// 这里直接调 SDK 接口钉死，不依赖 asset 是否被正确引用。
        /// </summary>
        IEnumerator ApplyEyeResolution()
        {
            // 等一帧：PXR_Manager.Start 排在 XR 初始化之后才跑，
            // 我们要在它后面设，否则会被它覆盖。
            yield return null;

            try
            {
                UnityEngine.XR.XRSettings.eyeTextureResolutionScale = EyeScale;
                UnityEngine.XR.XRSettings.renderViewportScale = 1f;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Pano] 设置采样倍率失败: " + e.Message);
            }

            try
            {
                bool ok = Unity.XR.PXR.PXR_Plugin.Boundary.UPxr_SetViewportSize(EyeW, EyeH);
                Debug.Log("[Pano] EYE · viewport 请求 " + EyeW + "×" + EyeH
                          + "（双眼合计 " + (EyeW * 2) + "×" + EyeH + "）· 返回 " + ok);
            }
            catch (Exception e)
            {
                // 这一步失败不致命：asset 里本来就是 1440×1600
                Debug.LogWarning("[Pano] 设置 viewport 失败: " + e.Message);
            }

            // 【边缘模糊（FFR）已按用户要求关闭】
            //
            // FFR 把四周逐级降采样，换回 25~35% 填充率；代价是转头时周边
            // 出现可见的模糊带。用户的原话是「把边缘模糊等特效都关闭」。
            //
            // 关掉之后填充率会回去，所以这一版用**另一处**优化来抵：
            // Pano360.shader 把每像素的 atan2+asin 挪到顶点（省 737 万次/帧
            // 超越函数），这属于纯算术优化，不牺牲任何清晰度。
            // 「关闭 FFR + 顶点化三角函数」合起来，才能在边缘锐利的同时不掉帧。
            //
            // 仍然显式调一次 Disable：PICO 的系统属性 pvrsist.foveation.level
            // 若被设过，SDK 会在别处把 FFR 重新打开，这里压回去。
            try
            {
                Unity.XR.PXR.PXR_Plugin.Render.UPxr_EnableFoveation(false);
                Debug.Log("[Pano] FFR · 已关闭（边缘保持全分辨率）");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Pano] 关闭 FFR 失败: " + e.Message);
            }

            // 再等一帧，让 Unity 把眼纹理重新分配完，然后读**真实**尺寸。
            // 这一行是下次排查「糊」的第一手依据，别删。
            yield return null;

            // 这一行同时打日志 + 回传到电脑 8001。没有 adb 的时候，
            // 它是唯一能确认「实际跑在多少分辨率、FFR 有没有生效」的证据。
            // FFR 已请求关闭，但 SDK 在系统属性 pvrsist.foveation.level 存在时
            // 会用系统值覆盖。读回实际档位才能确认边缘模糊真的没了。
            string ffrActual = "?";
            try { ffrActual = Unity.XR.PXR.PXR_Plugin.Render.UPxr_GetFoveationLevel().ToString(); }
            catch (Exception) { }

            string eye = "[UNITY] EYE · scale=" + UnityEngine.XR.XRSettings.eyeTextureResolutionScale.ToString("0.00")
                + " renderVP=" + UnityEngine.XR.XRSettings.renderViewportScale.ToString("0.00")
                + " eye=" + UnityEngine.XR.XRSettings.eyeTextureWidth + "x"
                + UnityEngine.XR.XRSettings.eyeTextureHeight
                + " · 请求 " + EyeW + "x" + EyeH + " · FFR=Off(实际 " + ffrActual + ")";
            Debug.Log("[Pano] " + eye);
            StartCoroutine(Http.PostDiag(eye));
        }

        // ------------------------------------------------------------ 数据

        /// <summary>
        /// 把 APK 内置的**缩略图**释放到可写目录。
        ///
        /// 【v1.60 起只管缩略图，不再释放全景大图】
        ///
        /// 之前 APK 里塞了 84 张全景大图，共 1.38 GB，安装包 1.4 GB ——
        /// 首次启动还要再花 2~4 分钟把它们复制到可写目录。
        /// 现在「打开就自动下到本地」这条链路已经通了（OpenFlow →
        /// 没有本地文件就下载 → 存盘 → 以后直接读本地），
        /// 大图内置就是纯粹的双份占用：一份在 APK，一份在 /sdcard，
        /// 而两者内容完全一样。所以大图全部移出 APK，需要时按需下载。
        ///
        /// 留下的 84 张缩略图（共约 17 MB）是**故意留的**：
        /// 画布上要显示封面，而首屏一打开就该有封面。让 84 张缩略图
        /// 走网络会把首屏拖成一片灰块，这 17 MB 花得很值。
        ///
        /// 【为什么还要写清单】
        /// 清单是画布的数据源。没有它，本地库就是空的，
        /// 用户第一次装完看到的是一片空白。清单里的 tiers 依然指向服务器，
        /// 于是每一条都处于「本地没有，但知道去哪拿」的状态 ——
        /// 正好就是 OpenFlow 需要的输入。
        ///
        /// 【为什么缩略图失败不算错】
        /// 封面缺一张，卡片显示占位底色（Gallery 里已经处理），
        /// 点开之后照样能下大图。不该因为一张小图把启动卡住。
        /// </summary>
        IEnumerator EnsureBundledPano()
        {
            string src = System.IO.Path.Combine(Application.streamingAssetsPath, "pano");
            string srcManifest = System.IO.Path.Combine(src, "manifest.json");

            string json = null;
            yield return StartCoroutine(ReadStreaming(srcManifest, delegate (byte[] b)
            {
                if (b != null && b.Length > 0) json = System.Text.Encoding.UTF8.GetString(b);
            }));
            if (string.IsNullOrEmpty(json)) { Debug.LogWarning("[Pano] 内置清单缺失，跳过释放"); yield break; }

            PanoManifest man = null;
            try { man = JsonUtility.FromJson<PanoManifest>(json); } catch (Exception) { }
            if (man == null || man.scenes == null || man.scenes.Length == 0)
            {
                Debug.LogWarning("[Pano] 内置清单解析为空，跳过释放");
                yield break;
            }

            string dstManifest = LocalStore.ManifestPath();
            string dstDir = LocalStore.Root();
            if (string.IsNullOrEmpty(dstManifest) || string.IsNullOrEmpty(dstDir)) yield break;

            int pack = man._pack;

            // 记住内置包号：清空本地库时要把这个号写回清单，
            // 否则下次启动会认为「从来没释放过」，把清单又灌一遍。
            _bundledPack = pack;

            // ---- 只收集缩略图
            //
            // 这里**刻意不收集 tiers 里的 file**。v1.59 及以前两者一起收，
            // 是因为大图也在 APK 里；现在大图不在，去读只会得到 null，
            // 然后被计进 bad，最后连清单都写不下去（bad != 0 就不落清单）——
            // 那会让本地库永远是空的。
            var files = new List<string>(man.scenes.Length);
            foreach (var s in man.scenes)
            {
                if (s == null) continue;
                if (!string.IsNullOrEmpty(s.thumb)) files.Add(s.thumb);
            }

            // 已经有本地库（用户下过图、或旧版本释放过大图）时：
            // 只补缺失的缩略图，清单**绝不能覆盖** —— 那会把用户已经下好的
            // 本地条目（file:// 路径）全冲掉，等于把库清空。
            bool haveManifest = System.IO.File.Exists(dstManifest);

            Debug.Log("[Pano] 释放内置缩略图 " + files.Count + " 个"
                + (haveManifest ? "（已有清单，只补图）" : "（首次，建清单）"));
            int ok = 0, bad = 0;

            for (int i = 0; i < files.Count; i++)
            {
                if (i % 8 == 0)
                    _overlay.ShowLoading("准备封面 " + (i + 1) + "/" + files.Count, i / (float)files.Count);

                string target = System.IO.Path.Combine(dstDir, files[i]);

                // 断点续传：已有且非空就跳过
                bool already = false;
                try
                {
                    already = System.IO.File.Exists(target) && new System.IO.FileInfo(target).Length > 0;
                }
                catch (Exception) { }

                if (already) { ok++; continue; }

                byte[] data = null;
                yield return StartCoroutine(ReadStreaming(System.IO.Path.Combine(src, files[i]), b => data = b));

                if (data == null || data.Length == 0) { bad++; continue; }

                try { System.IO.File.WriteAllBytes(target, data); ok++; }
                catch (Exception e) { bad++; Debug.LogWarning("[Pano] 写入失败 " + files[i] + " : " + e.Message); }

                yield return null;      // 每写完一个让一帧，别把主线程焊死
            }

            // 【清单只在「本来没有」的时候写】
            // 已有清单说明本地库是用户的状态，用 APK 里那份去覆盖等于清空。
            if (!haveManifest)
            {
                try { System.IO.File.WriteAllText(dstManifest, json); }
                catch (Exception e) { Debug.LogWarning("[Pano] 写内置清单失败：" + e.Message); }
            }

            _overlay.HideLoading();
            Debug.Log("[Pano] 内置封面释放完成 ok=" + ok + " bad=" + bad + " pack=" + pack);
        }


        /// <summary>读 StreamingAssets（Android 上是 APK 内的 jar 路径，必须走 UnityWebRequest）。</summary>
        static IEnumerator ReadStreaming(string path, Action<byte[]> done)
        {
            using (var req = UnityWebRequest.Get(path))
            {
                yield return req.SendWebRequest();
                if (req.isNetworkError || req.isHttpError) { done(null); yield break; }
                done(req.downloadHandler.data);
            }
        }

        IEnumerator BootFlow(bool initial)
        {
            _mode = Mode.Boot;
            _overlay.HideError();
            _overlay.HideTool();
            _gallery.SetVisible(false);

            // 内置资源优先：第一次装完就能离线看全部 84 个场景
            yield return StartCoroutine(EnsureBundledPano());

            // ---- 头显本地图库优先
            //
            // 全景图现在住在头显里（/storage/emulated/0/Android/data/.../files/pano/），
            // 不再依赖电脑上有没有开服务。先把本地的读出来。
            var local = LocalStore.BuildItems();
            if (local.Count > 0)
            {
                _overlay.ShowLoading("读取头显本地图库…", 0.2f);
                yield return null;
            }

            // ---- 电脑上的服务作为补充
            //
            // 连不上也不该让 App 变成黑屏：本地库有货就照常用。
            // 这条路留着，是因为电脑上那 84 张还没搬过来。
            var bases = new List<string>();
            string custom = ReadCustomBase();
            if (!string.IsNullOrEmpty(custom)) bases.Add(custom);
            foreach (var b in FallbackBases) if (!bases.Contains(b)) bases.Add(b);

            string json = null;
            string lastErr = null;

            foreach (var b in bases)
            {
                _overlay.ShowLoading("正在连接 " + HostOf(b), -1f);
                yield return StartCoroutine(Http.GetText(b + "manifest.json",
                    delegate (string t) { json = t; _base = b; },
                    delegate (string e) { lastErr = e; }));
                if (json != null) break;
            }

            var remote = new List<PanoItem>();
            if (json != null)
            {
                PanoManifest manifest = null;
                try { manifest = JsonUtility.FromJson<PanoManifest>(json); }
                catch (Exception e) { Debug.LogWarning("[Pano] 清单解析失败：" + e.Message); }
                if (manifest != null) remote = PanoModel.Build(manifest, _base);
            }

            // 留一份远程清单：删本地副本后要用它重合并，不能指望这一刻网络还在。
            //
            // 【只在新清单真的拿到了才替换】MergeItems 的顺序**完全由远程清单决定**，
            // 所以这份东西就是画布顺序的基准。原来无条件赋值：网络一断
            // remote 是空列表，基准被清掉，顺序退化成「按本地清单排」；
            // 等网络恢复又变回远程顺序 —— 用户看到的就是列表「自己跳了一下」。
            // 保留上一份基准，断网时顺序照样稳定（只是那一份可能略旧）。
            if (remote.Count > 0) _remoteItems = remote;

            _items = MergeItems(local, _remoteItems);

            if (_items.Count == 0)
            {
                Fail("没有可看的全景", (lastErr ?? "本地图库是空的") +
                     "\n本地图库：/storage/emulated/0/Android/data/com.wangguan.pano/files/pano" +
                     "\n也可以用 720yun 链接现场抓一张。");
                yield break;
            }

            _gallery.SetItems(_items);
            _overlay.HideLoading();
            _overlay.SetStatusShown(true);
            _gallery.SetVisible(true);
            _mode = Mode.Gallery;
            _retry = delegate { StartCoroutine(BootFlow(false)); };
            XRInput.ArmCalibration();   // 这一刻用户正对着卡片、手柄朝前，才是校准的好时机

            _overlay.Toast(string.Format("本地 {0} 张 · 共 {1} 张", local.Count, _items.Count), 3.2f);

            if (initial)
            {
                // 【剪贴板启动自检】
                // Java 插件（Assets/Plugins/Android/PanoClip.jar）是这一版的关键改动：
                // 之前在 C# 里直接 Call<string> 读剪贴板，会把进程打崩（SIGSEGV）。
                // 这里启动后主动读一次，把结果写进诊断 —— **不用用户做任何操作**
                // 就能确认插件有没有被正确打进包里、剪贴板里到底有没有链接。
                try
                {
                    string clip = DeviceClipboard.Read();
                    Http.SaveDiagLocal("[UNITY] CLIP-TEST · 插件" + (DeviceClipboard.PluginAvailable ? "ok" : "不可用")
                        + " · 长度" + (clip == null ? 0 : clip.Length)
                        + " · " + (string.IsNullOrEmpty(clip) ? "(空)" : clip.Substring(0, Mathf.Min(60, clip.Length))));
                }
                catch (Exception e)
                {
                    Http.SaveDiagLocal("[UNITY] CLIP-TEST · 异常 " + e.GetType().Name);
                }

                // 自动导入钩子：文件里有链接就自动抓一次（实机验证用）
                string autoUrl = ReadAutoImport();
                if (!string.IsNullOrEmpty(autoUrl))
                {
                    Http.SaveDiagLocal("[UNITY] AUTO-IMPORT · " + autoUrl);
                    StartImport(autoUrl);
                }

                // 手柄能力只在启动时报一次：没有 logcat，这是唯一能确认按键映射的机会。
                // 同时把姿态节点名报出来 —— 显示 "Head" 才说明头追真的进来了。
                string drv = XRInput.Describe() + " · pose=" + HeadPose.Source;
                Debug.Log("[Pano] " + drv);
                StartCoroutine(Http.PostDiag("[UNITY] GALLERY · " + _items.Count + " 张 · 本地 " + local.Count
                    + " · " + drv + " · IPD=" + IpdText() + " · 眼" + EyeText() + " · 屏" + Screen.currentResolution.refreshRate + "Hz"
                    + " · PXR:" + (FindObjectOfType<Unity.XR.PXR.PXR_Manager>() != null ? "有" : "无")
                    + " · fps:" + Application.targetFrameRate
                    + " · vS:" + QualitySettings.vSyncCount));
            }
        }

        /// <summary>
        /// 自动导入钩子（实机验证用）。
        ///
        /// 头显上没法用 adb 模拟 XR 控制器 —— 「长按触摸板开面板 → 扳机确认」
        /// 这套交互没法远程触发，所以整条抓取链路只能靠人肉点。
        /// 把链接写进 files/autoimport.txt，下次启动就会自动抓一次，
        /// 抓完自动删文件（不会重复跑）。
        ///
        /// 用 adb 就能触发：
        ///   adb shell "echo https://www.720yun.com/t/xxxx &gt; /storage/emulated/0/Android/data/com.wangguan.pano/files/autoimport.txt"
        /// </summary>
        string ReadAutoImport()
        {
            try
            {
                string p = System.IO.Path.Combine(Application.persistentDataPath, "autoimport.txt");
                if (!System.IO.File.Exists(p)) return null;
                string s = System.IO.File.ReadAllText(p).Trim();
                try { System.IO.File.Delete(p); } catch { }
                return string.IsNullOrEmpty(s) ? null : s;
            }
            catch { return null; }
        }

        /// <summary>
        /// 合并「本地库」和「服务器清单」，产出画布列表。
        ///
        /// 【铁律：顺序只由服务器清单决定，本地只决定「这一格显示什么版本」】
        ///
        /// v1.60 及以前是「本地清单整段在前 + 远程清单整段在后」，
        /// 这条规则在「打开就自动下到本地」上线之后彻底坏了：
        /// 用户点开第 47 张，它被写进本地清单，下次一合并就**跑到第 1 位**。
        /// 用户的原话是「下载后连顺序和位置都变了，只该多个本地标和删除键」。
        ///
        /// 所以现在改成：
        ///   1. 先按 **remote 的顺序** 铺满整个列表（服务器清单是稳定权威，
        ///      实测内置清单与服务端清单 84 条逐条同序）；
        ///   2. 同一个 slug 在本地有能播的版本，就把那一格**换成**本地版本 ——
        ///      位置还是 remote 那个位置，只是 URL 从 http 变 file://；
        ///   3. remote 里没有、本地独有的（720yun 现场导入的）**追加到末尾**，
        ///      按本地清单顺序 —— 这样它们的位置也稳定，不会每次刷新乱跳。
        ///
        /// 结果是：下载、删除副本、清空、刷新列表之后，每张卡都待在它原来的格子里，
        /// 变的只有徽标和删除键。
        /// </summary>
        static List<PanoItem> MergeItems(List<PanoItem> local, List<PanoItem> remote)
        {
            // 本地能播的索引：只有 LocalReady 的才有资格占据某一格。
            // 只查清单会把「清单留着、文件被删」的幽灵条目顶上来，打开就是黑屏。
            var localOk = new Dictionary<string, PanoItem>();
            if (local != null)
            {
                foreach (var it in local)
                {
                    if (it == null || string.IsNullOrEmpty(it.Slug)) continue;
                    if (!it.LocalReady()) continue;
                    localOk[it.Slug] = it;
                }
            }

            var list = new List<PanoItem>();
            var used = new HashSet<string>();

            // ---- 1) 权威顺序：远程清单
            if (remote != null)
            {
                foreach (var r in remote)
                {
                    if (r == null || string.IsNullOrEmpty(r.Slug)) continue;
                    if (!used.Add(r.Slug)) continue;          // 远程自己重复了，只留第一条

                    PanoItem l;
                    list.Add(localOk.TryGetValue(r.Slug, out l) ? l : r);
                }
            }

            // ---- 2) 本地独有：追加到末尾
            if (local != null)
            {
                foreach (var it in local)
                {
                    if (it == null || string.IsNullOrEmpty(it.Slug)) continue;
                    if (!used.Add(it.Slug)) continue;
                    // 走到这里说明远程清单里没有它（或是不可播的幽灵条目）。
                    // 本地能播就放，不能播也放 —— 否则 720yun 导入后
                    // 若服务器恰好挂了，用户会以为导入失败。
                    list.Add(it);
                }
            }

            return list;
        }

        static string ReadCustomBase()
        {
            try
            {
                string p = System.IO.Path.Combine(Application.persistentDataPath, "server.txt");
                if (!System.IO.File.Exists(p)) return null;
                string s = System.IO.File.ReadAllText(p).Trim();
                if (s.Length == 0) return null;
                if (!s.EndsWith("/")) s += "/";
                return s;
            }
            catch { return null; }
        }

        static string HostOf(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            var u = url.Replace("http://", "").Replace("https://", "");
            int slash = u.IndexOf('/');
            return slash > 0 ? u.Substring(0, slash) : u;
        }

        void Fail(string title, string body)
        {
            _mode = Mode.Error;
            if (_gallery != null) _gallery.SetVisible(false);
            if (_overlay != null) _overlay.ShowError(title, body);
            if (_retry == null) _retry = delegate { StartCoroutine(BootFlow(false)); };

            // 【失败也必须留下痕迹】
            // 之前 Fail 只弹面板、不写诊断，于是「导入面板一直转圈」这种失败
            // 在诊断文件里一行记录都没有 —— 排查时只能靠猜。
            // 错误面板在头显上一闪而过，用户多半来不及读字。
            try
            {
                Http.SaveDiagLocal("[UNITY] FAIL · " + title + " · "
                    + (body ?? "").Replace("\n", " ").Replace("\r", " "));
            }
            catch { }
        }

        /// <summary>
        /// 连覆盖层都建不起来时的最后手段：直接在相机前摆一块面板。
        /// 这一步再失败，就只剩 Debug.LogError 了 —— 但那也比静默黑屏强。
        /// </summary>
        void Fatal(string title, string body = null)
        {
            _mode = Mode.Error;
            if (_gallery != null) _gallery.SetVisible(false);

            if (_overlay != null)
            {
                _overlay.HideLoading();
                _overlay.ShowError(title, body ?? "");
                return;
            }

            try
            {
                var c = Ui.NewCanvas("FatalCanvas", _cam.transform, new Vector2(900f, 420f), new Vector3(0f, 0f, 0.9f), _cam);
                var rt = c.GetComponent<RectTransform>();
                Ui.Panel(rt, "Bg", 0f, 0f, 880f, 380f, new Color(0.06f, 0.03f, 0.03f, 0.95f));
                Ui.Panel(rt, "Accent", -437f, 0f, 6f, 380f, Ui.Danger);
                Ui.Label(rt, "T", 0f, 130f, 820f, 60f, title, 34, Ui.Danger);
                Ui.Label(rt, "B", 0f, -30f, 800f, 220f, body ?? "", 22, Ui.Paper);
            }
            catch (Exception e)
            {
                Debug.LogError("[Pano] 错误面板都建不起来：" + e);
            }
        }

        // ------------------------------------------------------------ 打开全景

        void Open(int index)
        {
            if (_items == null || index < 0 || index >= _items.Count) return;

            // 【批量同步中：本地的随便开，要现下的拦住】
            //
            // 原来这里是「同步中就一律不许开图」。那在「后台下载」的语义下说不通 ——
            // 用户点「全部下载」就是为了腾出手去干别的，结果连已有本地副本的图都打不开。
            //
            // 现在的判据是「这张图需不需要现下」：
            //   · LocalReady() 为真 → 走系统播放器，不碰网络、不和同步抢带宽，放行；
            //   · 需要现下 → 拦。因为 OpenFlow 会弹全屏 loading 面板，
            //     和后台进度环抢同一块画布，而且两条大图下载会互相拖慢。
            //     实测同步跑 37 MB 的图要 90 秒，再叠一条并发只会更糟。
            if (_syncing)
            {
                var it = _items[index];
                bool ready = it != null && it.LocalReady();
                if (!ready)
                {
                    _overlay.Toast("后台下载中，还剩 " + Mathf.Max(0, _syncTotal - _syncDone)
                        + " 张 · 这张下完就能看", 2.6f);
                    return;
                }
            }

            if (_load != null) StopCoroutine(_load);
            _load = StartCoroutine(OpenFlow(index));
        }

        /// <summary>
        /// 把当前选中的那张图**下载到头显本地**，之后就不依赖电脑了。
        ///
        /// 【为什么需要这一步】需求是「全景图存在 VR 眼镜里」。
        /// 但原来那 84 张图是在电脑上的服务器里 —— 电脑不开机就看不了。
        /// 720yun 导入那条路只能搬新抓的图，老的这批得走这条路才能搬过来。
        ///
        /// 【下哪一档】按当前画质设置挑，跟播放时用的是同一档。
        /// 8K 一张 128 MB，全档位都存的话几十张就是几个 GB，头显吃不下。
        /// 存哪一档之后播哪一档 —— 清单里就只登记这一项。
        ///
        /// 【已经在本地的不重复下】省流量也省时间。
        /// </summary>
        void DownloadToHeadset()
        {
            if (_items == null || _items.Count == 0) return;
            int index = _gallery.Index;
            if (index < 0 || index >= _items.Count) return;

            var item = _items[index];

            // 【按档位判断，不是「有就行」】
            // 本地只存过 4K、而这条现在能提供 10K 时，必须重下 ——
            // 否则永远停在 4K（用户报的「下载到头显没下最高分辨率」就是这个）。
            int have = LocalStore.LocalMaxWidth(item.Slug);
            int want = item.TierCount > 0 ? item.TierW[0] : 0;
            if (have > 0 && have >= want)
            {
                _overlay.Toast("已经是最高档（" + (have / 1024) + "K）", 2f);
                return;
            }

            // 【存进头显的一律是最高档】
            // 历史上这里按「当前画质档」挑，画质设成 8K 时存下来的就是 8K
            // —— 用户的原话是「并没有把最高分辨率的下载下来」。
            // 本地存档只存一份，存低了以后就再也拿不到高分辨率，所以这里取 tier 0。
            // 档位数组是从高到低排的，0 就是这一条能提供的最大尺寸。
            int tier = 0;
            if (item.TierCount == 0) { _overlay.Toast("这张图没有可用的档位", 2f); return; }

            if (_load != null) StopCoroutine(_load);
            _load = StartCoroutine(DownloadFlow(item, tier));
        }

        IEnumerator DownloadFlow(PanoItem item, int tier)
        {
            bool ok = false;
            yield return StartCoroutine(DownloadOne(item, tier, r => ok = r));
            if (ok)
                _overlay.Toast("已存进头显：" + item.Title, 3f);
        }

        /// <summary>
        /// 下载一张到头显。抽出来是为了让批量同步能复用同一套逻辑。
        /// </summary>
        /// <param name="done">回调：这一张是否成功</param>
        /// <param name="background">
        /// true = 后台下载：不弹全屏 loading，进度交给画布下方的环形盘。
        ///
        /// 【为什么这个开关必须有】
        /// 同一个方法被两条路用：单张「下载到头显」（用户主动、期待立刻看到进度条）
        /// 和批量同步（用户要的是「一边看一边下」）。前者需要模态进度，后者绝不能有。
        /// 用一个布尔区分，比复制一份下载逻辑安全得多 —— 两份实现必然会在某次改动后分叉。
        /// </param>
        IEnumerator DownloadOne(PanoItem item, int tier, Action<bool> done, bool background = false)
        {
            _overlay.HideError();
            if (!background)
                _overlay.ShowLoading("下载到头显 · " + Ui.Ellipsis(item.Title, 12), 0f);

            byte[] pano = null;
            string err = null;
            // 【必须把进度接出来】16K 一张 30 MB，Wi-Fi 上要好几秒。
            // 不接进度的话，转场黑幕上那根条会一直停在 0，看起来像卡死。
            yield return StartCoroutine(Http.GetBytes(item.TierUrl[tier],
                delegate (byte[] b) { pano = b; },
                delegate (string e) { err = e; },
                delegate (float pr) { if (!background) _overlay.UpdateLoading(pr); }));

            if (pano == null || pano.Length == 0)
            {
                if (!background) _overlay.HideLoading();
                _overlay.Toast("下载失败：" + (err ?? "未知原因"), 3f);
                if (done != null) done(false);
                yield break;
            }

            // 缩略图单独下：失败也不影响全景入库，缩略图只是列表里那张小图。
            byte[] thumb = null;
            if (!string.IsNullOrEmpty(item.ThumbUrl))
                yield return StartCoroutine(Http.GetBytes(item.ThumbUrl,
                    delegate (byte[] b) { thumb = b; },
                    delegate (string e) { thumb = null; }));

            // 文件名用 slug + 档位标签：同一张图存不同档位不会互相覆盖，
            // 而重下同一档位是覆盖（省空间）。
            string ext = ".jpg";
            string panoName = SafeName(item.Slug) + "_" + (item.TierTag != null ? item.TierTag[tier] : "img") + ext;
            string thumbName = SafeName(item.Slug) + "_thumb" + ext;

            string savedPano = LocalStore.WriteFile(panoName, pano);
            if (string.IsNullOrEmpty(savedPano))
            {
                if (!background) _overlay.HideLoading();
                _overlay.Toast("存不进头显（空间不足？）", 3f);
                if (done != null) done(false);
                yield break;
            }

            string savedThumb = thumb != null ? LocalStore.WriteFile(thumbName, thumb) : null;

            if (!LocalStore.StoreServerItem(item, tier, savedPano, savedThumb))
            {
                if (!background) _overlay.HideLoading();
                _overlay.Toast("写不进清单", 3f);
                if (done != null) done(false);
                yield break;
            }

            // 【把内存里这一条就地转成本地】
            //
            // 这一步在 v1.60 从「顺手做的优化」变成了**流程必需**：
            // OpenFlow 下完图之后要立刻用 item.LocalReady() 复查一次，
            // 判据是 TierUrl[0] 是不是 file:// 且文件存在。
            // 如果不在这里改字段，复查必然失败，明明已经存好了却报「存不到头显」。
            //
            // 复用 CacheToLocal 里同样的改写逻辑，但那边是多一次网络下载的版本，
            // 这里字节已经在手上，直接改字段即可。
            string lb = LocalStore.BaseUrl();
            if (!string.IsNullOrEmpty(lb) && item.TierCount > tier)
            {
                item.TierUrl = new[] { lb + savedPano };
                item.TierW = new[] { item.TierW[tier] };
                item.TierH = new[] { item.TierH[tier] };
                item.TierTag = new[] { item.TierTag[tier] };
                item.TierBytes = new[] { (long)pano.Length };
                if (!string.IsNullOrEmpty(savedThumb)) item.ThumbUrl = lb + savedThumb;
            }

            if (!background) _overlay.HideLoading();

            // 徽标立刻亮起来：只重刷当前页的本地标记，不重建列表。
            // 不刷的话用户要等下次刷新列表才看到「本地」二字，会以为没下成功。
            if (_gallery != null) _gallery.RefreshLocalMarks();

            StartCoroutine(Http.PostDiag("[UNITY] DOWNLOAD · " + item.Slug + " · "
                + (pano.Length / 1024) + "KB · 本地可播 " + LocalStore.PlayableCount() + "/" + LocalStore.Count() + " 张"));
            if (done != null) done(true);
        }

        /// <summary>
        /// 把服务器上的全景批量下载到头显。
        ///
        /// 【为什么值得做】需求是「全景下载到 VR 眼镜保存，眼镜读本地」。
        /// 只做「下载选中那一张」的话，电脑不开机还是看不了其余的 ——
        /// 头显里存的永远只有一两张。全量同步才是这条需求的完整形态。
        ///
        /// 【空间够吗】头显实测可用 64 GB，84 张 8K 约 900 MB，占用不到 1.5%。
        ///
        /// 【为什么串行不并发】实测这台机器上并发下载 84 张缩略图是全失败的
        /// （带宽/连接数都顶不住）。串行稳，每张之间还能更新进度。
        /// </summary>
        IEnumerator SyncAllFlow()
        {
            if (_items == null || _items.Count == 0) yield break;

            _syncing = true;
            _syncDone = 0;
            _syncTotal = 0;

            // 【后台下载：不再用全屏 loading】
            //
            // 原来是 _overlay.ShowLoading(...) 铺满视野 —— 那是「模态」的形态：
            // 用户既看不见画布、也没法做别的事，只能在原地等几分钟。
            // 改成后台之后，进度全部走画布下方那个环形盘，
            // 「全部下载」按下去只弹一句 toast，画布继续可浏览、可翻页。
            _overlay.Toast("开始后台下载，看下方进度环", 2.4f);
            if (_gallery != null) _gallery.SetSyncProgress(0f);

            // 【同步 = 巡检 + 补齐到最高档】
            //
            // 原来只有「本地没有这张」才下。问题是本地可能只存过 4K，
            // 而清单里早就有了 10K —— 于是本地永远停在 4K，用户怎么看都是低分辨率。
            // 现在逐条比档位：本地已有的宽度 < 这条能提供的最大宽度，就重下最高档。
            //
            // 顺带把「选哪一档」统一成最高档（tier 0），不再看旧的画质档。
            var todo = new List<PanoItem>();
            var tiers = new List<int>();
            int alreadyBest = 0;

            for (int i = 0; i < _items.Count; i++)
            {
                var it = _items[i];
                if (it == null || string.IsNullOrEmpty(it.Slug)) continue;
                if (!IsRemote(it)) continue;                   // 只同步服务器上的

                int want = it.TierCount > 0 ? it.TierW[0] : 0;
                int have = LocalStore.LocalMaxWidth(it.Slug);

                if (want <= 0) continue;
                if (have >= want) { alreadyBest++; continue; } // 已经是最高档

                todo.Add(it);
                tiers.Add(0);
            }

            if (todo.Count == 0)
            {
                // 【必须复位 _syncing】原来这里是裸的 yield break，
                // _syncing 一直停在 true —— 之后再点一次「全部下载」
                // 只会得到「正在同步中」，同步永远起不来了。
                // 用户看到的是「按钮点了没反应」，和真正的一键下载 bug
                // 长得一模一样，排查时极易混淆。
                FinishSync(0, 0, false);
                _overlay.Toast("全部 " + alreadyBest + " 张都已是最高档", 2.6f);
                yield break;
            }

            _syncTotal = todo.Count;
            Debug.Log("[Pano] 巡检：需补齐 " + todo.Count + " 张，已是最高的 " + alreadyBest + " 张");
            if (_gallery != null)
            {
                _gallery.SetSyncProgress(0f);
                _gallery.SetSyncCaption("0 / " + todo.Count + " 张");
            }

            int ok = 0, bad = 0;
            for (int i = 0; i < todo.Count; i++)
            {
                bool good = false;
                yield return StartCoroutine(DownloadOne(todo[i], tiers[i], r => good = r, true));
                if (good) ok++; else bad++;
                _syncDone = i + 1;
                // 进度按「已完成张数 / 总数」推。分母用 todo.Count 而不是 ok+bad，
                // 这样环只会单调前进，不会因为某张失败而倒退。
                if (_gallery != null)
                {
                    _gallery.SetSyncProgress(_syncDone / (float)todo.Count);
                    _gallery.SetSyncCaption(_syncDone + " / " + todo.Count + " 张");
                }

                // 每 5 张写一次诊断：卡死时最后一行就是「卡在哪一张」。
                // 不带这一条，卡住之后日志里只剩一堆 OBS，完全看不出进度。
                if (i % 5 == 0 || i == todo.Count - 1)
                    Http.SaveDiagLocal("[UNITY] SYNC-PROG · " + (i + 1) + "/" + todo.Count
                        + " · 成功" + ok + " 失败" + bad);
            }

            // 【清理必须无条件跑到】
            //
            // 原来这段就在 for 之后平铺着。协程中途被 StopCoroutine（用户按菜单键中止、
            // 或切到别的流程）时，这一段根本不会执行 —— _syncing 永远停在 true，
            // 之后再点「全部下载」只会得到「正在同步中」，这个功能彻底废掉，
            // 而表现和「一键下载没反应」一模一样，极难区分。
            // Unity 协程不允许把 yield return 放进 try/finally，所以改成
            // 「正常结束走这里 + 中止路径显式调用同一个方法」两条路都覆盖。
            FinishSync(ok, bad, true);
        }

        /// <summary>
        /// 同步收尾：复位状态、刷新列表、给出结论。**幂等**，可以在任何路径重复调。
        /// </summary>
        void FinishSync(int ok, int bad, bool rebuild)
        {
            _syncing = false;
            _sync = null;
            _syncTotal = 0;
            _syncDone = 0;
            if (_gallery != null) _gallery.SetSyncProgress(-1f);   // 负数 = 隐藏进度环
            _overlay.HideLoading();
            _overlay.SetStatusShown(true);

            if (rebuild)
            {
                // 顺序仍由远程清单决定（见 MergeItems），重建不会打乱位置。
                _items = MergeItems(LocalStore.BuildItems(), _remoteItems);
                if (_gallery != null) _gallery.SetItems(_items);

                Debug.Log("[Pano] 巡检完成：成功 " + ok + " 张，失败 " + bad + " 张");
                _overlay.Toast("同步完成 · 成功 " + ok + " 张"
                    + (bad > 0 ? "，失败 " + bad + " 张" : ""), 4f);
                StartCoroutine(Http.PostDiag("[UNITY] SYNC · 成功 " + ok + " 失败 " + bad
                    + " · 本地可播 " + LocalStore.PlayableCount() + "/" + LocalStore.Count() + " 张"));
            }
        }

        /// <summary>这条是服务器上的（本地条目的 URL 以 file:// 开头）。</summary>
        static bool IsRemote(PanoItem item)
        {
            if (item == null || item.TierUrl == null || item.TierUrl.Length == 0) return false;
            for (int i = 0; i < item.TierUrl.Length; i++)
            {
                string u = item.TierUrl[i];
                if (string.IsNullOrEmpty(u)) continue;
                return !u.StartsWith("file://");
            }
            return false;
        }

        /// <summary>把 slug 变成能安全当文件名的字符串。</summary>
        static string SafeName(string slug)
        {
            if (string.IsNullOrEmpty(slug)) return "img";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < slug.Length; i++)
            {
                char c = slug[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                       || (c >= '0' && c <= '9') || c == '-' || c == '_';
                sb.Append(ok ? c : '_');
            }
            return sb.ToString();
        }

        /// <summary>
        /// 打开某一张：**准备好本地文件 → 黑幕转场 → 拉起系统全景播放器**。
        ///
        /// 【为什么是这条路】
        /// 自渲染（球体 + 自己解码 16K）在 G2 上跑不到 75fps，这一条已经反复实测确认：
        /// MaxTex 16384 时 22.3ms，各向异性 16、mip、Multiview 全开后也只能到
        /// 「赤道顺滑、两极发抖」的程度。系统相册自带的全景播放器是 PICO 自己
        /// 用 native 管线写的，帧率稳、清晰度够，而且在同样的硬件上它就是比我们快 ——
        /// 那就没有必要再自己造一遍。我们负责「把图准备好、把门敲开」。
        ///
        /// 【为什么不传远程 URL 让它自己下】
        /// 播放器要的是**本地文件路径**。而且需求本身就是「优先本地、没有就先下下来」，
        /// 缓存逻辑在我们这边，播放器不该知道服务器地址。
        ///
        /// 【黑幕转场是干什么的】
        /// 从我们的画布切到别人的 Activity，中间必然会闪一下（我们的进程退到后台、
        /// 它的首帧还没上来）。直接切就是一次「黑一下再亮」，看着像崩了。
        /// 所以先把整屏压黑、在上面画进度条和「下一张的信息」，
        /// 等播放器起来、我们再回来时再撤掉 —— 观感就从「闪黑」变成「转场」。
        /// </summary>
        IEnumerator OpenFlow(int index)
        {
            var item = _items[index];
            if (item == null) yield break;

            // ---- 1) 确保本地文件就绪
            //
            // 判据是 LocalReady()：URL 是 file:// **且文件真的还在**。
            // 只查清单不查文件是不够的 —— 用户可能在文件管理器里删过图，
            // 那种情况下传一个不存在的路径给播放器，它会给一个空白画面，
            // 比直接说「这张要先下载」更糟。
            if (!item.LocalReady())
            {
                // 【必须先把远程地址找回来】
                //
                // v1.60 把内置大图移出了 APK，但 APK 里的 manifest.json 还在
                // （它是画布的数据源）。于是「没有本地文件」的条目有两种形态：
                //   a) 本来就是远程条目 —— TierUrl 是 http://...，直接用；
                //   b) 从内置清单继承来的条目 —— TierUrl 是 file://....jpg，
                //      而那个文件从来没被释放过。
                // 对 b) 直接下载会读到「本地文件不存在」，然后整条流程失败。
                // 所以这里查一次 _remoteItems，拿到同名 slug 的远程条目再下。
                if (!IsRemote(item))
                {
                    var rem = FindRemote(item.Slug);
                    if (rem != null && rem.TierCount > 0)
                    {
                        Http.SaveDiagLocal("[UNITY] FALLBACK-REMOTE · " + item.Slug);
                        // 就地换成远程形态：档位、URL、尺寸全部取远程那份。
                        // 换完之后 item 就是一条正常的远程条目，后面的下载/缓存逻辑
                        // 一个字都不用改。_items 指向的就是这个对象，
                        // 所以下载完成后 CacheToLocal 的「就地转本地」也会落在同一处。
                        item.TierUrl = rem.TierUrl;
                        item.TierW = rem.TierW;
                        item.TierH = rem.TierH;
                        item.TierTag = rem.TierTag;
                        item.TierBytes = rem.TierBytes;
                        if (!string.IsNullOrEmpty(rem.ThumbUrl)) item.ThumbUrl = rem.ThumbUrl;
                    }
                    else
                    {
                        // 连远程都没有 —— 空清单或服务器不可达。
                        // 这种情况重试也没用，必须让人知道。
                        Fail("这张图本地没有、也连不上服务器",
                             (item.Title ?? item.Slug) +
                             "\n\n本地清单里有它，但图文件不在头显上；" +
                             "\n服务器上也没找到同名条目。");
                        yield break;
                    }
                }

                int tier = item.PickTier(TexWidth, 0);
                if (tier < 0) { Fail("这张图没有可用档位", item.Slug); yield break; }

                _overlay.ShowLoading("下载 " + Ui.Ellipsis(item.Title, 12), 0f);

                bool ok = false;
                yield return StartCoroutine(DownloadOne(item, tier, r => ok = r));

                _overlay.HideLoading();
                if (!ok) { Fail("这张图打不开", item.Title + "\n下载失败，检查服务器或网络。"); yield break; }

                // DownloadOne 成功后会把 item 就地转成本地（见它末尾那段改写）。
                // 万一它没转（下载成功但写盘失败），这里再确认一次，
                // 免得把远程 URL 当路径塞给播放器。
                if (!item.LocalReady())
                {
                    Fail("存不到头显", (item.Title ?? item.Slug) + "\n本地存储写入失败。");
                    yield break;
                }
            }

            // ---- 2) 黑幕转场
            //
            // 标题/档位给「正在打开的这一张」，下一张的信息由 Overlay 自己算好显示，
            // 用户在这几百毫秒里能看到自己点的对不对、后面那张是什么。
            _overlay.BeginHandoff(item.Title, item.TierCount > 0 ? item.TierTag[0] : "", NextTitle(index));
            yield return null;                      // 至少让黑幕渲染出去一帧

            // ---- 3) 拉起系统播放器
            string path = Http.ToPath(item.TierUrl[0]);
            string err = DeviceShell.OpenPano(path);

            if (!string.IsNullOrEmpty(err))
            {
                // 播放器没起来：立刻撤黑幕，把原因说清楚。
                // 这一步失败是**真的失败**，必须有可见反馈，不能只写日志。
                _overlay.EndHandoff();
                Fail("打不开全景播放器", err + "\n\n图片在头显上的位置：\n" + path);
                yield break;
            }

            _index = index;
            _tier = 0;
            _externalIndex = index;
            _awaitingExternal = true;
            _launchAt = Time.unscaledTime;
            _externalRunning = false;
            _mode = Mode.External;
            _load = null;
            _retry = delegate { Open(_index); };

            _gallery.SetVisible(false);
            _overlay.SetStatusShown(false);         // 转场期间也不要那行诊断字
            if (_pointer != null) _pointer.SetShown(false);

            Http.SaveDiagLocal("[UNITY] OPEN-EXT · " + item.Slug + " · " + path);
        }

        /// <summary>
        /// 在启动时拉到的那份远程清单里找同名条目。
        ///
        /// 只在「本地文件不在、需要重新下载」时用。用 _remoteItems 而不是
        /// 现去请求服务器，是因为这张清单在 BootFlow 里已经拿到了；
        /// 而且即使此刻网络断了，只要 BootFlow 那次成功过，这里就还能用 ——
        /// 否则「打开一张图」这个动作就凭空多了一次网络依赖。
        /// </summary>
        PanoItem FindRemote(string slug)
        {
            if (string.IsNullOrEmpty(slug) || _remoteItems == null) return null;
            for (int i = 0; i < _remoteItems.Count; i++)
            {
                var r = _remoteItems[i];
                if (r != null && r.Slug == slug && IsRemote(r)) return r;
            }
            return null;
        }

        /// <summary>下一张的标题，给转场 HUD 用。到头了就回绕到第一张。</summary>
        string NextTitle(int index)
        {
            if (_items == null || _items.Count == 0) return "";
            int n = _items.Count;
            for (int k = 1; k <= n; k++)
            {
                int j = (index + k) % n;
                if (j == index) break;
                var it = _items[j];
                if (it != null && !string.IsNullOrEmpty(it.Title)) return it.Title;
            }
            return "";
        }

        /// <summary>
        /// 播放器回来了，撤黑幕、回画布。
        ///
        /// 什么时候算「回来了」：我们的进程重新拿到焦点。
        /// EditGizmo：G2 上播放器是独立 Activity，按返回键（或它自己退出）
        /// 都会把我们重新带到前台，触发 OnApplicationFocus(true)。
        /// 这条路径比轮询 dumpsys 可靠得多，也不额外耗电。
        /// </summary>
        void ExitExternal(string why)
        {
            _overlay.EndHandoff();
            _awaitingExternal = false;
            _externalRunning = false;
            _overlay.SetStatusShown(true);

            // 从全景返回：把画布转到当前视线正中再显示。
            // 否则用户转过身之后会背对画布，看到一片黑以为宕机（用户原话）。
            //
            // 【v1.64 只登记意图，不当场摆，也不当场显示】原因见 _alignPending 的注释：
            // 这个回调比 HeadPose.LateUpdate 早，此刻的 cam.forward 是挂起前的旧姿态。
            // 真正摆放放到 LateUpdate 里、姿态已就绪之后再执行；画布也在那时才显示，
            // 否则用户会先看到一眼「画布在旧位置」再被瞬移，比晚一帧出现更难受。
            _alignPending = true;
            _alignSince = Time.unscaledTime;
            if (_pointer != null) _pointer.SetShown(true);
            if (_textHud != null) _textHud.SetChromeVisible(true);

            // 选中停在刚看的那一张，方便接着往下翻
            if (_externalIndex >= 0 && _externalIndex < _items.Count)
            {
                _gallery.SyncTo(_externalIndex);
                _index = _externalIndex;
            }
            _externalIndex = -1;
            _mode = Mode.Gallery;
            _retry = delegate { Open(_index); };

            // 关掉输入 0.45 秒，见 _inputGateUntil 的注释 ——
            // 不加这一条，回画布会立刻自己重开一张图。
            _inputGateUntil = Time.unscaledTime + 0.45f;

            Http.SaveDiagLocal("[UNITY] BACK-EXT · " + why);
        }

        /// <summary>
        /// 发过 Intent 但一直没失去焦点 —— 说明播放器根本没起来。
        ///
        /// 【为什么要这个兜底】
        /// startActivity 不抛异常只代表 Intent 被系统收下了。如果目标 Activity
        /// 在我们发出之后立刻因为自己的原因退出，我们可能压根收不到
        /// 「pause → resume」这一对回调，画面就会永远停在黑幕上。
        /// 这条超时把「黑幕卡死」变成一个可恢复的状态。
        /// </summary>
        void TickExternalLaunch()
        {
            if (!_awaitingExternal || _externalRunning) return;
            if (Time.unscaledTime - _launchAt < LaunchGrace) return;

            _overlay.EndHandoff();
            _awaitingExternal = false;
            _mode = Mode.Gallery;
            // 与 ExitExternal 同一条规矩：先登记对齐意图，等姿态就绪后再摆画布并显示。
            _alignPending = true;
            _alignSince = Time.unscaledTime;
            _overlay.SetStatusShown(true);
            if (_pointer != null) _pointer.SetShown(true);
            if (_textHud != null) _textHud.SetChromeVisible(true);
            _overlay.Toast("播放器没有起来，已返回画布", 2.6f);
            _inputGateUntil = Time.unscaledTime + 0.45f;
            Http.SaveDiagLocal("[UNITY] OPEN-EXT-FAIL · 焦点未丢失");
        }

        /// <summary>
        /// 把刚下载到的字节存进头显本地库，并把内存里这一条就地转成「本地」。
        ///
        /// 【为什么要在内存里就地换掉】
        /// 用户看完关掉这张图回到画布，卡片上要立刻出现「本地」标识。
        /// 如果只写文件不改 _items，那得等下次启动重新读清单才看得见 ——
        /// 用户会以为「点了但没存」。
        ///
        /// 【为什么缩略图不单独下一次】
        /// 卡片上的缩略图本来就有自己的缓存（Gallery.RequestThumb）。
        /// 这里为了「本地也能显示封面」把远程缩略图也存一份，但**失败不算错** ——
        /// 封面只是列表装饰，不该因为一张小图没下到就判定整次缓存失败。
        /// 缩略图走的是 GetBytes，本地已有同名文件时会被覆盖（省空间）。
        /// </summary>
        void CacheToLocal(PanoItem item, int tier, byte[] pano)
        {
            try
            {
                string panoName = SafeName(item.Slug) + "_" + (item.TierTag != null ? item.TierTag[tier] : "img") + ".jpg";

                // 本地已经有一份更大的就不要再写：重下同一张时，用低档覆盖高档是倒退。
                int have = LocalStore.LocalMaxWidth(item.Slug);
                int incoming = item.TierW != null ? item.TierW[tier] : 0;
                if (have > 0 && have >= incoming) return;

                string savedPano = LocalStore.WriteFile(panoName, pano);
                if (string.IsNullOrEmpty(savedPano))
                {
                    Debug.LogWarning("[Pano] 缓存失败（写不进文件）· " + item.Slug);
                    return;
                }

                // 缩略图：本地还没有才去下，已经有就复用（省一次请求）
                string thumbName = SafeName(item.Slug) + "_thumb.jpg";
                string thumbPath = LocalStore.FilePath(thumbName);
                bool thumbExists = false;
                try { thumbExists = !string.IsNullOrEmpty(thumbPath) && System.IO.File.Exists(thumbPath); }
                catch (Exception) { }

                string thumbUrl = item.ThumbUrl;
                bool needThumb = !thumbExists && !string.IsNullOrEmpty(thumbUrl);

                // 清单只登记一次，缩略图名先写进去（文件晚一点到也没关系，
                // 下次启动读到 thumb 但文件不存在时，Gallery 显示占位底色，不会崩）。
                if (!LocalStore.StoreServerItem(item, tier, savedPano, needThumb || thumbExists ? thumbName : null))
                {
                    Debug.LogWarning("[Pano] 清单写入失败 · " + item.Slug);
                    return;
                }

                // 补下封面：独立协程，失败静默。封面只是列表装饰，不该拦住看图。
                if (needThumb) StartCoroutine(FetchThumb(item, thumbUrl, thumbName));

                // 【内存里就地转成本地】
                // 只改这一条的字段，不重建列表 —— 重建会打断正在进行的加载协程。
                // 「是不是本地」由 URL 是否是 file:// 表达（IsRemote 的约定），
                // 所以这里改 URL 就等于改状态，不需要另立一个标志位。
                string lb = LocalStore.BaseUrl();
                item.TierUrl = new[] { lb + savedPano };
                item.TierW = new[] { item.TierW[tier] };
                item.TierH = new[] { item.TierH[tier] };
                item.TierTag = new[] { item.TierTag[tier] };
                item.TierBytes = new[] { (long)pano.Length };
                if (needThumb || thumbExists) item.ThumbUrl = lb + thumbName;

                Http.SaveDiagLocal("[UNITY] CACHE · " + item.Slug + " · "
                    + (pano.Length / 1024) + "KB · 本地可播 " + LocalStore.PlayableCount() + "/" + LocalStore.Count() + " 张");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Pano] 缓存异常 · " + item.Slug + " · " + e.Message);
            }
        }

        /// <summary>补下封面小图。失败静默 —— 封面掉了不该弹任何提示。</summary>
        IEnumerator FetchThumb(PanoItem item, string url, string thumbName)
        {
            byte[] bytes = null;
            yield return StartCoroutine(Http.GetBytes(url,
                delegate (byte[] b) { bytes = b; },
                delegate (string e) { bytes = null; }));

            if (bytes != null && bytes.Length > 0) LocalStore.WriteFile(thumbName, bytes);
        }

        /// <summary>
        /// 档位选择的宽度上限：**16K**。
        ///
        /// 自渲染下线之后这个常量只剩一个用处 —— OpenFlow 里 PickTier 的宽度上限，
        /// 也就是「下载到本地时挑哪一档」。取 16K 的理由：
        ///   · 系统播放器用的是 PICO 自己的 native 管线，16K 它扛得住
        ///     （实测 16384×8192 的 JPEG 直接打开、球面清晰）；
        ///   · 内置资源已经不再打进 APK，下到本地存最高档意味着以后
        ///     完全离线也能有最好的画质，而不用再回头找服务器。
        /// 以前这里还兼着「CapTexture 的降采样阈值」，那条路已经删了。
        /// </summary>
        const int TexWidth = 16384;

        /// <summary>画布上显示用的档位标签。跟 TexWidth 一起改。</summary>
        const string TexLabel = "16K";


        // ------------------------------------------------------------ 每帧

        // ------------------------------------------------------------ 生命周期
        //
        // 【这两个回调是「全景播完了、回到画布」的唯一可靠信号】
        //
        // 系统播放器是独立的 Activity。它起来时我们 pause + 失去焦点，
        // 它退出时（用户按返回键，或它自己结束）我们 resume + 重新拿到焦点。
        // 这条路径比轮询 dumpsys / ActivityManager 可靠得多，也不耗电。
        //
        // 【为什么两个都写】
        // 实测 PICO 的固件在「从 VR Activity 返回」时，两个回调不保证都触发：
        // 有时只有 focus，有时只有 pause/resume。两个都接、都做同一件事，
        // 并且 ExitExternal 本身是幂等的（不在 External 态就什么都不做），
        // 就不会出现「回来一次被处理两遍」的问题。

        void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus) OnReturnedToApp("focus");
            else OnLeftApp();
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused) OnReturnedToApp("resume");
            else OnLeftApp();
        }

        /// <summary>离开前台：如果正在等播放器起来，这一刻就算确认它起来了。</summary>
        void OnLeftApp()
        {
            if (!_awaitingExternal) return;
            _awaitingExternal = false;
            _externalRunning = true;
            Http.SaveDiagLocal("[UNITY] EXT-RUNNING · 已切到系统播放器");
        }

        /// <summary>回到前台：撤黑幕、回画布。幂等 —— 不在 External 态就直接返回。</summary>
        void OnReturnedToApp(string why)
        {
            if (_mode != Mode.External) return;
            // 刚发完 Intent 还没真正切走的那一瞬间也可能来一次 focus=true，
            // 这时候撤黑幕就等于把转场撕了，还会立刻退回画布。
            if (_awaitingExternal && !_externalRunning) return;
            ExitExternal(why);
        }

        /// <summary>
        /// 执行一次「按当前视线摆画布」。
        ///
        /// 【为什么只能是 LateUpdate，而且必须排在最晚】
        /// 1) 本类的执行顺序是 33000，HeadPose 是 32000 —— 保证进到这里时
        ///    本帧姿态已经写进相机，读到的 cam.forward 就是用户此刻真实朝向。
        /// 2) 用户从播放器出来那一瞬间，HeadPose 可能还没采到新姿态（输入源在重枚举）。
        ///    所以先主动催一次 SampleNow()，拿不到就等下一帧，绝不拿旧姿态摆。
        /// 3) 只摆一次：_alignPending 置 false 之后不再动画布，
        ///    用户后续转头画布纹丝不动 —— 这正是用户要的「转向后画布停在原处」。
        /// </summary>
        void LateUpdate()
        {
            if (!_alignPending) return;
            if (_gallery == null || _cam == null) { _alignPending = false; return; }

            // 姿态优先由本帧 LateUpdate 提供；还没就位就强制补采一次。
            var head = _cam.GetComponent<HeadPose>();
            if (head != null && !HeadPose.Fresh) head.SampleNow();

            // 仍拿不到姿态（输入源还在重枚举）：等一下，但别无限等 ——
            // 0.5 秒还拿不到就按现有姿态硬摆，保证画布一定会出现，
            // 不能因为姿态接口抽风就把用户永远晾在黑屏里。
            bool ok = head == null || HeadPose.Fresh;
            if (!ok && Time.unscaledTime - _alignSince < 0.5f) return;

            _alignPending = false;
            _gallery.AlignToView(_cam);
            // 摆好之后才让它可见，避免第一帧画布出现在旧位置再被瞬移。
            _gallery.SetVisible(true);
            Http.SaveDiagLocal(ok
                ? "[UNITY] GAL-ALIGN · 按本帧姿态摆放"
                : "[UNITY] GAL-ALIGN · 姿态超时，按现有姿态摆放");
        }

        void Update()
        {
            float ms = Time.unscaledDeltaTime * 1000f;

            // 帧时间统计不只算观看态：画廊态才是用户抱怨卡顿的地方，
            // 只统计观看态等于把问题现场排除在诊断之外。
            _vSum += ms;
            _vCount++;
            if (ms > _vMax) _vMax = ms;

            // 选轴面板的数字必须是活的：手柄一动，点积就得跟着变。
            // 但也别每帧都刷 UI —— 文本重建会牵动动态字体图集。
            // 20Hz 足够人眼判断哪个分最高了。
            if (_mode == Mode.AxisPicker)
            {
                if (Time.unscaledTime > _axisNext)
                {
                    _axisNext = Time.unscaledTime + 0.05f;
                    RefreshAxisPicker();
                }
            }

            // 诊断行只在画廊刷新。观看态既不显示它，也不该每秒重建一次 Canvas 网格
            // （动态字体的文本重建还会牵动图集），那在 835 上是实打实的掉帧源。
            if (Time.unscaledTime > _statusNext)
            {
                // 两秒一次，不是每秒：状态行里有帧时间，秒级刷新看着跳，意义也不大。
                // 2 秒 → 3.5 秒：状态行是一整块 Canvas 文本，每次赋值都要重建网格 +
                // 重光栅化字形。实测画廊态偶发 26.8/40.0ms 尖峰，和这个节奏对得上。
                _statusNext = Time.unscaledTime + 3.5f;
                if (_vCount > 0) { _vAvgShown = _vSum / _vCount; _vMaxShown = _vMax; }
                _vSum = 0f; _vCount = 0; _vMax = 0f;
                if (_mode == Mode.Gallery && _gallery != null) _gallery.SetStatus(BuildStatus());
            }

            // GL 观测行十秒一次。「清」的计数只在探针期间有意义（探针一关就恒为 0），
            // 但「Unity 报错」这条计数是零开销的字符串匹配，一直开着有用。
            if (Time.unscaledTime > _glNext)
            {
                _glNext = Time.unscaledTime + 10f;
                Http.SaveDiagLocal("[UNITY] GL · Unity报错 " + _glUnityErr
                    + " 次（插件固有问题，每帧 1 次，与内容无关）");
            }

            // 实时观测行两秒一行：按键状态、帧时间、六轴点积、模式。
            // 这些是「体感不对但说不清哪里不对」时唯一能看的东西。
            // 之前 unity_log.txt 被 GL 错误刷满，崩溃前的日志全没了 ——
            // 现在 GL 错误被过滤掉了，这一行才能真正派上用场。
            if (Time.unscaledTime > _obsNext)
            {
                // 2 秒 → 5 秒：这一行要格式化六个浮点 + 拼十来个字段，
                // 2 秒一次在 GC 上不是零成本，而诊断本身不需要这么密。
                _obsNext = Time.unscaledTime + 5f;
                Http.SaveDiagLocal("[UNITY] OBS · 模式" + _mode
                    + " · 帧 " + (_vAvgShown > 0f ? _vAvgShown.ToString("0.0") + "/" + _vMaxShown.ToString("0.0") + "ms" : "—")
                    + " · BTN " + XRInput.Buttons
                    + " · 轴 " + XRInput.AxisScores
                    + " · 眼 " + EyeText()
                    + " · 本地" + LocalStore.PlayableCount() + "/" + LocalStore.Count());
            }

            // 画廊里每 8 秒问一次电脑：「有链接等着吗」。
            // 用户把链接贴到网页提交之后，头显这边得自己知道 ——
            // 否则他只能猜「到底收没收到」。有链接就弹一次提示，
            // 指的就是画廊底部那个看得见的「＋ 添加 720yun 链接」按钮。
            if (_mode == Mode.Gallery && Time.unscaledTime > _webNext)
            {
                _webNext = Time.unscaledTime + 8f;
                StartCoroutine(PollWebQuiet());
            }

            // 指针只在画廊出现：观看态要一片干净的画面，而且激光会「插进」全景里，看着像坏了。
            if (_pointer != null)
                _pointer.SetShown(_mode == Mode.Gallery);

            if (_mode == Mode.Error)
            {
                if (XRInput.TriggerDown || XRInput.MenuDown)
                {
                    var r = _retry;
                    if (_overlay != null) _overlay.HideError();
                    if (r != null) r();
                }
                return;
            }

            if (_mode == Mode.Boot) return;
            if (_gallery == null || _overlay == null) return;

            // 导入面板自己处理菜单键（取消），所以要在通用菜单键逻辑之前拦下来
            if (_mode == Mode.Import) { FrameImport(); return; }

            // 选轴面板同理：它要独占菜单键（取消）和扳机（确认）
            if (_mode == Mode.AxisPicker) { FrameAxisPicker(); return; }

            // 菜单键：短按与长按分开。
            //   短按 = 下载选中那一张到头显 / 从观看态退回画廊
            //   长按 1.5 秒 = 把服务器上的全景全部同步到头显
            // 为什么要长按：两个都是「下载」，做成同一个键的两种按法最省按键。
            // 触摸板那边已经占了短按（选轴）和长按（导入面板），正好错开。
            if (XRInput.MenuDown)
            {
                _menuSince = Time.unscaledTime;
                _menuUsed = false;
            }

            if (_menuSince > 0f)
            {
                if (!XRInput.MenuHeld)
                {
                    // 松手 = 短按
                    _menuSince = 0f;
                    if (!_menuUsed) MenuShort();
                    return;
                }
                if (!_menuUsed && Time.unscaledTime - _menuSince >= 1.5f)
                {
                    _menuUsed = true;
                    MenuLong();
                }
                return;   // 按住中，先什么都不做
            }

            // 【输入冷却】刚回画布的那几百毫秒里，手柄输入源可能还在重枚举，
            // 扳机会被抓成一次「刚按下」。这段时间只更新画面、不响应输入。
            // 放在菜单键处理之前 —— 否则假扳机没拦住，反而先被菜单键逻辑吃掉。
            if (Time.unscaledTime < _inputGateUntil)
            {
                // 冷却期内仍然要把画面刷出来（画布/状态行/激光都要正常），
                // 只是不让任何动作触发。
                if (_mode == Mode.Gallery && _gallery != null)
                {
                    if (_textHud != null)
                    {
                        _textHud.SetChromeVisible(true);
                        _textHud.SetTitle(_gallery.HudTitle, _gallery.HudSub);
                        _textHud.SetFooter(_gallery.HudFooter);
                    }
                    if (_pointer != null) _pointer.SetShown(true);
                }
                return;
            }

            if (_mode == Mode.Gallery) { TickClearArm(); FrameGallery(); }
            else if (_mode == Mode.External) TickExternalLaunch();
        }

        /// <summary>菜单键短按。</summary>
        void MenuShort()
        {
            // 同步进行中：菜单键改成「中止」。
            // 84 张 8K 串行下载要跑好几分钟，用户肯定想能随时停下。
            if (_syncing)
            {
                if (_sync != null) { StopCoroutine(_sync); _sync = null; }
                // 走统一的收尾：状态、面板、列表一次归位。
                // rebuild=true 让已经下好的那些张立刻亮出「本地」徽标。
                FinishSync(0, 0, true);
                _overlay.Toast("已中止同步", 2.2f);
                return;
            }

            if (_mode == Mode.Gallery) DownloadToHeadset();
            else StartCoroutine(BootFlow(false));
        }

        /// <summary>菜单键长按：把服务器上的全景全部同步到头显。</summary>
        void MenuLong()
        {
            if (_mode != Mode.Gallery) return;
            if (_syncing) { _overlay.Toast("正在同步中", 2f); return; }
            // 用独立的协程句柄：同步是长任务，不该被「打开某张图」打断。
            _sync = StartCoroutine(SyncAllFlow());
        }

        // ------------------------------------------------------------ 画廊

        void FrameGallery()
        {
            // 标题/副标题/页码都在 2.2 m 的近距层，这里每帧推一次（Hud 内部会判重）
            if (_textHud != null && _gallery != null)
            {
                _textHud.SetChromeVisible(true);
                _textHud.SetTitle(_gallery.HudTitle, _gallery.HudSub);
                _textHud.SetFooter(_gallery.HudFooter);
            }

            int hover = -1;
            int hoverBtn = -1;
            int hoverDel = -1;
            Vector3 hit = Vector3.zero;

            if (_pointer != null)
            {
                // 按钮条优先：它是「操作」入口，指到它就该亮它，
                // 而不是让下面那张卡片抢走高亮。
                hoverBtn = _gallery.HitTestButton(_pointer.Ray, out hit);
                if (hoverBtn < 0)
                {
                    // 删除键排在「卡片」之前：它几何上在卡片内部，
                    // 先判删除才能保证「指着删除按下去 = 删除」，而不是打开那张图。
                    hoverDel = _gallery.HitTestDelete(_pointer.Ray, out hit);
                    if (hoverDel < 0) hover = _gallery.HitTest(_pointer.Ray, out hit);
                }
                _pointer.SetTarget(hit, hover >= 0 || hoverBtn >= 0 || hoverDel >= 0);
            }

            // 【激光同步选中 —— 只同步「指到卡片」，且去掉了一切吸附动效】
            //
            // 上一轮把悬停选中整个拆掉，是为了干掉「磁力」；但拆干净之后
            // 光点指着卡片、选中框却停在别处，用户又说「要同步」。两者不矛盾：
            // 「磁力」的来源是**动效**，不是同步本身。
            //   · 选中卡片原来会 localScale 1.045 —— 光点扫过时卡片一张张弹起来，
            //     这才是「被磁铁吸」的观感。缩放已删（Gallery.ApplySelection）。
            //   · 按钮原来会 FocusButton，把焦点从卡片区整体搬走 ——
            //     这是另一半「磁」。现在只换颜色（SetHoverButton），不抢焦点。
            //
            // 【为什么要记 _lastSyncHover】
            // 方向键把选中移到别处时，光点还停在原来那张卡上。如果每帧无脑同步，
            // 选中会被立刻拽回去，方向键就废了。所以只在光点**换了目标**时同步 ——
            // 「指哪亮哪」成立，同时不跟方向键抢。
            _gallery.SetHoverButton(hoverBtn);

            if (hover >= 0 && hover != _lastSyncHover)
                _gallery.SyncTo(hover);
            _lastSyncHover = hover;

            // 载入中不响应扳机：进度条飘着的时候按一下扳机，
            // 会同时触发「打开某张图」和「全部下载」，两个长任务叠在一起。
            if (_overlay.Loading)
            {
                // 加载期间不认导航。顺手把方向解锁：否则按住触摸板熬过加载，
                // 进度条一消失就会立刻连发好几格。
                _navDir = 0;
                return;
            }

            if (XRInput.TriggerDown)
            {
                // 指到按钮：当场执行那个按钮。不经过焦点，所以不会有磁力，
                // 但「激光点按钮」的能力一点没少。
                if (hoverBtn >= 0)
                {
                    RunGalleryAction(_gallery.ButtonAction(hoverBtn));
                    return;
                }

                // 指到卡片上的删除键：删本地副本。
                if (hoverDel >= 0) { RemoveLocalCopy(hoverDel); return; }

                // 指到卡片：直接开。
                if (hover >= 0) { Open(hover); return; }

                // 什么都没指到：退回方向键焦点（可能在按钮条上，也可能是当前卡片）
                var act = _gallery.PendingAction;
                if (act != Gallery.GAction.None)
                {
                    RunGalleryAction(act);
                    return;
                }
                Open(_gallery.Index);
                return;
            }

            HandleGalleryNav();
            PadGesture();
        }

        /// <summary>
        /// 画廊按钮条上的四个动作。
        /// 全部走「看得见的按钮」，不再要求用户记住长按手势。
        /// </summary>
        void RunGalleryAction(Gallery.GAction act)
        {
            switch (act)
            {
                case Gallery.GAction.AddYun:
                    OpenImport();
                    break;

                case Gallery.GAction.DownloadAll:
                    if (_syncing)
                    {
                        _overlay.Toast("正在同步中", 2f);
                        break;
                    }
                    _sync = StartCoroutine(SyncAllFlow());
                    break;

                case Gallery.GAction.ClearLocal:
                    ClearAllLocalCopies();
                    break;

                case Gallery.GAction.Refresh:
                    _overlay.Toast("重新拉取列表…", 1.4f);
                    StartCoroutine(BootFlow(false));
                    break;
            }
        }

        /// <summary>
        /// 删掉某一张的本地副本，之后这一条会回落到远程源。
        /// </summary>
        /// <remarks>
        /// 【为什么不弹确认框】
        /// 删的是**副本**，不是原图：远程源还在，下次点开它会重新下载回来。
        /// 代价只是「再下一次网络」，不会丢任何东西。为了这个加一层确认弹窗，
        /// 反而让正常操作多两步。真正不可逆的是「清空全部」，那一个才需要确认。
        ///
        /// 【删完要重新合并列表】
        /// 删掉本地之后，这一条在 _items 里还挂着 file:// 的路径。
        /// 如果只把它从本地清单里抹掉而不动 _items，画布上那张卡会一直亮「本地」，
        /// 点开却读不到文件（黑屏）。所以删完立刻用「本地库 + 原远程清单」重新合并一次。
        /// </remarks>
        void RemoveLocalCopy(int index)
        {
            if (_items == null || index < 0 || index >= _items.Count) return;
            var item = _items[index];
            if (item == null || string.IsNullOrEmpty(item.Slug)) return;

            bool ok = LocalStore.Remove(item.Slug);
            if (!ok)
            {
                _overlay.Toast("这一张本地没有副本", 2f);
                return;
            }

            // 重新合并：本地库少了这一条，远程清单还在的话它会以「未缓存」的形态回来。
            // 顺序只由远程清单决定（见 MergeItems），所以这一张仍然待在原格，
            // 只是徽标和删除键消失 —— 这正是用户要的效果。
            // SetItems 内部按 slug 恢复选中，不需要再 MoveTo。
            _items = MergeItems(LocalStore.BuildItems(), _remoteItems);
            if (_gallery != null) _gallery.SetItems(_items);

            _overlay.Toast("已删除本地副本：" + Ui.Ellipsis(item.Title, 12), 2.4f);
            Http.SaveDiagLocal("[UNITY] UNCACHE · " + item.Slug + " · 本地剩 " + LocalStore.Count() + " 张");
        }

        /// <summary>
        /// 一键清除全部本地副本。
        ///
        /// 【必须二次确认】这是唯一不可逆的操作：清完之后，若远程服务也不可用
        /// （电脑没开机、换了网络），这些图就真的一张都打不开。
        ///
        /// 【为什么不用弹窗】Overlay 里没有通用的确认面板，只有一个语义是
        /// 「扳机重试」的错误面板 —— 把危险操作绑在扳机上是最糟的搭配。
        /// 这里改成**同一根按钮点两次**：第一次只变文案 + 进入 6 秒待确认态，
        /// 第二次才真删。误触一次不会有任何后果，而且不需要新增 UI 元素。
        /// </summary>
        void ClearAllLocalCopies()
        {
            if (_syncing)
            {
                _overlay.Toast("正在同步中，先等它结束", 2f);
                return;
            }

            int n = LocalStore.Count();
            if (n <= 0)
            {
                _overlay.Toast("本地没有副本", 2f);
                return;
            }

            // 第一下：只进待确认态
            if (!_clearArmed || Time.unscaledTime - _clearArmedAt > ClearArmSeconds)
            {
                _clearArmed = true;
                _clearArmedAt = Time.unscaledTime;
                if (_gallery != null) _gallery.SetArmClearLocal(true, n);
                _overlay.Toast("再按一次「清除本地副本」确认 · " + n + " 张", 4f);
                return;
            }

            // 第二下：必须真的隔了一小会儿才算「有意的第二次」。
            //
            // 【为什么加这道门槛】实测在真机上发生过一次误触：用户在「全部下载」
            // 和「清除本地副本」之间挪光点，扳机连按两下，第二次落在 200ms 内 ——
            // 于是 84 张本地图连同清单一起被清空。清除是唯一不可逆的操作，
            // 「连点两下」和「想了想再点一下」在语义上是完全不同的两件事，
            // 必须用时间把它们区分开。太快就当成连击，不执行。
            if (Time.unscaledTime - _clearArmedAt < ClearArmMinGap)
            {
                _overlay.Toast("太快了 · 确认请停一下再按", 2.2f);
                return;
            }
            _clearArmed = false;
            if (_gallery != null) _gallery.SetArmClearLocal(false, 0);
            DoClearAllLocalCopies();
        }

        /// <summary>确认臂的有效期。超时自动退回，避免几小时后误按一下就把库清了。</summary>
        const float ClearArmSeconds = 6f;

        /// <summary>
        /// 两次点按之间的最小间隔。低于它一律当成连击，不执行清除。
        /// 1.2 秒：手快的人刻意确认也来得及，晃光点时连点两下则必然被拦住。
        /// </summary>
        const float ClearArmMinGap = 1.2f;

        bool _clearArmed;
        float _clearArmedAt;

        /// <summary>确认态是否过期，过期就复位（Update 里调）。</summary>
        void TickClearArm()
        {
            if (!_clearArmed) return;
            if (Time.unscaledTime - _clearArmedAt <= ClearArmSeconds) return;
            _clearArmed = false;
            if (_gallery != null) _gallery.SetArmClearLocal(false, 0);
        }

        /// <summary>确认之后的实际清除动作。</summary>
        void DoClearAllLocalCopies()
        {
            // 【_bundledPack 为 0 时别把 0 写回去】
            //
            // ClearAll 会把整个库目录删空（连 manifest.json 一起），再写一份
            // 只有 _pack 的空清单。如果这一刻 _bundledPack 还没被赋值（比如
            // EnsureBundledPano 因为任何原因提前退出），写回去的就是 _pack=0，
            // 下次启动会认为「内置包从没释放过」，把 84 条清单再灌一遍 ——
            // 用户看到的是「清除之后，列表里又冒出一堆没下载的卡」。
            // 拿不到就沿用现有清单里的值，再拿不到就保守用 1（当前资源包号）。
            int keep = _bundledPack;
            if (keep <= 0)
            {
                var cur = LocalStore.LoadManifest();
                keep = cur != null && cur._pack > 0 ? cur._pack : 1;
            }

            int removed = LocalStore.ClearAll(keep);

            // 清空之后本地库是空的，所有条目回落到远程源。
            //
            // 【不要 MoveTo(0)】原来清完把光标踢回第一张，用户的感受是
            // 「清个副本，位置也给我弄没了」。SetItems 现在会按 slug 把当前格
            // 找回来（顺序只由远程清单决定，slug 必然还在），所以什么都不用做。
            _items = MergeItems(LocalStore.BuildItems(), _remoteItems);
            if (_gallery != null) _gallery.SetItems(_items);

            _overlay.Toast("已清除 " + removed + " 张本地副本", 3f);
            Http.SaveDiagLocal("[UNITY] CLEARALL · 清除 " + removed + " 张 · 剩 " + LocalStore.Count());
        }

        /// <summary>
        /// 触摸板的两段手势：
        ///   短按（松手在 0.8 秒内）→ 打开「选指向轴」面板。
        ///   长按（按住超过 0.8 秒）→ 打开「添加 720yun 链接」面板。
        ///
        /// 【为什么长按能区分开】
        /// 推杆时手指一定会压到触摸板，所以「按下」这个事件在导航过程中是常客。
        /// 判据不是「按没按」，而是「按了多久 + 杆有没有回中」：
        ///   · 短按要求杆回中（stick < 0.35），推杆过程中产生的按下会被忽略；
        ///   · 长按不要求杆回中，推着杆长按也算数（那正是想开面板的姿势）。
        ///
        /// 【为什么短按改成面板而不是「换一根轴」】
        /// 上一版是短按就盲目切到下一根轴。实测下来这是「遥感方向不正常」的帮凶：
        /// 用户看不到哪根轴更接近，只能一根根试；试错的结果还被写进文件永久锁死
        /// （实机就锁在了 +X 上，之后自动校准直接被跳过）。
        /// 现在改成面板：六根轴的实时点积全列出来，用户对着卡片看一眼就知道选哪根。
        /// </summary>
        void PadGesture()
        {
            if (XRInput.PadDown)
            {
                // 这次按下已经被导航判定成「方向键」（手指停在触摸板边沿），
                // 就不能再计入短按/长按 —— 否则按一下右移会顺带打开导入面板。
                // 注意顺序：FrameGallery 里 HandleGalleryNav 先跑、PadGesture 后跑，
                // 所以这里读到的 _navDir 已经是本次按下的结果。
                if (_navDir != 0) { _padSince = 0f; _padUsed = true; return; }

                _padSince = Time.unscaledTime;
                _padUsed = false;
                _padStuck = 0f;
            }

            if (_padSince <= 0f) return;

            if (!XRInput.PadHeld)
            {
                // 松手：没到长按阈值、且杆是回中的，才算「短按」
                float held = Time.unscaledTime - _padSince;
                _padSince = 0f;
                _padStuck = 0f;
                if (!_padUsed && held < 0.8f && XRInput.Stick.magnitude < 0.35f) ShortPress();
                return;
            }

            // 【设备误报保护】
            // PICO 的触摸板「按下」状态在这台固件上会长时间保持 true。
            // 一旦为真，0.8 秒后必然触发长按 → 自动打开导入面板。
            // 而打开面板会去读剪贴板，那条路径以前会直接崩掉整个进程 ——
            // 于是 App 变成「启动 → 崩溃 → 系统重启 → 再崩」的循环。
            //
            // 判据：按下状态一直不松、且推杆也没动 —— 这不是人手按着，
            // 是设备状态卡住了。超过 2.5 秒就作废这一次按下，等真的松手重来。
            if (XRInput.Stick.magnitude < 0.35f)
            {
                _padStuck += Time.unscaledDeltaTime;
                if (_padStuck > 2.5f)
                {
                    _padSince = 0f;
                    _padStuck = 0f;
                    return;
                }
            }
            else
            {
                _padStuck = 0f;
            }

            if (!_padUsed && Time.unscaledTime - _padSince >= 0.8f)
            {
                _padUsed = true;
                _padSince = 0f;
                LongPress();
            }
        }

        /// <summary>短按触摸板：打开「选指向轴」面板（可视化，带实时点积）。</summary>
        void ShortPress()
        {
            OpenAxisPicker();
        }

        // ------------------------------------------------------------ 选指向轴

        /// <summary>选轴面板的行：六根方向轴 + 「视线」+ 「自动校准」。</summary>
        const int AxisRows = 8;
        const int AxisAutoRow = 7;      // 最后一行 = 恢复自动校准
        int _axisSel;
        float _axisNext;

        // 面板每 50ms 刷一次，这两个数组必须复用。
        // 每次 new 都会在托管堆上留垃圾，VR 里 GC 一跑就是一帧的卡顿 ——
        // 面板本身是为了治卡顿而加的，不能自己再制造卡顿。
        readonly string[] _axisLabels = new string[AxisRows];
        readonly string[] _axisScores = new string[AxisRows];

        void OpenAxisPicker()
        {
            if (_mode == Mode.External || _mode == Mode.Import) return;

            _mode = Mode.AxisPicker;
            _axisSel = XRInput.CurrentAxis;
            if (_axisSel < 0 || _axisSel > XRInput.GazeAxis) _axisSel = 0;
            _gallery.SetVisible(false);
            if (_pointer != null) _pointer.SetShown(false);
            _overlay.SetStatusShown(false);
            _overlay.HideTool();
            RefreshAxisPicker();
        }

        void CloseAxisPicker()
        {
            _overlay.HideAxisPicker();
            _gallery.SetVisible(true);
            if (_pointer != null) _pointer.SetShown(true);
            _overlay.SetStatusShown(true);
            _mode = Mode.Gallery;
        }

        /// <summary>刷新选轴面板上的实时点积。每帧都要刷 —— 数字是活的。</summary>
        void RefreshAxisPicker()
        {
            if (_mode != Mode.AxisPicker) return;

            int best = XRInput.BestLiveAxis;

            for (int i = 0; i < AxisRows; i++)
            {
                if (i < XRInput.AxisCount)
                {
                    _axisLabels[i] = XRInput.AxisNameOf(i) + (i == best ? "　← 推荐" : "");
                    float v = XRInput.LiveScore(i);
                    _axisScores[i] = (v >= 0f ? "+" : "") + v.ToString("0.00");
                }
                else if (i == XRInput.GazeAxis)
                {
                    _axisLabels[i] = "视线（光标跟头）";
                    _axisScores[i] = "";
                }
                else
                {
                    _axisLabels[i] = "自动校准（清掉手动设置）";
                    _axisScores[i] = "";
                }
            }

            _overlay.ShowAxisPicker(_axisLabels, _axisScores, _axisSel, best);
        }

        /// <summary>选轴面板里的按键。</summary>
        void FrameAxisPicker()
        {
            if (XRInput.MenuDown) { CloseAxisPicker(); return; }

            int dx, dy;
            if (Nav(out dx, out dy, true) && dy != 0)
            {
                _axisSel = Mathf.Clamp(_axisSel + (dy < 0 ? -1 : 1), 0, AxisRows - 1);
                RefreshAxisPicker();
                return;
            }

            if (XRInput.TriggerDown)
            {
                if (_axisSel == AxisAutoRow)
                {
                    XRInput.ResetToAuto();
                    _overlay.Toast("已恢复自动校准", 2f);
                }
                else
                {
                    XRInput.SetPointerAxis(_axisSel);
                    _overlay.Toast("指向轴 → " + XRInput.AxisLabel(), 2f);
                }
                CloseAxisPicker();
            }
        }

        /// <summary>长按触摸板：打开添加链接面板。</summary>
        void LongPress()
        {
            OpenImport();
        }

        // ------------------------------------------------------------ 导入 720yun

        /// <summary>
        /// 电脑网页端提交链接后，头显从这里取。
        ///
        /// 【为什么不写死 IP】写死的 IP 在换个网络（家里、办公室、热点）就失效了，
        /// 而这个功能恰恰是「头显没网、只有电脑在旁边」时最常用的。
        /// 所以改成：先读 server.txt（用户可配），再按已知的服务器 IP 拼，
        /// 端口固定 8001（上传服务就是它）。
        ///
        /// 【peek 与 consume 分开】
        /// 队列服务有两个端点：
        ///   · /yun720/queue —— 只看不拿，链接还留在队列里；
        ///   · /yun720/next  —— 拿一条并从队列里删掉。
        /// 原来一打开面板就直接 next，结果用户还没确认导入，链接已经没了 ——
        /// 试一次失败就没法重试，排查时尤其折磨人。
        /// 现在打开面板先 peek，用户按下扳机真的开始抓了才 consume。
        /// </summary>
        public static string WebQueueUrl
        {
            get { return QueueOrigin() + "/yun720/queue"; }
        }

        /// <summary>真正取走一条链接（会从服务器队列里删掉）。</summary>
        public static string WebQueueNextUrl
        {
            get { return QueueOrigin() + "/yun720/next"; }
        }

        /// <summary>队列服务的 origin，形如 http://192.168.1.21:8001</summary>
        static string QueueOrigin()
        {
            // 1) server.txt 里若写了完整队列地址，直接用
            try
            {
                string p = System.IO.Path.Combine(Application.persistentDataPath, "queue_url.txt");
                if (System.IO.File.Exists(p))
                {
                    string s = System.IO.File.ReadAllText(p).Trim();
                    if (s.Length > 0)
                    {
                        if (!s.EndsWith("/")) s += "/";
                        return s.Substring(0, s.Length - 1);   // 去掉末尾的斜杠
                    }
                }
            }
            catch { }

            // 2) 从已知的主机地址拼（剥掉末尾的 /assets/ 之类，只留 origin）
            //    注意端口要换成 8001：全景静态资源在 8000，上传/队列服务在 8001，
            //    是同一个 python 进程开的两个端口。
            foreach (var b in ServerHosts())
            {
                string origin = HostOf(b);
                if (string.IsNullOrEmpty(origin)) continue;
                int colon = origin.LastIndexOf(':');
                if (colon > 0) origin = origin.Substring(0, colon);
                return "http://" + origin + ":8001";
            }

            return "http://192.168.1.21:8001";
        }

        /// <summary>所有已知的服务器主机（含用户自定义的），按优先级排。</summary>
        static List<string> ServerHosts()
        {
            var list = new List<string>();
            string custom = ReadCustomBase();
            if (!string.IsNullOrEmpty(custom)) list.Add(HostOf(custom));
            foreach (var b in FallbackBases)
            {
                string h = HostOf(b);
                if (!string.IsNullOrEmpty(h) && !list.Contains(h)) list.Add(h);
            }
            return list;
        }

        void OpenImport()
        {
            if (_mode == Mode.External || _mode == Mode.Import) return;

            _mode = Mode.Import;
            _gallery.SetVisible(false);
            if (_pointer != null) _pointer.SetShown(false);
            _overlay.HideLoading();

            _clipUrl = DeviceClipboard.Read();
            _webUrl = null;
            _importSel = 0;
            _importLayer = ImportLayer.Source;

            RefreshSourcePanel();
            StartCoroutine(PollWebLink());
        }

        void CloseImport()
        {
            _overlay.HideTool();
            _overlay.SetStatusShown(true);
            _gallery.SetVisible(true);
            _typedId = null;
            _mode = Mode.Gallery;
        }

        /// <summary>
        /// 刷新第 0 层（选来源）的三行。
        ///
        /// 【为什么只显示状态，不显示链接内容】
        /// 用户反馈「会显示剪切板的内容，与页面文字重叠了」。
        /// 根因是原来把剪贴板原文（60 来个字符）直接铺在 840 宽的面板上，
        /// 必然压到旁边的说明文字。
        /// 现在每行只给「名字 + 状态」，链接原文只活在 App 内部：
        /// 用户按扳机确认后，App 直接拿内部记住的那条去抓，中间不经过屏幕。
        /// </summary>
        void RefreshSourcePanel()
        {
            _sourceLabels[0] = "网页提交";
            _sourceStatus[0] = string.IsNullOrEmpty(_webUrl) ? "暂无" : "有 1 条待处理";

            _sourceLabels[1] = "剪贴板";
            _sourceStatus[1] = string.IsNullOrEmpty(_clipUrl) ? "空" : "已就绪";

            _sourceLabels[2] = "手动输入";
            _sourceStatus[2] = "逐字键入";

            _overlay.ShowTool(_sourceLabels, _sourceStatus, _importSel);
        }

        /// <summary>
        /// 去电脑上问一次「有没有人提交了链接」。
        /// 这条路是为了长链接：720yun 的作品 ID 有 11 位，在头显里没法手打，
        /// 手机上复制好再粘过来更现实；而电脑上直接开网页提交最顺手。
        /// 电脑不在局域网、或者服务没开，都不影响剪贴板那条路。
        /// </summary>
        IEnumerator PollWebLink()
        {
            string body = null;
            // 用 peek（/yun720/queue）而不是 next —— 这里只是「看一眼有没有」，
            // 真正开始抓的时候才消费。链接在用户确认前一直留在服务器队列里。
            yield return StartCoroutine(Http.GetText(WebQueueUrl,
                delegate (string t) { body = t; },
                delegate (string e) { body = null; }));

            if (!string.IsNullOrEmpty(body))
            {
                // {"queue":[{"url":"..."}]} —— 取第一个 url 字段
                _webUrl = ExtractJsonString(body, "url");
            }

            if (_mode == Mode.Import && _importLayer == ImportLayer.Source) RefreshSourcePanel();
        }

        /// <summary>
        /// 静默地看一眼网页队列。
        ///
        /// 用 peek 不消费 —— 用户还没按扳机确认，链接必须留在队列里。
        /// 有新链接时提示一次；被取走之后自动恢复，下一条来了还会再提示。
        /// </summary>
        IEnumerator PollWebQuiet()
        {
            string body = null;
            yield return StartCoroutine(Http.GetText(WebQueueUrl,
                delegate (string t) { body = t; },
                delegate (string e) { body = null; }));

            if (string.IsNullOrEmpty(body)) { _webPending = false; yield break; }

            bool has = !string.IsNullOrEmpty(ExtractJsonString(body, "url"));
            if (has && !_webPending)
            {
                _webPending = true;
                if (_overlay != null)
                    _overlay.Toast("网页端有链接待处理　·　按 ＋ 添加 720yun 链接", 3.5f);
            }
            else if (!has)
            {
                _webPending = false;
            }
        }

        /// <summary>
        /// 从一段 JSON 里抠出某个键的字符串值。
        /// 只处理「"key":"value"」这种最朴素的形态，够用且不用引 JSON 库。
        /// </summary>
        static string ExtractJsonString(string body, string key)
        {
            if (string.IsNullOrEmpty(body)) return null;
            try
            {
                int i = body.IndexOf("\"" + key + "\"");
                if (i < 0) return null;
                int q = body.IndexOf(':', i);
                if (q < 0) return null;
                int a = body.IndexOf('"', q + 1);
                if (a < 0) return null;
                int b = body.IndexOf('"', a + 1);
                if (b < a) return null;
                return body.Substring(a + 1, b - a - 1);
            }
            catch { return null; }
        }

        /// <summary>网页端来源：先消费一条链接（这时才从服务器队列里删），再开始抓。</summary>
        void StartImportFromQueue()
        {
            _overlay.HideTool();
            _overlay.ShowLoading("取链接…", 0f);
            StartCoroutine(ImportFromQueue());
        }

        IEnumerator ImportFromQueue()
        {
            _mode = Mode.Boot;

            string body = null;
            yield return StartCoroutine(Http.GetText(WebQueueNextUrl,
                delegate (string t) { body = t; },
                delegate (string e) { body = null; }));

            string url = ExtractJsonString(body, "url");
            if (string.IsNullOrEmpty(url))
            {
                Fail("网页端队列是空的", "在电脑上打开 http://电脑IP:8001/ 提交一条 720yun 链接。");
                yield break;
            }

            _webUrl = url;
            StartImport(url);
        }

        /// <summary>导入面板里的按键。</summary>
        /// <summary>
        /// 导入面板的按键。第 0 层选来源，第 1 层逐字键入。
        /// </summary>
        void FrameImport()
        {
            if (XRInput.MenuDown)
            {
                // 菜单键：第 1 层退回第 0 层，第 0 层退出面板
                if (_importLayer == ImportLayer.Keys)
                {
                    _importLayer = ImportLayer.Source;
                    RefreshSourcePanel();
                    return;
                }
                CloseImport();
                return;
            }

            int dx, dy;
            bool moved = Nav(out dx, out dy, true);

            if (_importLayer == ImportLayer.Keys) { FrameKeys(dx, dy, moved); return; }

            // 第 0 层：↑↓ 在三个来源之间选
            if (moved && dy != 0)
            {
                int sel = (_importSel + (dy < 0 ? -1 : 1) + 3) % 3;
                if (sel != _importSel)
                {
                    _importSel = sel;
                    RefreshSourcePanel();
                    _overlay.Toast(_sourceLabels[sel], 1.2f);
                }
                return;
            }

            if (XRInput.TriggerDown)
            {
                switch (_importSel)
                {
                    case 0:     // 网页提交
                        if (string.IsNullOrEmpty(_webUrl))
                        {
                            _overlay.Toast("网页端还没有提交链接", 2f);
                            return;
                        }
                        StartImportFromQueue();
                        return;

                    case 1:     // 剪贴板
                        if (string.IsNullOrEmpty(_clipUrl))
                        {
                            _overlay.Toast("剪贴板里没有链接", 2f);
                            return;
                        }
                        StartImport(_clipUrl);
                        return;

                    default:    // 手动输入 → 进第 1 层
                        _importLayer = ImportLayer.Keys;
                        _keyZone = KeyZone.Sets;
                        _keySet = 1;          // 默认小写：720yun 的 ID 大多是字母
                        _keyCell = 0;
                        _keyAction = 1;
                        _typedId = "t/";       // 用户只需要敲后面的作品 ID
                        RefreshKeys();
                        return;
                }
            }
        }

        /// <summary>
        /// 第 1 层：逐字符键入链接。
        ///
        /// 三个焦点区，从上到下：
        ///   字符集标签 → 字符网格 → 底部按钮（退格 / 开始导入 / 返回）
        /// ↑↓ 在区与区之间走，←→ 在区内部走，扳机是「选中」。
        /// </summary>
        void FrameKeys(int dx, int dy, bool moved)
        {
            if (moved && dx != 0)
            {
                if (_keyZone == KeyZone.Sets)
                {
                    _keySet = (_keySet + (dx > 0 ? 1 : -1) + Overlay.KeySetCount) % Overlay.KeySetCount;
                    _keyCell = 0;
                    RefreshKeys();
                }
                else if (_keyZone == KeyZone.Grid)
                {
                    int col = _keyCell % Overlay.KeyCharCols;
                    int row = _keyCell / Overlay.KeyCharCols;
                    col = (col + (dx > 0 ? 1 : -1) + Overlay.KeyCharCols) % Overlay.KeyCharCols;
                    _keyCell = ClampKeyCell(row * Overlay.KeyCharCols + col);
                    RefreshKeys();
                }
                else
                {
                    _keyAction = Mathf.Clamp(_keyAction + (dx > 0 ? 1 : -1), 0, Overlay.KeyActionCount - 1);
                    RefreshKeys();
                }
                return;
            }

            if (moved && dy != 0)
            {
                if (_keyZone == KeyZone.Sets)
                {
                    if (dy > 0) { _keyZone = KeyZone.Grid; _keyCell = 0; RefreshKeys(); }
                }
                else if (_keyZone == KeyZone.Grid)
                {
                    int row = _keyCell / Overlay.KeyCharCols;
                    int col = _keyCell % Overlay.KeyCharCols;
                    if (dy > 0)
                    {
                        if (row < Overlay.KeyCharRows - 1)
                            _keyCell = ClampKeyCell((row + 1) * Overlay.KeyCharCols + col);
                        else
                        {
                            _keyZone = KeyZone.Actions;
                            _keyAction = 1;
                        }
                    }
                    else
                    {
                        if (row > 0) _keyCell = ClampKeyCell((row - 1) * Overlay.KeyCharCols + col);
                        else _keyZone = KeyZone.Sets;
                    }
                    RefreshKeys();
                }
                else
                {
                    if (dy < 0)
                    {
                        _keyZone = KeyZone.Grid;
                        _keyCell = ClampKeyCell((Overlay.KeyCharRows - 1) * Overlay.KeyCharCols);
                        RefreshKeys();
                    }
                }
                return;
            }

            if (XRInput.TriggerDown)
            {
                if (_keyZone == KeyZone.Sets)
                {
                    // 字符集已经由 ←→ 切好了，扳机只是「进入字符区」
                    _keyZone = KeyZone.Grid;
                    _keyCell = 0;
                    RefreshKeys();
                    return;
                }

                if (_keyZone == KeyZone.Grid)
                {
                    string set = KeySetChars[_keySet];
                    if (_keyCell >= set.Length) { _overlay.Toast("这里没有字符", 1.2f); return; }
                    if ((_typedId ?? "").Length >= MaxTypedId) { _overlay.Toast("链接太长了", 1.5f); return; }
                    _typedId += set[_keyCell];
                    RefreshKeys();
                    return;
                }

                // 底部三个按钮
                if (_keyAction == 0)          // 退格
                {
                    if (!string.IsNullOrEmpty(_typedId) && _typedId.Length > 0)
                    {
                        _typedId = _typedId.Substring(0, _typedId.Length - 1);
                        RefreshKeys();
                    }
                    return;
                }

                if (_keyAction == 1)          // 开始导入
                {
                    if (string.IsNullOrEmpty(_typedId))
                    {
                        _overlay.Toast("还没输入内容", 1.5f);
                        return;
                    }
                    StartImport(ManualPrefix + _typedId);
                    return;
                }

                // 返回上一层
                _importLayer = ImportLayer.Source;
                RefreshSourcePanel();
            }
        }

        /// <summary>
        /// 把字符格下标夹到当前字符集的有效范围里。
        /// 不同字符集长度不同（数字 10 个、字母 26 个、符号 4 个），
        /// 不夹的话光标会跑到空白格上，按扳机只会得到一句「这里没有字符」。
        /// </summary>
        int ClampKeyCell(int cell)
        {
            int len = KeySetChars[_keySet].Length;
            if (len <= 0) return 0;
            if (cell >= len) cell = len - 1;
            if (cell < 0) cell = 0;
            return cell;
        }

        /// <summary>刷新第 1 层（手动输入）的画面。</summary>
        void RefreshKeys()
        {
            _overlay.ShowKeys(ManualPrefix, _typedId, KeySetNames, KeySetChars,
                              _keySet, _keyCell, (int)_keyZone, _keyAction);
        }

        void StartImport(string url)
        {
            string kind, tid;
            if (!Yun720.ParseLink(url, out kind, out tid))
            {
                _overlay.Toast("这不是 720yun 链接", 2.2f);
                return;
            }

            _overlay.HideTool();
            _overlay.ShowLoading("打开 720yun…", 0f);
            StartCoroutine(ImportFlow(kind, tid, url));
        }

        IEnumerator ImportFlow(string kind, string tid, string url)
        {
            // 抓取期间切到 Boot 状态：Update 在 Boot 下直接返回，
            // 面板上的扳机/菜单键就不会再被响应 —— 否则长按一次能连开好几个导入。
            _mode = Mode.Boot;

            string html = null;
            yield return StartCoroutine(Http.GetText(Yun720.PageUrl(kind, tid),
                delegate (string t) { html = t; },
                delegate (string e) { html = null; }));

            if (string.IsNullOrEmpty(html))
            {
                Fail("打不开 720yun 页面", url + "\n检查头显的网络，或换一条链接。");
                yield break;
            }

            var scenes = Yun720.ParseScenes(html, kind, tid);
            if (scenes.Count == 0)
            {
                Fail("这个链接里没找到全景", url +
                     "\n先用单个场景的链接（/t/ 开头）。作品集页（/vr/）暂不支持。");
                yield break;
            }

            // 【一次性全抓】原来只抓 scenes[0]，剩下的要用户一个一个来 ——
            // 用户原话：「希望你一次性都下载进来，而不是手动一张张的操作」。
            // 现在把链接里的每个场景都抓一遍，抓完直接落在头显本地。
            //
            // slug 要防重名：同一个作品里两个场景可能同名，
            // 所以第 2 个往后各加一个序号后缀。
            for (int i = 1; i < scenes.Count; i++) scenes[i].Suffix = "_" + (i + 1);

            int okCount = 0;
            int failCount = 0;
            string firstTitle = null;

            for (int idx = 0; idx < scenes.Count; idx++)
            {
                int i = idx;                       // 给闭包一份本轮的副本
                var s = scenes[i];
                string slug = null;
                string err = null;

                _overlay.ShowLoading("导入 " + (i + 1) + "/" + scenes.Count
                    + " · " + Ui.Ellipsis(s.Title ?? "", 10), 0f);
                Http.SaveDiagLocal("[UNITY] IMPORT-BEGIN · " + (i + 1) + "/" + scenes.Count);

                yield return StartCoroutine(Yun720.Import(s, this,
                    delegate (string st)
                    {
                        _overlay.ShowLoading("导入 " + (i + 1) + "/" + scenes.Count + " · " + st, 0f);
                        Http.SaveDiagLocal("[UNITY] IMPORT-STEP · " + st);
                    },
                    delegate (float p) { _overlay.UpdateLoading(p); },
                    delegate (string okSlug) { slug = okSlug; },
                    delegate (string e) { err = e; }));

                if (slug == null)
                {
                    failCount++;
                    Debug.LogWarning("[Pano] 场景 " + (i + 1) + " 抓取失败：" + err);
                    Http.SaveDiagLocal("[UNITY] IMPORT-FAIL · " + (i + 1) + " · " + err);
                    continue;   // 一个失败不打断后面的
                }

                okCount++;
                if (firstTitle == null) firstTitle = s.Title;

                // 每抓完一个就并一次列表，界面马上能看到，不用等全部跑完
                _items = MergeItems(LocalStore.BuildItems(), _items);
                _gallery.SetItems(_items);
            }

            _items = MergeItems(LocalStore.BuildItems(), _items);
            _gallery.SetItems(_items);

            _overlay.HideLoading();
            _overlay.SetStatusShown(true);
            _gallery.SetVisible(true);
            _mode = Mode.Gallery;

            if (okCount == 0)
            {
                Fail("一张都没抓下来", "这个链接里的 " + scenes.Count + " 个场景全部失败。\n换个链接试试。");
                yield break;
            }

            string msg = "已存进头显：" + okCount + " 张";
            if (failCount > 0) msg += "（失败 " + failCount + " 张）";
            _overlay.Toast(msg, 4f);
            StartCoroutine(Http.PostDiag("[UNITY] IMPORT · " + okCount + "/" + scenes.Count
                + " · 本地可播 " + LocalStore.PlayableCount() + "/" + LocalStore.Count() + " 张"));
        }

        void HandleGalleryNav()
        {
            int dx, dy;
            if (!Nav(out dx, out dy, true)) return;
            if (dx != 0) _gallery.MoveColumn(dx);
            else if (dy != 0) _gallery.MoveRow(dy);
        }

        /// <summary>
        /// "v1.33 · 34"。版本名读 Application.version（PanoSetup 写进 PlayerSettings 的），
        /// 构建号用 JNI 从 PackageManager 取。取不到就只显示版本名，绝不因为这事让 App 起不来。
        /// </summary>
        static string VersionText()
        {
            string name = "v" + Application.version;
            try
            {
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var pm = activity.Call<AndroidJavaObject>("getPackageManager"))
                using (var info = pm.Call<AndroidJavaObject>("getPackageInfo", Application.identifier, 0))
                    return name + " · " + info.Get<int>("versionCode");
            }
            catch (Exception) { return name; }
        }

        string BuildStatus()
        {
            // 全景现在由系统播放器渲染，我们这边没有纹理可报。
            // 状态行改成报「本地几张齐了」，那才是这一版真正会出问题的东西。
            // 「本地齐」= 清单有且文件在 / 总条数。内置大图移出 APK 之后，
            // LocalStore.Count() 会一直报 84（清单里条目都在），那个数没有意义。
            string tex = LocalStore.PlayableCount() + "/" + Mathf.Max(_items.Count, 1);
            // 观看态的平均/最坏帧时间。平均若贴着 13.9 或 11.1 就说明锁在 72/90 Hz 上；
            // 最坏值远大于平均，就是「每转一定角度顿一下」的量化证据。
            string frame = _vAvgShown > 0f
                ? _vAvgShown.ToString("0.0") + "/" + _vMaxShown.ToString("0.0") + "ms"
                : "—";

            return string.Format("SRV {0} · {1} 张 · 本地{2} · 档{3} · 屏{4}Hz · 眼{5} · 帧 {6} · IPD {7} · {8} · pose={9} · {10} · {11} · 字体:{12} · 本地齐{13}",
                HostOf(_base), _items.Count, LocalStore.PlayableCount(), TexLabel, Screen.currentResolution.refreshRate,
                EyeText(), frame, IpdText(),
                XRInput.Active ? "XR:ok" : "XR:off",
                HeadPose.Source,
                XRInput.PointerStatus,
                Ui.ShaderStatus,
                Ui.FontLoaded ? "ok" : "缺",
                tex) + " · 键:" + XRInput.Keys + " · 诊断:" + Http.DiagFileName
                   + " · BTN:" + XRInput.Buttons;
        }

        /// <summary>
        /// 诊断文件在公共目录下的完整路径，显示出来是为了让用户知道该往哪拉。
        /// </summary>
        public static string DiagPath()
        {
            try { return DevicePaths.DiagFilePath(Http.DiagFileName) ?? "?"; }
            catch { return "?"; }
        }

        /// <summary>
        /// 实测两眼间距。这是判断「这个包到底有没有做立体渲染」的唯一硬指标：
        /// 显示 0mm 就是单眼 —— 那种情况下半径再大也不会改变视差，必须改成双相机手动立体；
        /// 显示 60 多 mm 才说明每眼矩阵真的分开了，半径（也就是视差）这个旋钮才是有效的。
        /// MultiPass 下 GetStereoViewMatrix 给的就是逐眼的视图矩阵，取逆的平移就是眼位。
        /// </summary>
        string IpdText()
        {
            if (_cam == null) return "—";
            try
            {
                var l = _cam.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse;
                var r = _cam.GetStereoViewMatrix(Camera.StereoscopicEye.Right).inverse;
                float mm = Vector3.Distance((Vector3)l.GetColumn(3), (Vector3)r.GetColumn(3)) * 1000f;
                return mm.ToString("0") + "mm";
            }
            catch (Exception) { return "—"; }
        }

        /// <summary>
        /// 每眼渲染缓冲的实际尺寸与宽高比。
        ///
        /// 这是判断「穿屏」的第一手依据：缓冲的宽高比必须和物理面板一致，
        /// 否则 Unity 会按缓冲的比例算视锥，横向能看到的范围比面板实际能显示的更宽，
        /// 画面两侧就被挤出屏幕。G2 4K 每眼是 1440×1600（比例 0.9）。
        ///
        /// 注意这是**每眼**尺寸，不是双眼合计：双眼 4K = 2880×1600 是「两块面板拼起来」，
        /// 单眼缓冲本来就该是 1440×1600。这里报 1440×1600 说明分辨率是对的，
        /// 画面发虚要往 UI 像素密度和采样倍率上找（见 ApplyEyeResolution）。
        /// </summary>
        string EyeText()
        {
            if (_cam == null) return "—";
            try
            {
                int w = UnityEngine.XR.XRSettings.eyeTextureWidth;
                int h = UnityEngine.XR.XRSettings.eyeTextureHeight;
                if (w <= 0 || h <= 0) { w = Screen.width; h = Screen.height; }
                return w + "x" + h + "(" + _cam.aspect.ToString("0.00") + ")";
            }
            catch (Exception) { return "—"; }
        }

        // ------------------------------------------------------------ 输入

        /// <summary>
        /// 方向导航。**由「按下触摸板」触发，不再由「手指滑过」触发。**
        ///
        /// 【为什么要改成按下】
        /// 原来读 primary2DAxis 的连续值配 0.30 死区。触摸板是电容面，
        /// 想把手指放上去、或者想按一下却擦过边界，都会被算成一次导航；
        /// 按住不放还会每 0.18 s 连发一格，一滑就跳好几张。
        /// 用户的原话是「容易触发误操作」。
        ///
        /// 【现在的手感 = 实体方向键】
        /// 手指停在触摸板某个方向 → 按下去，往那个方向走一格。
        /// 按一下动一格；按住不动才连发（0.4 s 后每 0.15 s 一格）。
        /// 只在板面上滑动、不按下去，界面一动不动。
        ///
        /// 【方向为什么提前缓存】
        /// 有些固件在触摸板被按下的那一瞬间会把 axis 短暂归零，
        /// 那一刻再读就丢方向了。所以每帧把「手指最后停在哪」记进 _navLastDir，
        /// 按下时直接取。手指回到中心（< 0.15）就清空 —— 否则「刚推过右、
        /// 现在在中心按下」会被误判成往右走，又回到误操作去了。
        ///
        /// 【上下方向的约定（和以前一致，别改）】
        /// Unity 的 primary2DAxis 是右手系，s.y > 0 是「往上推」。
        /// 画廊卡片从下往上排：下标越大行越小。所以「上」→ dy = -1。
        /// </summary>
        bool Nav(out int dx, out int dy, bool repeat)
        {
            dx = dy = 0;

            // ---- 1) 跟踪手指停在哪个方向
            //
            // 【为什么 mag<0.15 不能清 _navLastDir —— 这就是「按键越用越不灵」】
            //
            // 触摸板是电容面。手指压下去的那一瞬间，接触点面积骤变，
            // 固件上报的 x/y 会瞬时归零（mag<0.15），哪怕手指明明停在左边。
            // 旧代码每帧只要 mag 小就清 _navLastDir，于是按下那一帧读到 0，
            // 第 2 步 _navDir = 0 → 当成「中心按下」丢掉，方向键就失效一次。
            // 用得越多、按得越急躁，撞上这个瞬间的概率越高 —— 用户说的
            // 「耐久缺陷，多换几次就不好用了」正是这个概率现象，不是硬件坏了。
            //
            // 修法：缓存方向只在「明确推向另一个方向」时更新，
            // 回中不再清零。它会在一次导航成功执行后由调用方清掉（见下方 PadDown 分支），
            // 所以不会让上一次的方向串到下一次不同方向的操作里。
            Vector2 s = XRInput.Stick;
            float mag = s.magnitude;
            if (mag > 0.40f)
            {
                if (Mathf.Abs(s.x) >= Mathf.Abs(s.y)) _navLastDir = s.x > 0f ? 1 : -1;
                else _navLastDir = s.y > 0f ? 2 : -2;
            }
            // mag 小的时候什么都不做：保留最后一个明确的方向

            // ---- 2) 按下的那一帧：锁方向，立刻走一格
            if (XRInput.PadDown)
            {
                _navDir = _navLastDir;
                _navNext = Time.unscaledTime + 0.40f;      // 首格之后的连发延迟
                _navDirSince = Time.unscaledTime;

                // 中心按下 = 短按/长按（打开导入面板、切轴），不是方向
                if (_navDir == 0) return false;

                _navAt = Time.unscaledTime;
                bool fired = EmitNav(_navDir, out dx, out dy);
                // 方向已被消费，清掉缓存。下一次必须先明确推向某个方向才会再走，
                // 避免「上次按左，这次中心按下」被误当成又一次左。
                if (fired) _navLastDir = 0;
                return fired;
            }

            // ---- 3) 松手：解锁，等下一次按下
            if (!XRInput.PadHeld)
            {
                _navDir = 0;
                return false;
            }

            // ---- 4) 按住连发
            if (_navDir == 0 || !repeat) return false;

            // 【防设备误报】这台固件会偶发把 pad 状态卡在 true。
            // 真按下超过 2.5 s 就停止连发 —— 否则界面会自己一路翻到底。
            if (Time.unscaledTime - _navDirSince > 2.5f) return false;

            if (Time.unscaledTime < _navNext) return false;
            _navNext = Time.unscaledTime + 0.15f;
            _navAt = Time.unscaledTime;
            return EmitNav(_navDir, out dx, out dy);
        }

        /// <summary>方向编码 → dx/dy。1=右 -1=左 2=上 -2=下。</summary>
        static bool EmitNav(int dir, out int dx, out int dy)
        {
            dx = dy = 0;
            if (dir == 1) dx = 1;
            else if (dir == -1) dx = -1;
            else if (dir == 2) dy = -1;        // 上 → 下标变小
            else if (dir == -2) dy = 1;        // 下 → 下标变大
            else return false;
            return true;
        }
    }
}
