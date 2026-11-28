using UnityEngine;
using UnityEngine.UI;

namespace Pano
{
    /// <summary>
    /// 挂在相机上的覆盖层：载入进度、提示条、错误面板、自诊断行。
    ///
    /// 挂相机而不是挂世界：G2 是 3DoF，人一转头世界里的面板就飘出视野，
    /// 而进度/错误这类信息必须「一抬眼就在」。代价是它会挡画面，
    /// 所以提示条几秒后自动淡出，常驻的只有左下一行 22px 的诊断字。
    /// </summary>
    public class Overlay : MonoBehaviour
    {
        /// <summary>字符网格的格子数：10 列 × 3 行。</summary>
        public const int KeyCharCols = 10;
        public const int KeyCharRows = 3;
        public const int KeyCharCells = KeyCharCols * KeyCharRows;

        /// <summary>字符集的数量：数字 / 小写 / 大写 / 符号。</summary>
        public const int KeySetCount = 4;

        /// <summary>底部操作按钮的数量：退格 / 开始导入 / 返回。</summary>
        public const int KeyActionCount = 3;

        Canvas _canvas;
        Image _loadingPanel;
        Text _loadingTitle;
        Image _barBg;
        Image _barFill;
        Text _percent;
        Text _toast;
        Text _status;
        Image _errorPanel;
        Text _errorTitle;
        Text _errorBody;

        // ---- 导入面板（第 0 层：选来源）
        Image _toolPanel;
        Text _toolTitle;
        Text _toolSub;
        readonly Text[] _toolRows = new Text[3];
        readonly Text[] _toolStatus = new Text[3];
        readonly Image[] _toolBars = new Image[3];

        // ---- 手动输入（第 1 层：逐字符键入）
        Image _keyPanel;
        Text _keyTitle;
        Text _keyInput;
        readonly Text[] _keySetTabs = new Text[4];
        readonly Image[] _keySetBars = new Image[4];
        readonly Text[] _keyChars = new Text[KeyCharCells];
        readonly Image[] _keyCharBars = new Image[KeyCharCells];
        readonly Text[] _keyActions = new Text[3];
        readonly Image[] _keyActionBars = new Image[3];

        // ---- 选轴面板
        Image _axisPanel;
        Text _axisTitle;
        Text _axisHint;
        readonly Text[] _axisRows = new Text[8];
        readonly Image[] _axisBars = new Image[8];
        readonly Text[] _axisScores = new Text[8];
        int _axisRowsBuilt;

        // ---- 黑幕转场（交给系统播放器时的过渡层）
        //
        // 【为什么需要一整屏的黑】
        // 全景现在由系统播放器（另一个 Activity）渲染。从我们的画布切过去，
        // 中间必然有一段时间我们的画面已经退场、它的首帧还没上来 ——
        // 直接切就是「闪一下黑再亮」，看着像崩了。
        // 这一层把那次闪烁包进一个**有内容的过渡**：整屏纯黑 + 一根进度条 +
        // 正在打开的那张图的名字 + 下一张图的名字。
        // 用户的感受从「黑了一下」变成「切图动画」，而那几百毫秒本来也是白等。
        //
        // 【为什么是全黑而不是半透明】
        // 半透明会让人看见下面那张静止的画布，转场反而更明显（画面冻住了）。
        // 纯黑没有参照物，大脑会把它当成「闭眼再睁眼」。
        Image _handoffPanel;
        Text _handoffTitle;
        Text _handoffSub;
        Image _handoffBarBg;
        Image _handoffBarFill;
        Text _handoffNext;

        float _toastUntil;
        float _fillW = 640f;

        // 转场进度条的动画状态
        float _handoffT;
        bool _handoffRunning;

