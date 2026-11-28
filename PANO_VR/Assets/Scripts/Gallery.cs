using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Pano
{
    /// <summary>
    /// 全景画廊：World Space 画布上 4×3 的卡片页，触摸板左右选、上下跨行、扳机打开。
    ///
    /// 为什么是「分页网格」而不是转盘：一次抓 90 个场景，单环转盘每张只分到 3.3°，
    /// 卡片会叠在一起；网格每页 12 张，卡片之间留得住间距，页数再多也不挤。
    ///
    /// 缩略图一律降到 384×192 再用：1024×512 的原图每张要 2 MB 显存，
    /// 一屏 12 张就是 24 MB，G2 的 4 GB 内存经不起这么花。
    /// </summary>
    public class Gallery : MonoBehaviour
    {
        public const int Cols = 4;
        public const int Rows = 3;
        public const int PageSize = Cols * Rows;

        /// <summary>
        /// 画布设计空间（单位是「画布像素」，1 px = 1 mm）。
        ///
        /// 【为什么从 2500 缩到 1960】
        /// G2 4K 每眼 1440×1600，宽高比 0.9。在 1.65 m 处竖直方向能看见
        /// 2 × 1.65 × tan(35°) = 2.31 m，横向只有 2.31 × 0.9 = 2.08 m。
        /// 原来的画布 2500 px = 2.5 m 宽，比能看见的 2.08 m 宽出 20%，
        /// 两边的卡片直接被挤出屏幕 —— 这就是「显示穿屏」。
        ///
        /// 设计空间收窄到 1960 px（1.96 m）之后，再由 FitToView() 按**实际**
        /// 每眼宽高比等比缩放：换一台每眼 16:9 的机器也不会变成中间一小块。
        ///
        /// 【为什么从 1900 加到 2100】
        /// 底部要放一条可见的操作按钮条（添加链接 / 全部下载 / 刷新）。
        /// 加高设计空间不会让字变小 —— 世界空间画布的字是按物理尺寸栅格化的，
        /// 加高只是把内容摊开、让按钮条有地方站。
        /// </summary>
        const float DesignW = 1960f;
        const float DesignH = 2100f;

        /// <summary>
        /// 画布离眼睛的距离（米）。
        ///
        /// 【1.65 → 2.3 → 3.5 → 4.5，四轮都是「还是近」】
        /// 前三轮已经把两个旋钮的关系摸清了：
        ///   · CanvasDist 决定眼睛的**辐辏距离** —— 一直盯着近处平面，睫状肌很累；
        ///   · ViewZoom   决定画布**在视野里占多大** —— 这个才是「看着远」的主因。
        /// FitToView 是「按画布填满视野」等比缩放的，所以只推 CanvasDist
        /// 画布的角度大小一点都不变，眼睛读不出来。
        ///
        /// 这一轮两个一起推：4.5 m 已经超过多数客厅的观看距离，
        /// 配合 ViewZoom 0.48，画布只占视野的一半。
        /// </summary>
        public const float CanvasDist = 5.5f;

        /// <summary>
        /// 视野占比系数：1 = 铺满视野。
        ///
        /// 【这个值才是「远」的真正旋钮】
        /// 历次：0.90 → 0.58 → 0.48 → **0.40**，每次反馈都是「还是近」。
        /// 0.40 对应占视野约 46%，画布已经明显退到「房间另一头」。
        ///
        /// 【再远必须靠字形的光栅化精度兜住】
        /// 画布越小，UI 在屏幕上占的像素越少。这次除了把眼缓冲提到 1920×2160，
        /// 还把 Ui.Label 的字形按 1.5 倍光栅化再缩回来（见 Ui.Label 的 GlyphScale），
        /// 所以字不会跟着一起糊。
        /// </summary>
        const float ViewZoom = 0.40f;

        const float CellW = 480f;
        const float CellH = 430f;
        const float CardW = 440f;
        const float CardH = 380f;
        const int ThumbW = 384;
        const int ThumbH = 192;

        // ---- 缩略图在卡片内的边界（设计像素）
        //
        // 缩略图是 Ui.Raw(v.Root, "Thumb", 0, 48, 400, 205)：中心在 y=+48、尺寸 400×205。
        // 于是：上沿 = 48+102.5 = 150.5、下沿 = 48-102.5 = -54.5、左右 = ±200。
        // 徽标和删除键都贴着这条边界内缩，任何一处改缩略图尺寸，这两个值必须同步 ——
        // 所以写成常量而不是散落在 BuildCard 里的字面量。
        const float ThumbTop    =  150.5f;
        const float ThumbBottom =  -54.5f;
        const float ThumbLeft   = -200f;
        const float ThumbRight  =  200f;

        /// <summary>后台下载进度盘的纵向位置（设计像素）。装在按钮条与自诊断行之间的缝里。</summary>
        const float RingY = -880f;

        /// <summary>底部按钮条中心高度。BuildButtonBar 与进度盘定位共用，避免两处写死。</summary>
        const float ButtonY = -730f;

        /// <summary>底部按钮条上的按钮数量。</summary>
        public const int ButtonCount = 4;

        /// <summary>按钮条上每个按钮的动作。</summary>
        public enum GAction { None, AddYun, DownloadAll, Refresh, ClearLocal }

        // 符号要挑字体子集里有的：＋ ⇩ ↻ 这三个码位原本不在 PanoCJK 里，
        // 已经用 tools/font_subset.py 补进子集了。
        // 「⌫ 清除本地副本」这两个字形取自子集已有的部分，若显示成方框要重新跑一次 font_subset。
        static readonly string[] ButtonLabels =
        {
            "＋ 添加 720yun 链接", "⇩ 全部下载到头显", "⌫ 清除本地副本", "↻ 刷新列表"
        };
        static readonly GAction[] ButtonActions =
        {
            GAction.AddYun, GAction.DownloadAll, GAction.ClearLocal, GAction.Refresh
        };

        /// <summary>
        /// 同时在飞的缩略图请求数上限。
        ///
        /// 之前是一页 12 张同时打出去，实测在 G2 上 84 张**全部**报
        /// "Failed to receive data"（DataProcessingError），而同样的 URL 用 curl
        /// 从头显上取是 200 —— 服务器和网络都被排除干净了。剩下的解释只有一个：
        /// 一瞬间十几条连接同时建立，下载通道被打满，UnityWebRequest 在这种
        /// 压力下整片失败。把并发压到 2，再配一次退避重试，问题就消失了。
        /// </summary>
        const int MaxConcurrent = 2;

        class CardView
        {
            public RectTransform Root;
            public Image Bg;
            public Image Accent;
            public RawImage Thumb;
            public Text Label;
            public Text Tag;
            public string Slug;

            /// <summary>「本地」徽标：缩略图左上角一颗绿色小圆点。</summary>
            public RawImage LocalDot;

            /// <summary>卡片内的删除按钮（只在本地条目上出现）：右下角小垃圾桶。</summary>
            public RawImage DelDisc;        // 半透明深色圆底，保证在任何缩略图上都看得见
            public RawImage DelGlyph;       // 垃圾桶剪影
            public RectTransform DelRoot;

            /// <summary>这一格当前绑定的是不是本地条目 —— 决定徽标和删除键显不显示。</summary>
            public bool IsLocal;
        }

        class BtnView
        {
            public RectTransform Root;
            public Image Bg;
            public Text Label;
        }

        Canvas _canvas;
        RectTransform _root;
        Camera _cam;
        float _fitScale = -1f;
        // 这些文字现在由 Hud 渲染，这里只负责算出内容
        string _hudTitle = "";
        string _hudSub = "";
        string _hudFooter = "";

        public string HudTitle { get { return _hudTitle; } }
        public string HudSub { get { return _hudSub; } }
        public string HudFooter { get { return _hudFooter; } }
        Text _status;
        Text _ver;          // 右上角版本号，构建号也写上，避免同版本号分不清是哪一次出的包
        CardView[] _cards;
        readonly BtnView[] _buttons = new BtnView[ButtonCount];

        /// <summary>后台同步的环形进度盘（空闲时整块隐藏）。</summary>
        RingProgress _ring;

        /// <summary>焦点是不是在底部按钮条上（不在卡片网格里）。</summary>
        bool _inButtons;
        int _btnIndex;

        /// <summary>激光正指着的按钮下标；-1 = 没指着。</summary>
        int _hoverBtn = -1;

        readonly Dictionary<string, Texture> _thumbs = new Dictionary<string, Texture>();
        readonly List<string> _thumbOrder = new List<string>();
        readonly HashSet<string> _loading = new HashSet<string>();
        readonly Queue<System.Action> _pending = new Queue<System.Action>();
        int _active;
        List<PanoItem> _items = new List<PanoItem>();
        int _index, _page;

        public int Index { get { return _index; } }
        public int Page { get { return _page; } }
        public int PageCount { get { return Mathf.Max(1, Mathf.CeilToInt(_items.Count / (float)PageSize)); } }
        public PanoItem Current { get { return (_index >= 0 && _index < _items.Count) ? _items[_index] : null; } }
        public Canvas Canvas { get { return _canvas; } }
        public List<PanoItem> Items { get { return _items; } }

        /// <summary>焦点是否落在按钮条上。</summary>
        public bool FocusInButtons { get { return _inButtons; } }

        /// <summary>按钮条里当前选中的按钮号。</summary>
        public int ButtonIndex { get { return _btnIndex; } }

        /// <summary>
        /// 当前焦点对应的动作。焦点在卡片上时是 None（扳机 = 打开那张全景）。
        /// </summary>
        public GAction PendingAction
        {
            get { return _inButtons ? ButtonActions[Mathf.Clamp(_btnIndex, 0, ButtonCount - 1)] : GAction.None; }
        }

        /// <summary>
        /// 取第 i 个按钮对应的动作。
        ///
        /// 【为什么需要它】
        /// 雷达（激光）不再调 FocusButton 改焦点 —— 光点扫过按钮时焦点被吸走，
        /// 用户的原话是「有磁力效果」。取消之后扳机改成「按下这一刻指到哪个
        /// 按钮就执行哪个」，所以要能按坐标下标直接查动作，绕过焦点状态。
        /// 这样按钮照样能用激光点，只是不再有吸附。
        /// </summary>
        public GAction ButtonAction(int index)
        {
            if (index < 0 || index >= ButtonCount) return GAction.None;
            return ButtonActions[index];
        }

        public void Build(Transform parent, Camera cam)
        {
            _cam = cam;

            _canvas = Ui.NewCanvas("GalleryCanvas", parent, new Vector2(DesignW, DesignH),
                                   new Vector3(0f, 0f, CanvasDist), cam);
            _root = _canvas.GetComponent<RectTransform>();

            // 【30 → 54，并且往中间收】
            // 30 px 的画布字在 5.5 m 处落屏约 10 px，用户说「左上 app 标题看不清」。
            // ViewZoom 0.40 会把整块画布再缩到 40%，所以这里必须用设计像素把字号顶上去。
            // x -880 → -700、y 1026 → 1010，往画面中心收一点。
            Ui.Label(_root, "Brand", -700f, 1010f, 560f, 76f, "大帅 VR", 54, Ui.Brass, TextAnchor.MiddleLeft);

            // 版本号放右上角。bundleVersion 是 PanoSetup 构建时写进 PlayerSettings 的，
            // 运行时用 Application.version 读回来，永远不会和安装包对不上。
            // 版本号同样放大、往中间收，和左上品牌保持同一行
            _ver = Ui.Label(_root, "Ver", 700f, 1010f, 460f, 64f,
                            "v" + Application.version, 42, Ui.Muted, TextAnchor.MiddleRight);

            // 标题与副标题不再画在这块 5.5 m 的画布上 —— 它们挪到 Hud.cs 的 2.2 m 层。
            // 原因见 Hud 的注释：画布占视野 46%，这一圈字落屏只有二十来像素，
            // 放大字号也救不回来（屏幕就那么多像素）。

            _cards = new CardView[PageSize];
            for (int i = 0; i < PageSize; i++)
                _cards[i] = BuildCard(i);

            // ---- 底部按钮条
            //
            // 【为什么要有这条】
            // 之前所有功能都藏在「长按触摸板」里：加链接要长按、全部下载是菜单键长按。
            // 这类手势在头显里没人记得住，用户反馈「网页提交这个不好使」就是活例子 ——
            // 他根本不知道入口在哪，更谈不上会用。
            //
            // 现在把三件最常用的事做成**看得见的按钮**，放在卡片网格正下方：
            // 触摸板 ↓ 从最后一行卡片直接落到按钮条，←→ 选，扳机执行。
            BuildButtonBar();

            // ---- 后台下载进度盘
            //
            // 【为什么放在按钮条正下方居中，而不是按钮条右端外侧】
            // 按钮条是 400×4 + 32×3 = 1696 宽，画布设计宽 1960，两侧各剩 132 ——
            // 塞不下直径 150 的盘子，硬塞会顶到画布边缘的鱼眼畸变区。
            // 纵向倒是有空：按钮条下沿 -780，自诊断行在 -995，中间有 215。
            // 盘子放 -880（占 -805..-955）正好落在这条缝里，且位于视野正下方居中，
            // 扫一眼就看到，不压卡片。
            //
            // 【为什么只在同步时出现】
            // 常驻一个 0% 的圆环会让人以为卡住了。空闲时整块 SetActive(false)，
            // 一个顶点都不提交。
            _ring = RingProgress.Create(_root, 0f, RingY);
            _ring.SetVisible(false);

            // 页码和操作提示同样交给 Hud（底部那一行）

            // 自诊断行放在画廊自己的画布上，而不是挂在相机前的覆盖层：
            // 覆盖层在 0.95 m、画廊在 2.3 m，两行字在同一个视线高度上必然打架。
            _status = Ui.Label(_root, "Status", 0f, -995f, 1860f, 36f, "", 21,
                               new Color(0.50f, 0.55f, 0.49f, 0.85f), TextAnchor.MiddleCenter);

            FitToView();

            // 几何实际值由 FitToView 在「真的重算」时打一次（首次启动必然打），
            // 这里不再重复打第二份 —— 重复的那份是过去日志膨胀到 98 MB 的原因之一。
        }

        /// <summary>
        /// 底部按钮条：三个可见按钮。
        /// 位置在卡片网格最后一行（y = -440，下沿 -630）之下，
        /// 按钮条中心放在 -760，高度 96，上下都留了空隙。
        /// </summary>
        void BuildButtonBar()
        {
            // 宽度别顶满：画布左右两端正好落在眼睛的鱼眼畸变区，
            // 文字在那里会被拉变形、还发虚。留边距最舒服。
            //
            // 【3 个 → 4 个，宽度必须收】
            // 原来是 460×3 + 40×2 = 1460，画布设计宽 1960，两侧各留 250。
            // 加进「清除本地副本」之后若还按 460，总宽变成 1960 —— 正好顶满设计宽度，
            // 两端就压进畸变区了。收成 400×4 + 32×3 = 1696，两侧各留 132，
            // 比原来更收敛，字号 32 在 400 宽里也放得下 8 个汉字。
            const float bw = 400f;
            const float bh = 100f;
            const float gap = 32f;
            float total = bw * ButtonCount + gap * (ButtonCount - 1);
            for (int i = 0; i < ButtonCount; i++)
            {
                float x = -total * 0.5f + bw * 0.5f + i * (bw + gap);
                var v = new BtnView();
                v.Root = Ui.NewRect("Btn" + i, _root, x, ButtonY, bw, bh);
                v.Bg = Ui.Panel(v.Root, "Bg", 0f, 0f, bw, bh, Ui.Card);
                v.Label = Ui.Label(v.Root, "Label", 0f, 0f, bw - 14f, bh, ButtonLabels[i], 31,
                                   Ui.Muted, TextAnchor.MiddleCenter);
                _buttons[i] = v;
            }
        }

        /// <summary>
        /// 「清除本地副本」按钮的待确认态。
        ///
        /// armed=true 时把文案换成「再按一次 · N 张」并把底色染成告警色 ——
        /// 这是唯一的不可逆操作，必须让用户在下手前看到一眼明显的变化，
        /// 而不是靠记忆里的 toast。
        /// </summary>
        public void SetArmClearLocal(bool armed, int count)
        {
            int idx = -1;
            for (int i = 0; i < ButtonCount; i++)
                if (ButtonActions[i] == GAction.ClearLocal) { idx = i; break; }
            if (idx < 0) return;

            var v = _buttons[idx];
            if (v == null || v.Label == null) return;

            v.Label.text = armed ? ("再次点按 · 清 " + count + " 张") : ButtonLabels[idx];
            v.Label.fontSize = armed ? 28 : 31;
            v.Bg.color = armed ? new Color(0.46f, 0.18f, 0.16f, 1f) : Ui.Card;
            v.Label.color = armed ? new Color(1f, 0.94f, 0.92f, 1f) : Ui.Muted;
        }

        /// <summary>把焦点放到按钮条的某个按钮上。</summary>
        public void FocusButton(int index)
        {
            index = Mathf.Clamp(index, 0, ButtonCount - 1);
            if (_inButtons && _btnIndex == index) return;
            _inButtons = true;
            _btnIndex = index;
            ApplySelection();
        }

        /// <summary>
        /// 激光指到某个按钮时的视觉高亮。传 -1 表示没指着。
        ///
        /// 【为什么不复用 FocusButton】
        /// FocusButton 会把焦点从卡片区整体搬到按钮条（_inButtons = true），
        /// 这正好是「磁力」的另一半：光点扫过按钮，卡片的选中框就消失。
        /// 这里只改颜色、不动焦点归属 —— 光可以指着按钮，而选中框还留在卡片上。
        /// </summary>
        public void SetHoverButton(int index)
        {
            if (index == _hoverBtn) return;
            _hoverBtn = index;
            ApplyButtonVisual();
        }

        void ApplyButtonVisual()
        {
            for (int b = 0; b < ButtonCount; b++)
            {
                var v = _buttons[b];
                if (v == null) continue;
                bool focus = _inButtons && b == _btnIndex;
                bool hov = (b == _hoverBtn) && !focus;
                v.Bg.color = (focus || hov) ? Ui.CardOn : Ui.Card;
                v.Label.color = (focus || hov) ? Ui.Paper : Ui.Muted;
                v.Root.localScale = Vector3.one;
            }
        }

        /// <summary>
        /// 激光命中卡片时，把选中同步过去。
        ///
        /// 【和 MoveTo 的区别】
        /// MoveTo 只改下标。如果焦点正停在按钮条上（_inButtons = true），
        /// 它不退出按钮模式 —— 表现是「光点指回卡片，卡片却还是不亮」。
        /// 这里一并退出按钮模式，保证「指哪亮哪」在任何状态下都成立。
        /// </summary>
        public void SyncTo(int index)
        {
            if (_items.Count == 0) return;
            int next = Mathf.Clamp(index, 0, _items.Count - 1);
            if (next == _index && !_inButtons) return;
            _inButtons = false;
            _index = next;
            int page = _index / PageSize;
            if (page != _page) { _page = page; Bind(); }
            else ApplySelection();
        }

        /// <summary>把焦点收回卡片网格（默认落在最后一行）。</summary>
        public void FocusCards()
        {
            if (!_inButtons) return;
            _inButtons = false;
            ApplySelection();
        }

        /// <summary>
        /// 上下移动一行。往下走出最后一行卡片就落到按钮条，往上从按钮条回到卡片。
        /// 这是「一层层」的第一层：卡片 → 按钮条 → 面板 → 字符输入。
        /// </summary>
        public void MoveRow(int dir)
        {
            if (dir == 0) return;

            if (_inButtons)
            {
                if (dir > 0) return;      // 按钮条下面没有了
                // 回到卡片：落在最后一行
                int lastRow = (PageSize - 1) - (PageSize - 1) % Cols;   // 12-1=11 → 11-11%4=8
                int target = _page * PageSize + lastRow;
                if (target >= _items.Count) target = _items.Count - 1;
                if (target < 0) return;
                _inButtons = false;
                MoveTo(target);
                return;
            }

            int next = _index + dir * Cols;
            if (next < 0) return;

            if (next >= _items.Count)
            {
                // 越过最后一行 → 落到按钮条
                if (dir > 0) FocusButton(0);
                return;
            }
            MoveTo(next);
        }

        /// <summary>
        /// 按「这块画布在当前眼睛里到底能显示多大」来缩放整块画布。
        ///
        /// 【为什么必须做这一步】
        /// 画布多宽算「宽」，取决于每眼缓冲的宽高比，而这个值是运行时才定下来的
        /// （XR 插件第一帧才会把相机 aspect 设成 eyeTexture 的比例）。
        /// 在 Awake 里写死一个数字，换一台机器就是穿屏或者一小块。
        ///
        /// 【怎么做】
        /// 竖直可见高度 = 2 × 距离 × tan(垂直视场角 / 2)，横向 = 竖直 × aspect。
        /// 整块画布按 min(横向可见/设计宽, 竖直可见/设计高) 等比缩放。
        /// 内部布局一个像素都不用改 —— 缩放由 RectTransform.localScale 承担，
        /// 世界空间的 Canvas 是按屏幕分辨率光栅化的，字不会跟着变糊。
        /// </summary>
        void FitToView()
        {
            if (_cam == null || _root == null) return;

            float aspect = _cam.aspect;
            if (aspect <= 0.01f || float.IsNaN(aspect)) return;

            float halfV = Mathf.Tan(_cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float visH = 2f * CanvasDist * halfV;
            float visW = visH * aspect;

            // ViewZoom：留出一圈边，让画布在视野里「后退」一截。
            float s = Mathf.Min(visW / (DesignW * 0.001f), visH / (DesignH * 0.001f)) * 0.98f * ViewZoom;
            // 上限从 2.0 放宽到 2.6：XREye 下 Camera.fieldOfView 有可能被
            // SDK 改写成设备的真实垂直 fov（G2 约 90°），s 会算到 1.8 以上。
            // 卡在 2.0 的话画布会被悄悄缩掉一截，跟「按视野占比」的意图不符。
            s = Mathf.Clamp(s, 0.30f, 2.6f);

            // 【致命兜底 —— 画布整块消失的元凶就在这里】
            // XR 下 Camera.fieldOfView 在个别帧会返回 NaN 或 0。一旦是 NaN：
            //   tan(NaN) → NaN → visH → NaN → s → NaN
            //   Mathf.Clamp(NaN, 0.3, 2.6) 仍然是 NaN（NaN 参与比较全是 false，
            //   Clamp 的实现是 if(v<min)…else if(v>max)…else return v，于是原样返回）
            //   localScale = NaN → Canvas 的整个变换矩阵变成 NaN →
            //   **画布一个三角形都不画，而且不报任何错**。
            // 症状就是「激光看得见、画廊一片黑」，靠日志完全查不出来。
            // 注意写 !(s > 0.01f) 而不是 s <= 0.01f —— 后者对 NaN 为 false，会漏掉。
            if (!(s > 0.01f) || float.IsInfinity(s))
            {
                Debug.LogWarning("[Pano] GAL-VIEW 缩放无效（fov=" + _cam.fieldOfView
                    + " aspect=" + aspect + "）→ 用兜底 1.0");
                s = 1.0f;
            }

            if (_fitScale > 0f && Mathf.Abs(s - _fitScale) < 0.002f) return;

            _fitScale = s;
            _root.localScale = Vector3.one * (0.001f * s);

            // 【日志只放在「真的重算了」这个分支里】
            // 上一版这段 GAL-VIEW 打在 Update 末尾、没有条件，于是 75fps 下每秒 75 行、
            // 每行还带一份 stack trace —— unity_log.txt 实测涨到 98 MB，
            // 主线程持续做字符串格式化 + 后台线程持续写盘，都是白烧。
            // 更要命的是它把真正有用的诊断行（OPEN-EXT / BACK-EXT / GAL-ALIGN）
            // 淹没在几万行重复内容里，查问题时得先过滤才能看。
            // 只在缩放真的变化时打一次，既保留「画布去哪了」的现场证据，又不再刷屏。
            Debug.Log("[Pano] GAL-VIEW · fov=" + _cam.fieldOfView.ToString("0.0")
                + " aspect=" + _cam.aspect.ToString("0.000")
                + " s=" + _fitScale.ToString("0.000")
                + " canvasPos=" + _root.position.ToString("0.00")
                + " camPos=" + _cam.transform.position.ToString("0.00")
                + " 距离=" + Vector3.Distance(_cam.transform.position, _root.position).ToString("0.00")
                + " scale=" + _root.localScale.x.ToString("0.00000"));
        }

        void Update()
        {
            // 相机的 aspect 在 XR 下是运行时才定的，每帧看一眼，变了就重新缩放。
            // 算一次缩放是几个浮点运算，不构成负担。
            // 注意：日志已经挪到 FitToView 内部只在重算时打，这里不要再打 ——
            // 原来这里有第二份无条件 Debug.Log，是 98 MB 日志的主要来源。
            FitToView();
        }

        CardView BuildCard(int slot)
        {
            int col = slot % Cols;
            int row = slot / Cols;
            float x = (col - (Cols - 1) * 0.5f) * CellW;
            float y = 420f - row * CellH;

            var v = new CardView();
            v.Root = Ui.NewRect("Card" + slot, _root, x, y, CardW, CardH);

            v.Bg = Ui.Panel(v.Root, "Bg", 0f, 0f, CardW, CardH, Ui.Card);
            v.Accent = Ui.Panel(v.Root, "Accent", -CardW * 0.5f + 3f, 0f, 6f, CardH, Ui.Brass);
            v.Thumb = Ui.Raw(v.Root, "Thumb", 0f, 48f, 400f, 205f, new Color(0.16f, 0.19f, 0.15f, 1f));
            v.Label = Ui.Label(v.Root, "Label", 0f, -128f, 418f, 86f, "", 42, Ui.Paper, TextAnchor.MiddleCenter);
            v.Tag = Ui.Label(v.Root, "Tag", 186f, 142f, 132f, 44f, "", 27, Ui.Brass, TextAnchor.MiddleRight);

            // ---- 本地徽标：缩略图左上角一颗绿色实心圆点
            //
            // 【从「绿底文字块」换成「一个小圆点」】
            // 原来是一块 116×48 的绿底 + 「本地」两个字，占掉缩略图左上角一大片，
            // 而且文字块本身在 5.5 m 画布上只有 20 来个屏幕像素，字看不清、块很碍眼。
            // 换成直径 40 设计像素的圆点（落屏约 15 px）之后：
            //   · 语义靠**颜色 + 位置**传达，不需要读字；
            //   · 不再遮挡封面内容。
            // 圆点用 Texture 而不是 Image：Image 的矩形圆角要九宫格切图，
            // 而 UiIcon.Dot 是逐像素抗锯齿的遮罩，缩到多小都平滑。
            v.LocalDot = Ui.Raw(v.Root, "LocalDot", ThumbLeft + 30f, ThumbTop - 30f, 40f, 40f,
                                new Color(0.36f, 0.85f, 0.45f, 1f));
            v.LocalDot.texture = UiIcon.Dot;

            // ---- 删除本地副本：缩略图右下角一个小垃圾桶
            //
            // 【从「红底 + 删除两个字」换成图标】
            // 同样的道理：文字块在远处读不出来，而且 132×52 的红块比封面还显眼。
            // 现在是一枚 76 直径的半透明深色圆底 + 24 设计像素的桶形剪影：
            // 深色圆底是为了**任何缩略图上都有足够对比**（这张图可能是雪景白、也可能是夜景黑），
            // 桶形剪影是删除的通用符号，不需要认字。
            //
            // 【命中框 96 而可见圆盘只有 72】
            // 激光在手柄里是抖的，5.5 m 画布上一个 72 设计像素的圆盘落屏约 27 px，
            // 直接拿它当命中区会点十次中三次。外圈那 12 px 是给激光留的容差，
            // 完全透明，用户看不到，但抓得住。
            //
            // 【为什么是 +54 而不是 +48】
            // 缩略图下沿在 y = -54.5。盘子半径 36、命中框半高 48，
            // 中心放在 -54.5 + 54 = -0.5 吗？不是 —— 那样盘子会压到缩略图中线。
            // 贴着下沿内缩一个半径：中心 = -54.5 + 36 + 6 = -12.5，留 6 px 边距。
            // 命中框半高 48 会略微超出缩略图下沿 6 px，这正好是我们要的容差。
            v.DelRoot = Ui.NewRect("Del", v.Root, ThumbRight - 46f, ThumbBottom + 42f, 96f, 96f);

            v.DelDisc = Ui.Raw(v.DelRoot, "Disc", 0f, 0f, 72f, 72f, new Color(0.06f, 0.05f, 0.05f, 0.76f));
            v.DelDisc.texture = UiIcon.Dot;

            v.DelGlyph = Ui.Raw(v.DelRoot, "Glyph", 0f, 0f, 40f, 40f, new Color(0.94f, 0.72f, 0.66f, 1f));
            v.DelGlyph.texture = UiIcon.Trash;

            Ui.SetAlpha(v.Accent, 0f);
            SetLocalVisual(v, false);
            return v;
        }

        /// <summary>切换一张卡片的「本地」外观：绿点 + 垃圾桶一起显隐。</summary>
        static void SetLocalVisual(CardView v, bool local)
        {
            if (v == null) return;
            v.IsLocal = local;
            if (v.LocalDot != null) v.LocalDot.gameObject.SetActive(local);
            if (v.DelRoot != null) v.DelRoot.gameObject.SetActive(local);
        }

        /// <summary>
        /// 只重刷「本地」徽标与删除键，不动列表、不动选中、不动分页。
        ///
        /// 【为什么需要这个】
        /// 徽标是在 Bind() 里一次性设好的。下载完一张图之后如果不重建列表，
        /// 那一格会**一直不亮「本地」**，用户会以为没存进去 —— 实际上文件早就落盘了。
        /// 而为了刷新一个徽标去调 SetItems（重建整页、重发缩略图请求）代价太大，
        /// 还会顺手打断选中状态。
        ///
        /// 这里只对当前页可见的 12 张卡重算一次 LocalStore.Has()，
        /// 12 次 stat 的开销可以忽略。
        /// </summary>
        public void RefreshLocalMarks()
        {
            if (_cards == null) return;
            for (int slot = 0; slot < PageSize; slot++)
            {
                var v = _cards[slot];
                if (v == null || v.Slug == null) continue;
                if (!v.Root.gameObject.activeInHierarchy) continue;
                SetLocalVisual(v, LocalStore.Has(v.Slug));
            }
        }

        /// <summary>
        /// 后台同步进度：显隐进度盘并设百分比。
        /// 传负数 = 隐藏。
        ///
        /// 【为什么由 Gallery 提供而不是直接暴露 _ring】
        /// 进度盘的可见性和「画布本身是否可见」是联动的 —— 从全景返回时画布
        /// SetVisible(false/true) 一整块切换，若外部单独持有 _ring 引用，
        /// 就会出现「画布都关了，盘还亮着」这种半截状态。收在这里只有一个入口。
        /// </summary>
        public void SetSyncProgress(float p01)
        {
            if (_ring == null) return;
            if (p01 < 0f) { _ring.SetVisible(false); _ring.SetCaption(""); return; }
            _ring.SetVisible(true);
            _ring.Set(p01);
        }

        /// <summary>进度盘下方那行「3 / 84 张」。</summary>
        public void SetSyncCaption(string text)
        {
            if (_ring != null) _ring.SetCaption(text);
        }

        /// <summary>补上构建号（versionCode 只能从 Android 侧读，见 PanoApp.VersionText）。</summary>
        public void SetVersion(string text)
        {
            if (_ver != null && !string.IsNullOrEmpty(text)) _ver.text = text;
        }

        void UpdateHudFooter()
        {
            _hudFooter = string.Format("第 {0} / {1} 张　·　第 {2} / {3} 页　·　扳机 打开",
                _index + 1, Mathf.Max(_items.Count, 1), _page + 1, Mathf.Max(PageCount, 1));
        }

        /// <summary>
        /// 换一批条目，**并尽量停在原来那一格**。
        ///
        /// 【为什么不能再无条件归零】
        /// 原来这里写死 `_index = 0; _page = 0;`。在「打开一张图就自动下到本地」
        /// 上线之后，这行代码变成了用户每天都会撞上的毛病：
        /// 从画布第 4 页点开一张图 → 它被存进本地 → 回画布时列表重建 →
        /// 光标和页号被踢回第 1 页第 1 张。用户的原话是
        /// 「下载后连顺序和位置都变了，只该多一个本地标和删除键」。
        ///
        /// 现在按 **slug** 记住当前这一格，重建后把它找回来。
        /// 用 slug 而不是下标，是因为顺序规则改了之后（见 PanoApp.MergeItems，
        /// 顺序只由服务器清单决定）下标本来就是稳定的，slug 只是多一层保险 ——
        /// 万一哪天真有增删，也不会把用户扔回列表开头。
        ///
        /// 找不到（确实被删干净了）才退回 0，这是唯一合理的兜底。
        /// </summary>
        public void SetItems(List<PanoItem> items)
        {
            // 先记下「现在停在哪一张」。注意要在替换 _items 之前取，
            // 否则读到的已经是新列表了。
            string keepSlug = null;
            if (_items != null && _index >= 0 && _index < _items.Count)
            {
                var cur = _items[_index];
                if (cur != null) keepSlug = cur.Slug;
            }

            _items = items ?? new List<PanoItem>();
            _inButtons = false;
            _btnIndex = 0;

            int restored = -1;
            if (!string.IsNullOrEmpty(keepSlug))
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    var it = _items[i];
                    if (it != null && it.Slug == keepSlug) { restored = i; break; }
                }
            }

            if (restored >= 0)
            {
                _index = restored;
                _page = _index / PageSize;
            }
            else
            {
                _index = 0;
                _page = 0;
            }

            Bind();
        }

        public void Move(int delta)
        {
            if (_items.Count == 0) return;
            MoveTo(_index + delta);
        }

        /// <summary>
        /// 跳到指定下标。只有真的换了才重绑，避免每帧重画卡片。
        /// 现在只由方向键调用 —— 激光悬停不再改选中（那是「磁力」的来源）。
        /// </summary>
        public void MoveTo(int index)
        {
            if (_items.Count == 0) return;
            int next = Mathf.Clamp(index, 0, _items.Count - 1);
            if (next == _index && !_inButtons) return;
            _inButtons = false;
            _index = next;
            int page = _index / PageSize;
            if (page != _page) { _page = page; Bind(); }
            else ApplySelection();
        }

        /// <summary>
        /// 手柄射线命中哪张卡。返回全局下标，没命中 -1。
        /// 先把射线打到画布平面上，再逐张卡做矩形包含 —— 卡片有选中缩放，
        /// 所以用 InverseTransformPoint 反算，不自己减坐标。
        ///
        /// 【必须排除删除键】删除键是卡片的子物体，几何上落在卡片矩形内。
        /// 这里若不排除，指着「删除」按下扳机就会走 HitTest → 打开那张图，
        /// 而用户想删的东西一动没动 —— 这是最糟的一种误判。
        /// 排除之后，删除键由 HitTestDelete 单独负责。
        /// </summary>
        public int HitTest(Ray worldRay, out Vector3 worldHit)
        {
            worldHit = Vector3.zero;
            if (_root == null || _items.Count == 0) return -1;
            float dist;
            if (!Ui.RayToPlane(_root, worldRay, out worldHit, out dist)) return -1;

            for (int slot = 0; slot < PageSize; slot++)
            {
                var v = _cards[slot];
                if (v == null || v.Slug == null) continue;
                if (!v.Root.gameObject.activeInHierarchy) continue;
                if (!Ui.Contains(v.Root, worldHit)) continue;
                if (HitDeleteIn(v, worldHit)) continue;      // 指着删除键，不算指着卡片
                return _page * PageSize + slot;
            }
            return -1;
        }

        /// <summary>
        /// 射线是否命中某张卡上的「删除」键。返回全局下标，没命中 -1。
        ///
        /// 独立于 HitTest 是为了让 PanoApp 能把这个动作排在「打开」之前判断：
        /// 删除是不可逆操作，必须精确命中，不能靠「大区域先到先得」。
        /// </summary>
        public int HitTestDelete(Ray worldRay, out Vector3 worldHit)
        {
            worldHit = Vector3.zero;
            if (_root == null || _items.Count == 0) return -1;
            float dist;
            if (!Ui.RayToPlane(_root, worldRay, out worldHit, out dist)) return -1;

            for (int slot = 0; slot < PageSize; slot++)
            {
                var v = _cards[slot];
                if (v == null || v.Slug == null || !v.IsLocal) continue;
                if (!v.Root.gameObject.activeInHierarchy) continue;
                if (HitDeleteIn(v, worldHit)) return _page * PageSize + slot;
            }
            return -1;
        }

        /// <summary>世界点是否落在这一格的删除键矩形内。</summary>
        static bool HitDeleteIn(CardView v, Vector3 worldHit)
        {
            if (v == null || v.DelRoot == null) return false;
            if (!v.DelRoot.gameObject.activeInHierarchy) return false;
            return Ui.Contains(v.DelRoot, worldHit);
        }

        /// <summary>
        /// 手柄射线命中底部按钮条的哪个按钮。没命中 -1。
        /// 和卡片分开测，因为两者的命中优先级不同：按钮条在下方，
        /// 但它是「操作」入口，优先级更高 —— 指到它就该显示按钮的高亮。
        /// </summary>
        public int HitTestButton(Ray worldRay, out Vector3 worldHit)
        {
            worldHit = Vector3.zero;
            if (_root == null) return -1;
            float dist;
            if (!Ui.RayToPlane(_root, worldRay, out worldHit, out dist)) return -1;

            for (int b = 0; b < ButtonCount; b++)
            {
                var v = _buttons[b];
                if (v == null) continue;
                if (!v.Root.gameObject.activeInHierarchy) continue;
                if (Ui.Contains(v.Root, worldHit)) return b;
            }
            return -1;
        }

        /// <summary>按页跳（一次一屏），用于「翻页」而不是「翻一张」。</summary>
        public void MovePage(int dir)
        {
            if (_items.Count == 0) return;
            int page = Mathf.Clamp(_page + dir, 0, PageCount - 1);
            if (page == _page) return;
            _page = page;
            _index = Mathf.Clamp(page * PageSize, 0, _items.Count - 1);
            Bind();
        }

        /// <summary>
        /// 左右移动。焦点在按钮条上就是在三个按钮之间挪，
        /// 在卡片上就是换一张。
        /// </summary>
        public void MoveColumn(int dir)
        {
            if (dir == 0) return;
            if (_inButtons)
            {
                int next = Mathf.Clamp(_btnIndex + dir, 0, ButtonCount - 1);
                if (next == _btnIndex) return;
                _btnIndex = next;
                ApplySelection();
                return;
            }
            Move(dir);
        }

        void Bind()
        {
            for (int slot = 0; slot < PageSize; slot++)
            {
                int i = _page * PageSize + slot;
                var v = _cards[slot];
                bool has = i < _items.Count;
                v.Root.gameObject.SetActive(has);
                if (!has) { v.Slug = null; continue; }

                var item = _items[i];
                v.Slug = item.Slug;
                v.Label.text = Ui.Ellipsis(item.Title, 13);
                v.Tag.text = item.TierCount > 0 ? item.TierTag[0] : "";

                // 「本地」= 这一条存过头显里。判据用 LocalStore.Has（会验文件真的在），
                // 而不是只看清单 —— 用户用文件管理器删图之后，清单还留着，
                // 只查清单会一直亮着「本地」但那图其实打不开。
                SetLocalVisual(v, !string.IsNullOrEmpty(item.Slug) && LocalStore.Has(item.Slug));

                Texture cached;
                if (_thumbs.TryGetValue(item.Slug, out cached) && cached != null)
                {
                    v.Thumb.texture = cached;
                    v.Thumb.color = Color.white;
                }
                else
                {
                    v.Thumb.texture = null;
                    v.Thumb.color = new Color(0.16f, 0.19f, 0.15f, 1f);
                    RequestThumb(item, v);
                }
            }

            ApplySelection();
            UpdateHudFooter();
        }

        void ApplySelection()
        {
            for (int slot = 0; slot < PageSize; slot++)
            {
                int i = _page * PageSize + slot;
                var v = _cards[slot];
                bool on = i == _index && !_inButtons;
                v.Bg.color = on ? Ui.CardOn : Ui.Card;
                v.Label.color = on ? Ui.Paper : Ui.Muted;
                Ui.SetAlpha(v.Accent, on ? 1f : 0f);

                // 【不再放大 —— 这就是「磁力」的动感来源】
                // 原来选中态会 localScale 1.045。一旦激光同步选中，这个缩放就变成
                // 「光点扫过，卡片一张张弹起来」，看着像被磁铁吸。
                // 同步保留、动画去掉：只变底色和左侧金条，尺寸恒定，
                // 观感是「高亮跟着光点走」，不是「卡片扑上来」。
                v.Root.localScale = Vector3.one;
            }

            // 按钮条：焦点和激光悬停都点亮，同样不做缩放。
            ApplyButtonVisual();

            var cur = Current;
            if (cur != null && !_inButtons)
            {
                _hudTitle = cur.Title;

                var parts = new List<string>();
                if (!string.IsNullOrEmpty(cur.Group)) parts.Add(cur.Group);
                if (cur.TierCount > 0) parts.Add(cur.TierTag[0] + "　" + cur.TierW[0] + "×" + cur.TierH[0]);
                _hudSub = string.Join("　·　", parts.ToArray());
            }
            else if (_inButtons)
            {
                _hudTitle = ButtonLabels[Mathf.Clamp(_btnIndex, 0, ButtonCount - 1)];
                _hudSub = "扳机 执行　·　↑ 回到卡片";
            }

            UpdateHudFooter();
        }

        /// <summary>
        /// 离线预览专用：同步塞一张缩略图进缓存（批量模式里没有协程，
        /// 走不了 RequestThumb 那条异步路径）。
        /// </summary>
        public void InjectThumb(string slug, Texture2D tex)
        {
            var small = Downscale(tex);
            if (small == null) return;
            _thumbs[slug] = small;
            _thumbOrder.Add(slug);
        }

        // ------------------------------------------------------------ 缩略图

        void RequestThumb(PanoItem item, CardView view)
        {
            if (string.IsNullOrEmpty(item.ThumbUrl)) return;
            // 离线预览是编辑模式，起不了协程；那边用 InjectThumb 同步灌图
            if (!Application.isPlaying) return;
            if (_loading.Contains(item.Slug)) return;

            Texture cached;
            if (_thumbs.TryGetValue(item.Slug, out cached) && cached != null)
            {
                view.Thumb.texture = cached;
                view.Thumb.color = Color.white;
                return;
            }

            _loading.Add(item.Slug);
            string slug = item.Slug;
            string url = item.ThumbUrl;

            // 入队而不是直接开请求：并发闸门在这里统一管
            lock (_pending) _pending.Enqueue(delegate { StartThumbJob(slug, url, view, 0); });
            Pump();
        }

        /// <summary>有空闲名额就把排队里的活放出去。</summary>
        void Pump()
        {
            while (true)
            {
                System.Action job = null;
                lock (_pending)
                {
                    if (_active >= MaxConcurrent || _pending.Count == 0) break;
                    job = _pending.Dequeue();
                }
                _active++;
                job();
            }
        }

        void StartThumbJob(string slug, string url, CardView view, int attempt)
        {
            StartCoroutine(Http.GetTexture(url,
                delegate (Texture2D tex)
                {
                    _active--;
                    _loading.Remove(slug);
                    var small = Downscale(tex);
                    // 原图用完就扔。之前用 DownloadHandlerTexture 时 Unity 会自动回收，
                    // 现在纹理是我们自己 new 出来的，不显式 Destroy 就等于把
                    // 84 张 1024×512（带 mipmap 约 2.8 MB）全堆在内存里 —— 235 MB，
                    // G2 的 4 GB 扛不住。只留缩到 384×192 的那一份。
                    if (tex != null) Destroy(tex);
                    if (small != null)
                    {
                        _thumbs[slug] = small;
                        _thumbOrder.Add(slug);
                        Evict();
                        // 这一页里可能有多张卡都指向同一个 slug（分页切换后重复请求）
                        for (int s = 0; s < PageSize; s++)
                        {
                            if (_cards[s].Slug == slug)
                            {
                                _cards[s].Thumb.texture = small;
                                _cards[s].Thumb.color = Color.white;
                            }
                        }
                    }
                    Pump();
                },
                delegate (string err)
                {
                    _active--;
                    if (attempt < 1)
                    {
                        // 退避 0.6 秒重试一次。同一时刻并发太高时失败率明显上升，
                        // 隔开一拍通常就成功了；只有这一张图,重试成本可以忽略。
                        StartCoroutine(RetryThumb(slug, url, view, attempt + 1));
                        return;   // _loading 里先留着 slug,防止这期间又被排一次
                    }
                    _loading.Remove(slug);
                    // 缩略图失败不算错，卡片保持占位色即可，真正的报错留给全景加载
                    Debug.LogWarning("[Pano] 缩略图失败 " + err);
                    Pump();
                }, null, true));
        }

        IEnumerator RetryThumb(string slug, string url, CardView view, int attempt)
        {
            yield return new WaitForSecondsRealtime(0.6f);
            _active++;
            StartThumbJob(slug, url, view, attempt);
            Pump();
        }

        /// <summary>
        /// 直接把原图 blit 进一张小 RenderTexture 并常驻，不做 ReadPixels 回读 ——
        /// 回读会把 GPU 上的像素搬到 CPU 再传回 GPU，12 张要卡好几帧，
        /// 而卡片上只是当贴图用，RenderTexture 本来就能直接给 RawImage。
        /// </summary>
        static Texture Downscale(Texture2D src)
        {
            if (src == null) return null;
            RenderTexture rt = null;
            try
            {
                rt = new RenderTexture(ThumbW, ThumbH, 0, RenderTextureFormat.ARGB32);
                rt.wrapMode = TextureWrapMode.Clamp;
                rt.filterMode = FilterMode.Bilinear;
                rt.Create();
                Graphics.Blit(src, rt);
                return rt;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[Pano] 缩略图缩放失败：" + e.Message);
                if (rt != null) { rt.Release(); Object.Destroy(rt); }
                return null;
            }
            finally
            {
                Object.Destroy(src);   // 原图 2 MB，留着没有意义
            }
        }

        void Evict()
        {
            const int cap = 40;
            if (_thumbOrder.Count <= cap) return;
            // 从最旧的开始丢，但别丢当前页正在用的
            for (int i = 0; i < _thumbOrder.Count && _thumbOrder.Count > cap; )
            {
                string slug = _thumbOrder[i];
                bool visible = false;
                for (int s = 0; s < PageSize; s++) if (_cards[s].Slug == slug) visible = true;
                if (visible) { i++; continue; }

                Texture t;
                if (_thumbs.TryGetValue(slug, out t) && t != null)
                {
                    var rtx = t as RenderTexture;
                    if (rtx != null) rtx.Release();
                    Object.Destroy(t);
                }
                _thumbs.Remove(slug);
                _thumbOrder.RemoveAt(i);
            }
        }

        public void SetStatus(string text)
        {
            if (_status == null) return;
            // 内容一模一样就别再赋值：动态字体每次改文本都要重新光栅化字形、
            // 重新上传图集，在 Adreno 540 上这是实打实的掉帧源。
            if (_status.text == text) return;
            _status.text = text;
        }

        public void SetVisible(bool on)
        {
            if (_canvas != null) _canvas.gameObject.SetActive(on);
        }

        /// <summary>
        /// 把画布移到「当前视线正中」。从全景返回时调用。
        ///
        /// 【上一版为什么改坏了 —— 两个错误叠在一起】
        /// 错误 1：只转朝向、没转位置。画布挂在 rig 下，localPosition 恒为 (0,0,5.5)，
        ///   始终停在世界 +Z。转头 180° 后退出，画布还在背后 —— 用户原话「回头才看到画布」。
        /// 错误 2（其实是错误 1 的后果）：用户「回头」才看见画布，
        ///   是从背面看它，所以文字左右镜像。旋转本身用 yaw 是对的，不需要 +180。
        ///
        /// 这一版同时把位置和朝向都按视线重算：
        ///   · 位置 = 相机前向 × CanvasDist（画布中心落在视线正中）
        ///   · 朝向 = yaw（延续原始 identity 的朝向约定，保证不镜像）
        ///
        /// 【v1.64 又改了三处，因为用户报告「退出全屏后位置和转动关系都是错的」】
        /// a) 世界坐标直写。上一版手工 InverseTransformPoint 转回 rig 局部，
        ///    隐含前提是 rig 为 identity 且不是嵌套子物体；直写 position/rotation
        ///    由 Unity 自己按父级求逆，挂多深都对。
        /// b) 调用时机后移到 LateUpdate。原来从 OnApplicationFocus 里调，
        ///    那比 HeadPose 早整整一帧，读到的 cam.forward 是挂起前的旧姿态 ——
        ///    用户在播放器里转 180° 回来，画布就按旧视线摆到背后去了。
        /// c) 补一行 GAL-ALIGN 自检日志：画布法线与视线的夹角必须接近 0°，
        ///    这是「回来看到背面/侧面」唯一能在日志里查到的证据。
        /// </summary>
        public void AlignToView(Camera cam)
        {
            if (_canvas == null || cam == null) return;

            // 【姿态源：渲染用的立体视图矩阵，不是 cam.transform.forward】
            //
            // 这是两轮返工的根本原因。v1.65 用 cam.transform.forward 摆到 +f，
            // 用户说在后脑勺；v1.66 改成 -f，用户还说在后脑勺。两次日志：
            //   v1.65  cam前向Yaw=94.9°  → 摆到 +X
            //   v1.66  cam前向Yaw=13.7°  → 摆到 -Z
            // 说明 cam.transform.forward 既不是真实视线、也不是它的反向 ——
            // 它是「脚本层」的姿态（HeadPose 写进 localRotation 的值），
            // 而真正渲染用的是 SDK 在合成层算出来的立体视图矩阵，两者可以差任意角度。
            // 从系统播放器返回后，Activity 重建、XR 输入源重枚举，这个偏差尤其大。
            //
            // GetStereoViewMatrix 的逆 = 每眼的真实世界矩阵，取第 2 列就是
            // 渲染前向。工程里的 IpdText() 已经在用同一支 API 量眼距，可行。
            // 左眼矩阵即可（3DoF 下两眼朝向相同）。
            Vector3 f = Vector3.forward;
            float scriptYaw = Mathf.Atan2(cam.transform.forward.x, cam.transform.forward.z) * Mathf.Rad2Deg;
            try
            {
                Matrix4x4 eye = cam.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse;
                Vector3 eyeFwd = eye.GetColumn(2);        // 相机局部 +Z 在世界的方向
                eyeFwd.y = 0f;
                if (eyeFwd.sqrMagnitude > 1e-6f) f = eyeFwd.normalized;
            }
            catch (System.Exception) { f = cam.transform.forward; }

            // 只取水平分量：俯仰不参与，否则抬头退出会把画布掀起来。
            f.y = 0f;
            if (f.sqrMagnitude < 1e-6f) f = Vector3.forward;
            f.Normalize();

            // 【v1.64 改用世界坐标直写】
            // 上一版手工 InverseTransformPoint 转回 rig 局部再赋 localPosition。
            // 那样写有两个隐性前提：rig 必须是 identity 且不是嵌套子物体。
            // 直接写 transform.position / transform.rotation，Unity 自己按
            // 父级求逆 —— 无论画布挂在 rig 下还是将来挂得更深，结果都对。
            //
            // 位置 = 真实视线前方。姿态源已经换成渲染矩阵，所以这里恢复 +f。
            // v1.65/v1.66 两次失败都是因为用了脚本层姿态（见上方说明）。
            _canvas.transform.position = cam.transform.position + f * CanvasDist;

            // 朝向 = 真实视线方向，与「启动时 identity + 位于 +Z」的基准一致。
            // 启动基准：画布在 +Z 5.5、相机在原点看 +Z，显示正常 ——
            // 此时 canvas.forward = +Z = f。对齐后的相对方位必须保持相同。
            Quaternion worldRot = Quaternion.LookRotation(f, Vector3.up);
            _canvas.transform.rotation = worldRot;

            // 自检：canvas.forward 必须与渲染前向 f 同向。
            float face = Vector3.Angle(_canvas.transform.forward, f);
            float yaw = _canvas.transform.eulerAngles.y;
            // 【两套 yaw 都打出来】脚本层 vs 渲染层。
            // 如果它们差很多，就坐实了「cam.transform.forward 是过期姿态」这个根因。
            float renderYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            Debug.Log("[Pano] GAL-ALIGN · 脚本Yaw=" + scriptYaw.ToString("0.0")
                + "° 渲染Yaw=" + renderYaw.ToString("0.0")
                + "° 画布Yaw=" + yaw.ToString("0.0")
                + "° 法线夹角=" + face.ToString("0.0") + "°"
                + " camPos=" + cam.transform.position.ToString("0.00")
                + " 画布pos=" + _canvas.transform.position.ToString("0.00")
                + " 距离=" + Vector3.Distance(cam.transform.position, _canvas.transform.position).ToString("0.00"));
        }
    }
}
