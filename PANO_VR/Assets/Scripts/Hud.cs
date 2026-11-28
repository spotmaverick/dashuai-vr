using UnityEngine;
using UnityEngine.UI;

namespace Pano
{
    /// <summary>
    /// 近距文字层（HUD）。参考 PICO 本地菜单的做法：文字浮在 2.2 m，
    /// 大字号、无底板、纯文字，卡片网格仍然留在 5.5 m。
    ///
    /// 【为什么必须单独一层，而不是把画廊画布的字放大】
    /// 画廊画布在 5.5 m，画布只占视野 46% —— 那一圈字在屏幕上只有二十来像素高，
    /// 放大字号也没用：屏幕就那么多像素，字只会变粗变糊，不会变清楚。
    /// 把字搬到 2.2 m、并且让「1 设计像素 = 1 屏幕像素」之后，
    /// 同样 90 px 的字在屏幕上是实打实的 90 px。
    ///
    /// 【尺寸是怎么定的】
    /// 视野 101°、每眼 1440 px → 约 14.3 px/度。
    /// 2.2 m 处一个设计像素想要对上 1 个屏幕像素，需要 scale = 5.36 m ÷ 1440 ≈ 0.00372；
    /// 这里取 0.003（略保守，多留一点余量），800×900 的设计画布
    /// 落屏约 815×900 px，采样比接近 1.0 —— 这是这套字号能锐利的前提。
    ///
    /// 【布局】标题在视野上方约 30°，正好落在卡片画布（占视野 46%，上沿 +29°）之外，
    /// 不会压住卡片。
    /// </summary>
    public class Hud : MonoBehaviour
    {
        /// <summary>
        /// HUD 距离（米）。**必须等于 Gallery.CanvasDist**。
        ///
        /// 【3.0 → 5.5：用户要求「和缩略图同一个距离」】
        /// 之前 HUD 在 3.0 m、卡片画布在 5.5 m，两者差了 2.5 m ——
        /// 读场景名时眼睛聚焦在近处，抬眼去看缩略图又要重新对焦到远处，
        /// 一来一回眼睛很累，而且两层字在余光里会「浮」在不同深度上。
        ///
        /// 【为什么只改这个常量、y 坐标和字号一个都不用动】
        /// 任何元素在视野里的角位置是 atan(y × Scale / Dist)。
        /// 只要让 Scale 按 Dist 同比例放大（见下面的 0.005133），
        /// 这个比值完全不变 —— 所以整块 HUD 的**视觉布局一模一样**，
        /// 只是整体从 3 m 推到了 5.5 m，和缩略图落在同一个焦平面上。
        /// 这也是这一版唯一改动的地方：两个常量。
        ///
        /// 【为什么不能只改 Dist 不改 Scale】
        /// 张角与距离成反比。只推远会把字缩小到 55%，而「1 设计像素 ≈ 1 屏像素」
        /// 这条前提一旦破坏，字会立刻变糊 —— 那正是当初从 2.2 m 挪到 3.0 m 时
        /// 同时放大字号的原因。
        /// </summary>
        public const float Dist = 5.5f;

        /// <summary>
        /// 设计像素 → 米的映射。
        ///
        /// 0.0028 @ 3.0 m → **0.005133 @ 5.5 m**：
        /// 严格按 0.0028 × (5.5 / 3.0) 得到，保证每个设计像素的**张角**与上一版相同。
        /// 800 px 设计宽度在 5.5 m 处的张角 = 2 × atan(800×0.005133/2 / 5.5) = 41.0°，
        /// 与旧版 2 × atan(800×0.0028/2 / 3.0) = 41.0° 完全一致。
        ///
        /// 【落屏像素数没变】
        /// 每眼 1920 px / 垂直 fov 90° ≈ 21.3 px/度，41.0° → 874 px。
        /// 旧版算下来同样是 874 px，所以采样比不变，清晰度不会退。
        /// </summary>
        const float Scale = 0.005133f;

        /// <summary>切场景后这段时间内显示名称与分辨率。</summary>
        const float FlashSeconds = 5f;
        const float FlashFade = 0.6f;      // 最后这段时间淡出

        Canvas _canvas;
        Text _title;
        Text _sub;
        Text _footer;
        Text _flashName;
        Text _flashMeta;

        float _flashUntil = -1f;
        string _lastFlashKey;
        bool _shown = false;

        public static Hud Create(Transform parent, Camera cam)
        {
            var go = new GameObject("Hud");
            go.transform.SetParent(parent, false);

            var hud = go.AddComponent<Hud>();
            hud.Build(cam);
            return hud;
        }