        public static Overlay Create(Transform cameraTransform, Camera cam)
        {
            // 必须用 Ui.NewCanvas 起手：它先建 RectTransform 再加 Canvas。
            // 给一个只有 Transform 的 GameObject 直接 AddComponent<Canvas>()，
            // 运行时会不会把 Transform 换成 RectTransform 取决于 Unity 版本，别赌。
            // 画布尺寸：1080×680。
            // 覆盖层挂在相机前 0.95 m，这个尺寸下可见宽度约 1.20 m（每眼 0.9 的宽高比），
            // 1080 mm 正好落在里面。手动输入面板是 960×640，再小就放不下字符格子了。
            var canvas = Ui.NewCanvas("Overlay", cameraTransform, new Vector2(1080f, 680f), new Vector3(0f, 0f, 0.95f), cam);
            canvas.sortingOrder = 50;
            var ov = canvas.gameObject.AddComponent<Overlay>();
            ov.Build(canvas, cam);
            return ov;
        }

        void Build(Canvas canvas, Camera cam)
        {
            _canvas = canvas;
            _canvas.worldCamera = cam;
            var rt = _canvas.GetComponent<RectTransform>();

            // ---- 载入条
            _loadingPanel = Ui.Panel(rt, "Loading", 0f, 0f, 720f, 150f, new Color(0.02f, 0.03f, 0.02f, 0.82f));
            _loadingTitle = Ui.Label(_loadingPanel.transform, "Title", 0f, 42f, 700f, 50f, "", 30, Ui.Paper);
            _barBg = Ui.Panel(_loadingPanel.transform, "BarBg", 0f, -14f, _fillW, 8f, new Color(1f, 1f, 1f, 0.14f));

            var fillRt = Ui.NewRect("BarFill", _barBg.transform, 0f, 0f, _fillW, 8f);
            fillRt.anchorMin = fillRt.anchorMax = new Vector2(0.5f, 0.5f);
            fillRt.pivot = new Vector2(0f, 0.5f);
            fillRt.anchoredPosition = new Vector2(-_fillW * 0.5f, 0f);
            _barFill = fillRt.gameObject.AddComponent<Image>();
            _barFill.color = Ui.Brass;
            Ui.Paint(_barFill);   // 手工 AddComponent 的 Image 也得挂自有着色器，否则一样是洋红

            _percent = Ui.Label(_loadingPanel.transform, "Pct", 0f, -48f, 700f, 40f, "", 26, Ui.Muted);
            _loadingPanel.gameObject.SetActive(false);

            // ---- 提示
            // 画廊画布退到 3.5 m 之后，这条 0.95 m 处的提示相对显得又大又靠中间：
            // 字号 30 在眼里相当于画廊标题的 1.7 倍，位置 -190 又正好压在卡片上。
            // 缩到 26、往下挪到 -296（画面下方 17°），贴着画布底边外沿，
            // 提示还在，但不抢内容。
            _toast = Ui.Label(rt, "Toast", 0f, -296f, 860f, 60f, "", 26, Ui.Brass);
            _toast.gameObject.SetActive(false);

            // ---- 常驻诊断（贴左下角）
            _status = Ui.Label(rt, "Status", 0f, -272f, 880f, 34f, "", 20, new Color(0.55f, 0.60f, 0.54f, 0.75f), TextAnchor.MiddleLeft);
            _status.horizontalOverflow = HorizontalWrapMode.Wrap;

            // ---- 错误面板
            _errorPanel = Ui.Panel(rt, "Error", 0f, 0f, 780f, 300f, new Color(0.05f, 0.03f, 0.03f, 0.94f));
            Ui.Panel(_errorPanel.transform, "Accent", -387f, 0f, 6f, 300f, Ui.Danger);
            _errorTitle = Ui.Label(_errorPanel.transform, "T", 0f, 92f, 720f, 56f, "", 34, Ui.Danger);
            _errorBody = Ui.Label(_errorPanel.transform, "B", 0f, -6f, 700f, 120f, "", 24, Ui.Paper);
            _errorBody.horizontalOverflow = HorizontalWrapMode.Wrap;
            _errorBody.verticalOverflow = VerticalWrapMode.Truncate;
            Ui.Label(_errorPanel.transform, "R", 0f, -108f, 700f, 40f, "扳机 / 回车 重试　·　菜单键 回到列表", 22, Ui.Muted);
            _errorPanel.gameObject.SetActive(false);

            // ---- 导入面板（第 0 层：选来源）
            //
            // 为什么单独一个面板而不是复用错误面板：错误面板是「出事了」的红框，
            // 而这里是「正常操作」，用红色会让人以为坏了。
            //
            // 【为什么是分层的】
            // 原来的版本把「剪贴板里那条链接」和「网页端那条链接」两行字
            // 直接铺在面板上，还把剪贴板的原文照抄出来。用户反馈「会显示剪切板的
            // 内容，与页面文字重叠了」—— 一条 60 字符的 URL 压在两行说明上，
            // 面板只有 840 宽，根本放不下，必然重叠。
            //
            // 现在改成两层：
            //   第 0 层 选来源 —— 三行，每行只显示「名字 + 状态（已就绪 / 空）」，
            //            **不显示任何链接原文**。选「剪贴板」就直接用它，
            //            用的是哪一条由 App 内部记着，不需要给人看。
            //   第 1 层 手动输入 —— 逐字符键入链接 ID，彻底不依赖剪贴板。
            _toolPanel = Ui.Panel(rt, "Tool", 0f, 0f, 960f, 430f, new Color(0.04f, 0.05f, 0.04f, 0.96f));
            Ui.Panel(_toolPanel.transform, "Accent", -477f, 0f, 6f, 430f, Ui.Brass);
            _toolTitle = Ui.Label(_toolPanel.transform, "T", 0f, 168f, 880f, 50f, "添加 720yun 链接", 32, Ui.Brass);
            _toolSub = Ui.Label(_toolPanel.transform, "Sub", 0f, 122f, 880f, 36f,
                    "选一个来源　·　链接内容不会显示在屏幕上", 21, Ui.Muted);

            for (int i = 0; i < 3; i++)
            {
                float y = 52f - i * 62f;
                _toolBars[i] = Ui.Panel(_toolPanel.transform, "Bar" + i, -452f, y, 6f, 50f, Ui.Brass);
                _toolRows[i] = Ui.Label(_toolPanel.transform, "Row" + i, -420f, y, 380f, 50f, "", 26, Ui.Paper, TextAnchor.MiddleLeft);
                _toolStatus[i] = Ui.Label(_toolPanel.transform, "St" + i, 60f, y, 380f, 50f, "", 21, Ui.Muted, TextAnchor.MiddleRight);
            }

            Ui.Label(_toolPanel.transform, "H", 0f, -140f, 880f, 40f,
                    "扳机 确认　·　触摸板 ↑↓ 选来源　·　菜单键 取消", 21, Ui.Muted);
            Ui.Label(_toolPanel.transform, "H2", 0f, -182f, 880f, 36f,
                    "电脑网页端提交：http://电脑IP:8001/", 19, Ui.Muted);
            _toolPanel.gameObject.SetActive(false);

            // ---- 手动输入（第 1 层：逐字符键入链接 ID）
            //
            // 头显没有软键盘，唯一能「自己敲链接」的办法就是给一个字符选择器。
            // 720yun 的作品 ID 是 11 位、大小写字母数字混合（比如 740jOOsu5w4），
            // 所以字符集必须分大小写，符号集给出 - _ . /（部分链接带后缀）。
            _keyPanel = Ui.Panel(rt, "Key", 0f, 0f, 960f, 640f, new Color(0.04f, 0.05f, 0.04f, 0.97f));
            Ui.Panel(_keyPanel.transform, "Accent", -477f, 0f, 6f, 640f, Ui.Brass);
            _keyTitle = Ui.Label(_keyPanel.transform, "T", 0f, 276f, 880f, 44f, "手动输入链接", 30, Ui.Brass);

            // 输入框：前缀固定，后面跟已敲进去的字符
            Ui.Panel(_keyPanel.transform, "InBg", 0f, 208f, 880f, 58f, new Color(0.02f, 0.03f, 0.02f, 0.9f));
            _keyInput = Ui.Label(_keyPanel.transform, "In", 0f, 208f, 860f, 58f, "", 24, Ui.Paper);

            // 字符集标签
            for (int i = 0; i < KeySetCount; i++)
            {
                float x = -330f + i * 220f;
                _keySetBars[i] = Ui.Panel(_keyPanel.transform, "SetBar" + i, x, 144f, 5f, 38f, Ui.Brass);
                _keySetTabs[i] = Ui.Label(_keyPanel.transform, "Set" + i, x, 144f, 210f, 38f, "", 23, Ui.Paper);
            }

            // 字符格子：10 列 × 3 行
            for (int i = 0; i < KeyCharCells; i++)
            {
                int col = i % KeyCharCols;
                int row = i / KeyCharCols;
                float x = -378f + col * 84f;
                float y = 46f - row * 84f;
                _keyCharBars[i] = Ui.Panel(_keyPanel.transform, "CBar" + i, x, y, 4f, 68f, Ui.Brass);
                _keyChars[i] = Ui.Label(_keyPanel.transform, "C" + i, x, y, 76f, 68f, "", 30, Ui.Paper);
            }

            // 底部操作：退格 / 开始导入 / 返回
            // ⌫ ✓ ‹ 三个码位原本不在字体子集里，已用 tools/font_subset.py 补进去
            string[] actNames = { "⌫ 退格", "✓ 开始导入", "‹ 返回" };
            for (int i = 0; i < KeyActionCount; i++)
            {
                float x = -280f + i * 280f;
                _keyActionBars[i] = Ui.Panel(_keyPanel.transform, "ABar" + i, x, -222f, 6f, 50f, Ui.Brass);
                _keyActions[i] = Ui.Label(_keyPanel.transform, "A" + i, x, -222f, 260f, 50f, actNames[i], 24, Ui.Paper);
            }

            Ui.Label(_keyPanel.transform, "H", 0f, -288f, 880f, 40f,
                    "触摸板 ←→↑↓ 移动　·　扳机 选中　·　菜单键 返回上一层", 21, Ui.Muted);
            _keyPanel.gameObject.SetActive(false);

            // ---- 选轴面板
            //
            // 为什么单独做一个面板而不是「按一下换一根轴」：
            // 盲切是上一版「遥感方向不正常」的帮凶 —— 用户连哪根轴最接近都看不到，
            // 只能一根根试，试出来的还可能被永久存下来锁死。
            // 这里把六根轴的**实时点积**全列出来：用户把手柄对着想点的卡片，
            // 分数最高的那根就是对的，看一眼就知道该选哪根。
            // 画布是 1080×680（Overlay.Create 里定的），面板不能超出这个范围，
            // 超出部分会被裁掉 —— 上一版按 620 高排版，最后一行和提示语就看不见了。
            _axisPanel = Ui.Panel(rt, "AxisPanel", 0f, 0f, 760f, 540f, new Color(0.04f, 0.05f, 0.04f, 0.96f));
            Ui.Panel(_axisPanel.transform, "Accent", -377f, 0f, 6f, 540f, Ui.Brass);
            _axisTitle = Ui.Label(_axisPanel.transform, "T", 0f, 222f, 700f, 44f, "选指向轴", 28, Ui.Brass);
            Ui.Label(_axisPanel.transform, "Sub", 0f, 190f, 700f, 30f,
                    "把手柄对着想点的卡片 · 分数最高的即为推荐", 18, Ui.Muted);

            // 八行：六根方向轴 + 「视线」+ 「自动校准」
            for (int i = 0; i < 8; i++)
            {
                float y = 140f - i * 40f;
                _axisBars[i] = Ui.Panel(_axisPanel.transform, "Bar" + i, -344f, y, 5f, 34f, Ui.Brass);
                _axisRows[i] = Ui.Label(_axisPanel.transform, "Row" + i, -40f, y, 440f, 34f, "", 21, Ui.Paper, TextAnchor.MiddleLeft);
                _axisScores[i] = Ui.Label(_axisPanel.transform, "Sc" + i, 300f, y, 200f, 34f, "", 21, Ui.Muted, TextAnchor.MiddleRight);
            }
            _axisRowsBuilt = 8;

            _axisHint = Ui.Label(_axisPanel.transform, "H", 0f, -218f, 700f, 36f,
                    "触摸板 ↑↓ 选　·　扳机 确认　·　菜单键 取消", 20, Ui.Muted);
            _axisPanel.gameObject.SetActive(false);

            // ---- 黑幕转场
            //
            // 尺寸刻意比画布大一圈（1400×900 vs 1080×680）：画布是 World Space 的，
            // 用户的视线稍有偏移就能看见边缘。转场层必须**铺满整个视野**，
            // 小一点点都会在边上露出半截画布，比不做还难看。
            // 放在 z 轴更靠近相机的位置（-12，其它层是 0），保证盖在一切之上。
            _handoffPanel = Ui.Panel(rt, "Handoff", 0f, 0f, 1400f, 900f, Color.black);
            _handoffPanel.rectTransform.localPosition = new Vector3(0f, 0f, -12f);

            _handoffTitle = Ui.Label(_handoffPanel.transform, "T", 0f, 60f, 1200f, 76f, "", 44, Ui.Paper);
            _handoffSub = Ui.Label(_handoffPanel.transform, "S", 0f, 4f, 1200f, 48f, "", 26, Ui.Muted);

            // 进度条：900 宽比载入条（640）更宽，因为这一屏只有它一个动态元素，
            // 窄条在大黑幕上会显得又细又远。
            _handoffBarBg = Ui.Panel(_handoffPanel.transform, "BarBg", 0f, -72f, 900f, 8f,
                                     new Color(1f, 1f, 1f, 0.16f));
            var hfRt = Ui.NewRect("BarFill", _handoffBarBg.transform, 0f, 0f, 900f, 8f);
            hfRt.anchorMin = hfRt.anchorMax = new Vector2(0.5f, 0.5f);
            hfRt.pivot = new Vector2(0f, 0.5f);
            hfRt.anchoredPosition = new Vector2(-450f, 0f);
            _handoffBarFill = hfRt.gameObject.AddComponent<Image>();
            _handoffBarFill.color = Ui.Brass;
            Ui.Paint(_handoffBarFill);
            _handoffBarFill.rectTransform.sizeDelta = new Vector2(0f, 8f);

            // 下一张的信息：放在进度条下方，用弱一档的颜色。
            // 「下一张」的语义是**提示**而不是**承诺** —— 播放器里的翻页由它自己管，
            // 我们这句只是让用户知道「后面还有一张叫什么的」，不至于以为到头了。
            _handoffNext = Ui.Label(_handoffPanel.transform, "N", 0f, -132f, 1200f, 52f, "", 27,
                                    new Color(0.62f, 0.66f, 0.60f, 1f));
            _handoffPanel.gameObject.SetActive(false);
        }

