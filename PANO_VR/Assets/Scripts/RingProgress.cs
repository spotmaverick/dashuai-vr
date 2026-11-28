using UnityEngine;
using UnityEngine.UI;

namespace Pano
{
    /// <summary>
    /// 环形进度盘：底环 + 进度弧 + 中心百分比文字。
    ///
    /// 【为什么不用 LineRenderer / Mesh 手搓】
    /// 圆环的「扫描式填充」在 shader 里最好写，但这个工程的 UI 着色器必须放 Resources
    /// 才不会被构建剥掉（见 Ui 注释），每加一支都要重走一次 GLES 变体编译。
    /// 用「预生成 25 张圆弧遮罩 + 换 texture 引用」实现：零 shader、零每帧分配、
    /// 4% 一格在直径 150 设计像素的盘上是 5.4°，肉眼看是连续的。
    ///
    /// 【为什么百分比用文字而不是只有环】
    /// 环只表达「大概三分之一还是三分之二」，读不出「还剩几张、还要多久」。
    /// 用户的原话是要看到百分比，所以中心必须有数字。
    /// </summary>
    public class RingProgress : MonoBehaviour
    {
        /// <summary>圆盘直径（设计像素）。150 在 5.5 m 画布上落屏约 56 px —— 能读出里面的数字。</summary>
        public const float Diameter = 150f;

        RawImage _track;        // 底环（半透明，显示「还没走的那部分」）
        RawImage _arc;          // 进度弧（黄铜色）
        Text _pct;              // 圆心的百分比
        Text _caption;          // 盘下方的「3 / 84 张」

        Texture2D[] _ladder;
        int _lastStep = -1;

        public static RingProgress Create(Transform parent, float x, float y)
        {
            var rt = Ui.NewRect("RingProgress", parent, x, y, Diameter, Diameter);
            var rp = rt.gameObject.AddComponent<RingProgress>();
            rp.Build(rt);
            return rp;
        }

        void Build(RectTransform rt)
        {
            float d = Diameter;

            _track = Ui.Raw(rt, "Track", 0f, 0f, d, d, new Color(1f, 1f, 1f, 0.18f));
            _track.texture = UiIcon.Ring;

            _arc = Ui.Raw(rt, "Arc", 0f, 0f, d, d, Ui.Brass);
            _ladder = UiIcon.BuildArcLadder();
            _arc.texture = _ladder[0];

            // 中心百分比。字号按圆盘内径（环内径 = 0.34/0.47 × 半边）反算：
            // 内径约 2 × 0.34 × d = 102 px，4 个字符「100%」需要每字约 24 px。
            _pct = Ui.Label(rt, "Pct", 0f, 0f, d - 36f, 48f, "0%", 34, Ui.Paper,
                            TextAnchor.MiddleCenter);

            // 计数放**右侧**而不是下方。
            //
            // 【为什么不能放下方 —— 撞上自诊断行】
            // 盘中心在 y = -880（画布设计坐标），直径 150，下沿 -955。
            // 若把 40 高的计数放在盘下（-989 附近），它占 -969..-1009，
            // 而自诊断行 `_status` 在 -995、占 -977..-1013 —— 直接重叠，
            // 两行字会糊在一起。可用纵向缝只有 -780（按钮条下沿）到 -977（诊断行上沿）
            // 的 197 px，装不下「盘 150 + 计数 40 + 间隙」。
            // 所以计数横着放：盘右沿 +20 开始，垂直居中。纵向仍只占 150。
            _caption = Ui.Label(rt, "Cap", d * 0.5f + 22f, 0f, 280f, 40f, "", 26, Ui.Muted,
                                TextAnchor.MiddleLeft);

            Set(0f);
        }

        /// <summary>设置为 0..1。内部量化到 4% 一格，只切纹理引用，不重建任何对象。</summary>
        public void Set(float p01)
        {
            if (float.IsNaN(p01)) return;
            p01 = Mathf.Clamp01(p01);

            // 【纹理和文字分开判重】
            // 原来这里是一句 `if (step == _lastStep) return;` 统一早退。
            // 问题在于 SetVisible(false) 期间进度可能被改过、_lastStep 却停住不动，
            // 再显示时两边就对不上了。分开判，各自幂等，怎么调都安全。
            int step = Mathf.RoundToInt(p01 * (_ladder.Length - 1));
            if (step != _lastStep)
            {
                _lastStep = step;
                if (_arc != null && step < _ladder.Length) _arc.texture = _ladder[step];
            }

            if (_pct != null)
            {
                string s = Mathf.RoundToInt(p01 * 100f) + "%";
                if (_pct.text != s) _pct.text = s;
            }
        }

        /// <summary>盘下那行「3 / 84 张」。传空字符串清掉。</summary>
        public void SetCaption(string text)
        {
            text = text ?? "";
            if (_caption == null || _caption.text == text) return;
            _caption.text = text;
        }

        public void SetVisible(bool on)
        {
            if (gameObject.activeSelf != on) gameObject.SetActive(on);
        }
    }
}