        void Build(Camera cam)
        {
            // 900 → 1000：标题 130 px 高 170 需要到 y=505，原画布半高只有 450，
            // 会被裁在画布边缘外（Unity 的 RectTransform 不会自动扩展，超出部分直接不画）。
            _canvas = Ui.NewCanvas("HudCanvas", transform, new Vector2(800f, 1000f),
                                   new Vector3(0f, 0f, Dist), cam);

            // Ui.NewCanvas 默认 1 px = 1 mm（scale 0.001）。HUD 要的是「1 px = 1 屏 px」，
            // 所以把 scale 提到 0.003 —— 800 px 的设计宽度落屏约 815 px。
            var rt = _canvas.GetComponent<RectTransform>();
            rt.localScale = Vector3.one * Scale;
            _canvas.sortingOrder = 20;          // 压在画廊画布之上

            // 上方：场景标题（视野 +30° 左右，卡片画布之外）
            // 字号 90 → 130、44 → 68：抵消距离 2.2 → 3.0 带来的缩小，净结果更大
            // y=410 而不是 420：130 px 高的标题中心放 420 时上沿到 505，
            // 超出画布半高 500 会被裁掉 5 px（RectTransform 不会自动撑高父级）。
            _title = Ui.Label(rt, "Title", 0f, 408f, 800f, 170f, "", 130, Ui.Paper, TextAnchor.MiddleCenter);
            _sub = Ui.Label(rt, "Sub", 0f, 316f, 800f, 96f, "", 68, Ui.Muted, TextAnchor.MiddleCenter);

            // 下方：页码与提示
            // -400 → -330：用户要求「下方的操作说明靠近中间一点」，同时字放大（42 → 72）
            _footer = Ui.Label(rt, "Footer", 0f, -330f, 820f, 100f, "", 72, Ui.Muted, TextAnchor.MiddleCenter);

            // 切场景时闪现：名称 + 分辨率，居中偏上
            _flashName = Ui.Label(rt, "FlashName", 0f, 120f, 800f, 140f, "", 100, Ui.Paper, TextAnchor.MiddleCenter);
            _flashMeta = Ui.Label(rt, "FlashMeta", 0f, 30f, 800f, 96f, "", 64, Ui.Brass, TextAnchor.MiddleCenter);
            SetAlpha(_flashName, 0f);
            SetAlpha(_flashMeta, 0f);
        }

        public void SetTitle(string title, string sub)
        {
            title = title ?? "";
            sub = sub ?? "";
            // 每帧调用也要安全：只有内容真的变了才赋值，否则 Text 会每帧重建网格
            if (_title != null && _title.text != title) _title.text = title;
            if (_sub != null && _sub.text != sub) _sub.text = sub;
        }

        public void SetFooter(string text)
        {
            text = text ?? "";
            if (_footer != null && _footer.text != text) _footer.text = text;
        }

        /// <summary>
        /// 切场景后显示 5 秒「名称 + 分辨率」。同一张图重复调用不会重置计时，
        /// 避免用户每按一次方向键就看到文字重新跳出来。
        /// </summary>
        public void FlashScene(string title, string meta)
        {
            string key = (title ?? "") + "|" + (meta ?? "");
            if (key == _lastFlashKey) return;
            _lastFlashKey = key;

            if (_flashName != null) _flashName.text = title ?? "";
            if (_flashMeta != null) _flashMeta.text = meta ?? "";
            _flashUntil = Time.unscaledTime + FlashSeconds;
            SetAlpha(_flashName, 1f);
            SetAlpha(_flashMeta, 1f);
        }

        /// <summary>观看态只留切图提示，画廊态才显示标题和页码。</summary>
        public void SetChromeVisible(bool on)
        {
            if (_shown == on) return;   // 每帧调用也安全
            _shown = on;
            if (_title != null) _title.gameObject.SetActive(on);
            if (_sub != null) _sub.gameObject.SetActive(on);
            if (_footer != null) _footer.gameObject.SetActive(on);
        }

        void Update()
        {
            if (_flashUntil < 0f) return;

            float left = _flashUntil - Time.unscaledTime;
            if (left <= 0f)
            {
                SetAlpha(_flashName, 0f);
                SetAlpha(_flashMeta, 0f);
                _flashUntil = -1f;
                return;
            }

            // 最后 0.6 秒线性淡出，不要啪一下消失
            float a = left < FlashFade ? (left / FlashFade) : 1f;
            SetAlpha(_flashName, a);
            SetAlpha(_flashMeta, a);
        }

        static void SetAlpha(Text t, float a)
        {
            if (t == null) return;
            var c = t.color;
            c.a = a;
            t.color = c;
        }
    }
}