        public void ShowLoading(string title, float progress)
        {
            _errorPanel.gameObject.SetActive(false);
            _toolPanel.gameObject.SetActive(false);
            _keyPanel.gameObject.SetActive(false);
            _loadingPanel.gameObject.SetActive(true);
            _loadingTitle.text = title;
            SetProgress(progress);
        }

        void SetProgress(float p)
        {
            if (p < 0f)
            {
                _percent.text = "连接服务器…";
                _barFill.rectTransform.sizeDelta = new Vector2(_fillW * 0.12f, 8f);
                _percent.color = Ui.Muted;
                return;
            }
            p = Mathf.Clamp01(p);
            _barFill.rectTransform.sizeDelta = new Vector2(_fillW * p, 8f);
            _percent.text = Mathf.RoundToInt(p * 100f) + "%";
            _percent.color = p >= 0.999f ? Ui.Brass : Ui.Muted;
        }

        public void UpdateLoading(float progress)
        {
            SetProgress(progress);
        }

        public void HideLoading()
        {
            _loadingPanel.gameObject.SetActive(false);
        }

        // ------------------------------------------------------------ 黑幕转场

        /// <summary>
        /// 开始转场：整屏压黑，写上「正在打开什么」和「下一张是什么」。
        ///
        /// 【为什么进度条要自己跑】我们这边的工作（拷文件、发 Intent）是瞬间完成的，
        /// 真正的等待在系统播放器那边（它要解码 16K 的 JPEG，通常 1~3 秒）。
        /// 那段时间我们完全不知道它的进度，所以这条只能做成**渐近**动画：
        /// 快速走到 70%，之后越走越慢，封顶 92%，永远不显示 100%。
        /// 到 100% 却不切换是最伤观感的 —— 用户会以为卡住了。
        /// 真正的收尾由 EndHandoff 负责：把条填满、一瞬间消失。
        /// </summary>
        public void BeginHandoff(string title, string tierTag, string nextTitle)
        {
            if (_handoffPanel == null) return;

            _handoffPanel.gameObject.SetActive(true);
            _handoffTitle.text = string.IsNullOrEmpty(title) ? "正在打开" : title;
            _handoffSub.text = string.IsNullOrEmpty(tierTag) ? "" : (tierTag + "　全景");
            _handoffNext.text = string.IsNullOrEmpty(nextTitle) ? "" : ("下一张　" + nextTitle);
            _handoffBarFill.rectTransform.sizeDelta = new Vector2(0f, 8f);

            _handoffT = 0f;
            _handoffRunning = true;
        }

        /// <summary>转场结束：瞬间填满再撤掉。填满那一帧是必须的 —— 空条忽然消失像是取消。</summary>
        public void EndHandoff()
        {
            _handoffRunning = false;
            if (_handoffPanel == null) return;
            if (_handoffBarFill != null) _handoffBarFill.rectTransform.sizeDelta = new Vector2(900f, 8f);
            _handoffPanel.gameObject.SetActive(false);
        }

        /// <summary>转场层是否开着（隐藏它会露出下面的画布，所以撤之前要先把画布铺好）。</summary>
        public bool HandoffVisible
        {
            get { return _handoffPanel != null && _handoffPanel.gameObject.activeSelf; }
        }

        /// <summary>转场进度条的驱动。跟 Toast 一起在 Update 里跑，不额外开协程。</summary>
        void TickHandoff()
        {
            if (!_handoffRunning || _handoffBarFill == null) return;

            _handoffT += Time.unscaledDeltaTime;

            // 渐近曲线：前 0.35 秒冲到约 70%，之后每帧增量迅速衰减。
            // 用 1 - e^(-t/τ) 而不是线性，是因为「线走到一半停住」最像死机，
            // 「越走越慢」则符合人对「正在解码一个大文件」的预期。
            float p = 1f - Mathf.Exp(-_handoffT / 0.55f);
            p = Mathf.Clamp(p, 0f, 0.92f);
            _handoffBarFill.rectTransform.sizeDelta = new Vector2(900f * p, 8f);
        }

        public void Toast(string msg, float seconds = 2.2f)
        {
            _toast.text = msg;
            _toast.gameObject.SetActive(true);
            _toastUntil = Time.unscaledTime + seconds;
        }

        public void SetStatus(string text)
        {
            _status.text = text;
        }

        /// <summary>
        /// 诊断行只在画廊显示。观看态要的是干净画面 —— 这行字压在左下角，
        /// 抬头低头总能看到一小条灰字，很影响沉浸感。
        /// </summary>
        public void SetStatusShown(bool on)
        {
            if (_status != null && _status.gameObject.activeSelf != on)
                _status.gameObject.SetActive(on);
        }

        public void ShowError(string title, string body)
        {
            HideLoading();
            if (_toolPanel != null) _toolPanel.gameObject.SetActive(false);
            if (_keyPanel != null) _keyPanel.gameObject.SetActive(false);
            _errorPanel.gameObject.SetActive(true);
            _errorTitle.text = title;
            _errorBody.text = body;
        }

        public void HideError()
        {
            _errorPanel.gameObject.SetActive(false);
        }

        public bool ErrorVisible { get { return _errorPanel != null && _errorPanel.gameObject.activeSelf; } }

        /// <summary>
        /// 第 0 层：选来源。
        ///
        /// 【关键约束 —— 不显示链接内容】
        /// 每一行只给「名字 + 状态」两段短字。链接原文一律不上屏：
        /// 一条 720yun 的 URL 有 60 来个字符，铺在 880 宽的面板上必然
        /// 压到别的文字上（用户原话：「会显示剪切板的内容，与页面文字重叠了」）。
        /// 用户只需要知道「剪贴板里有一条能用」还是「没有」，用哪条由 App 记着。
        /// </summary>
        /// <param name="labels">三行的标题</param>
        /// <param name="statuses">三行的状态（短文本）</param>
        /// <param name="sel">当前选中的行号</param>
        public void ShowTool(string[] labels, string[] statuses, int sel)
        {
            if (_toolPanel == null) return;
            _toolPanel.gameObject.SetActive(true);
            _keyPanel.gameObject.SetActive(false);

            for (int i = 0; i < 3; i++)
            {
                bool on = i == sel;
                if (labels != null && i < labels.Length) _toolRows[i].text = labels[i];
                if (statuses != null && i < statuses.Length) _toolStatus[i].text = statuses[i];
                _toolRows[i].color = on ? Ui.Paper : Ui.Muted;
                _toolStatus[i].color = on ? Ui.Brass : Ui.Muted;
                Ui.SetAlpha(_toolBars[i], on ? 1f : 0.15f);
            }
        }

        /// <summary>
        /// 第 1 层：手动逐字符输入链接 ID。
        /// </summary>
        /// <param name="prefix">固定前缀（例如 https://www.720yun.com/t/）</param>
        /// <param name="typed">已经敲进去的字符</param>
        /// <param name="setNames">四个字符集的名字</param>
        /// <param name="setChars">四个字符集的内容（每个最多 30 个字符）</param>
        /// <param name="setIndex">当前字符集</param>
        /// <param name="cellIndex">当前字符格（0..29）</param>
        /// <param name="zone">焦点区：0 字符集标签 / 1 字符网格 / 2 底部按钮</param>
        /// <param name="actionIndex">底部按钮的选中项（0 退格 / 1 开始导入 / 2 返回）</param>
        public void ShowKeys(string prefix, string typed, string[] setNames, string[] setChars,
                             int setIndex, int cellIndex, int zone, int actionIndex)
        {
            if (_keyPanel == null) return;
            _keyPanel.gameObject.SetActive(true);
            _toolPanel.gameObject.SetActive(false);

            _keyInput.text = prefix + (typed ?? "") + "█";

            for (int i = 0; i < KeySetCount; i++)
            {
                bool on = i == setIndex && zone == 0;
                _keySetTabs[i].text = (setNames != null && i < setNames.Length) ? setNames[i] : "";
                _keySetTabs[i].color = on ? Ui.Brass : Ui.Paper;
                Ui.SetAlpha(_keySetBars[i], on ? 1f : (i == setIndex ? 0.4f : 0.12f));
            }

            string chars = (setChars != null && setIndex < setChars.Length && setChars[setIndex] != null)
                           ? setChars[setIndex] : "";
            for (int i = 0; i < KeyCharCells; i++)
            {
                bool on = i == cellIndex && zone == 1;
                _keyChars[i].text = i < chars.Length ? chars[i].ToString() : "";
                _keyChars[i].color = on ? Ui.Brass : Ui.Paper;
                Ui.SetAlpha(_keyCharBars[i], on ? 1f : (i < chars.Length ? 0.25f : 0.06f));
            }

            for (int i = 0; i < KeyActionCount; i++)
            {
                bool on = i == actionIndex && zone == 2;
                _keyActions[i].color = on ? Ui.Brass : Ui.Paper;
                Ui.SetAlpha(_keyActionBars[i], on ? 1f : 0.15f);
            }
        }
        /// <summary>
        /// GL 探针用：整体开关 HUD 画布。正常流程不调用，只有自动二分探针会动它。
        /// </summary>
        public void SetVisibleForProbe(bool on)
        {
            if (_canvas != null) _canvas.gameObject.SetActive(on);
        }

        public void HideTool()
        {
            if (_toolPanel != null) _toolPanel.gameObject.SetActive(false);
            if (_keyPanel != null) _keyPanel.gameObject.SetActive(false);
        }

        /// <summary>导入面板（两层里任意一层）是不是开着。</summary>
        public bool ToolVisible
        {
            get
            {
                return (_toolPanel != null && _toolPanel.gameObject.activeSelf)
                    || (_keyPanel != null && _keyPanel.gameObject.activeSelf);
            }
        }

        // ------------------------------------------------------------ 选轴面板

        /// <summary>
        /// 显示选轴面板。
        ///
        /// 每一行是一根候选轴，右侧的数字是**实时点积**：这根轴有多正对屏幕前方。
        /// 用户把手柄对着想点的卡片，最高分那根就是对的 —— 这就把「盲试」
        /// 变成了「看数据选」。最后一行是「自动校准」的逃生口：
        /// 选它就清掉手动锁定，回到自动投票。
        /// </summary>
        /// <param name="labels">各行标题（轴名）</param>
        /// <param name="scores">各行实时点积（字符串）</param>
        /// <param name="sel">当前选中的行号</param>
        /// <param name="best">推荐行号（实时点积最高的那根）</param>
        public void ShowAxisPicker(string[] labels, string[] scores, int sel, int best)
        {
            if (_axisPanel == null) return;
            _axisPanel.gameObject.SetActive(true);

            int n = Mathf.Min(labels.Length, _axisRowsBuilt);
            for (int i = 0; i < n; i++)
            {
                bool on = i == sel;
                _axisRows[i].text = labels[i];
                _axisRows[i].color = on ? Ui.Brass : Ui.Paper;
                _axisScores[i].text = scores != null && i < scores.Length ? scores[i] : "";
                _axisScores[i].color = on ? Ui.Brass : Ui.Muted;

                // 选中的那行高亮成实心 brass，推荐的那行（best）留一点点残影。
                Ui.SetAlpha(_axisBars[i], on ? 1f : (i == best ? 0.45f : 0.12f));
            }
        }

        /// <summary>选轴面板的提示行（底部一行小字，用来说明当前状态）。</summary>
        public void SetAxisHint(string text)
        {
            if (_axisHint != null) _axisHint.text = text;
        }

        public void HideAxisPicker()
        {
            if (_axisPanel != null) _axisPanel.gameObject.SetActive(false);
        }

        public bool AxisPickerVisible
        {
            get { return _axisPanel != null && _axisPanel.gameObject.activeSelf; }
        }

        /// <summary>正在载入：这期间要屏蔽「上一张/下一张」之类的动作，否则会连开十几个请求。</summary>
        public bool Loading { get { return _loadingPanel != null && _loadingPanel.gameObject.activeSelf; } }

        void Update()
        {
            TickHandoff();
            if (_toast != null && _toast.gameObject.activeSelf && Time.unscaledTime > _toastUntil)
                _toast.gameObject.SetActive(false);
        }
    }
}
