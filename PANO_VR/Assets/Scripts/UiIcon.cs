using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 程序生成的 UI 图标（实心圆、垃圾桶剪影）与环形进度盘。
    ///
    /// 【为什么不用图片资源】
    /// 这套 UI 全部是运行时 new 出来的，图片资源要靠 Resources 引用才会打进包，
    /// 一旦引用关系变了，图标就变成空白 —— 而且不报错，只是看不见。
    /// 用代码逐像素生成，构建期没有任何资产依赖，改形状就是改代码，永远不会掉。
    ///
    /// 【为什么纹理只存 alpha、颜色靠 tint】
    /// 同一张圆形遮罩既能当绿色本地徽标，也能当深色底盘，不用生成两份。
    /// 垃圾桶同理：红色 tint 出删除红、纸白 tint 出浅色图标。
    ///
    /// 【抗锯齿靠 4×4 超采样】
    /// 图标最终只占 40 来个设计像素，硬边会抖。每像素取 16 个子样本算覆盖度，
    /// 边缘得到 16 级过渡。64×64×16 次判定只在首次使用时跑一次，可以忽略。
    /// </summary>
    public static class UiIcon
    {
        const int Size = 64;
        const int SS = 4;                   // 每轴超采样数

        static Texture2D _dot, _trash;
        static Texture2D _ring;

        // ------------------------------------------------------------ 对外

        /// <summary>实心圆（本地徽标、进度盘底盘、进度盘前景共用）。</summary>
        public static Texture2D Dot
        {
            get
            {
                if (_dot == null) _dot = BuildMask("PanoDot", InCircle);
                return _dot;
            }
        }

        /// <summary>垃圾桶剪影。</summary>
        public static Texture2D Trash
        {
            get
            {
                if (_trash == null) _trash = BuildMask("PanoTrash", InTrash);
                return _trash;
            }
        }

        /// <summary>
        /// 环形进度盘的「静态底环」：一圈宽边圆环，中间挖空。
        /// 进度本身不靠这张图 —— 见 <see cref="MakeArcTexture"/>。
        /// </summary>
        public static Texture2D Ring
        {
            get
            {
                if (_ring == null) _ring = BuildMask("PanoRing", InRing);
                return _ring;
            }
        }

        /// <summary>
        /// 生成一张「按百分比预留的圆弧」遮罩，与 <see cref="Ring"/> 叠加即得进度环。
        ///
        /// 【为什么用扫描式而不是 Shader】
        /// 圆环进度条的标准做法是屏空间 atan2 + 阈值判断。但那要新增一支着色器，
        /// 而这个工程的着色器必须放 Resources 才不会被打包剥掉（见 Ui 的注释），
        /// 而且每加一支就要考虑一次 GLES 编译变体 —— 为了一个进度条不值得。
        ///
        /// 【为什么不做每帧重建纹理】
        /// 百分比每变一次就 new 一张 64×64 纹理，75 fps 下会产生大量 GC 垃圾。
        /// 所以这里**预生成 25 张**（每 4% 一张），进度变化时只切换 texture 引用，
        /// 零分配。视觉上 4% 一格在 90 像素的圆盘上是 3.6°，肉眼看是连续的。
        /// </summary>
        public static Texture2D[] BuildArcLadder()
        {
            const int steps = 25;                       // 0%..100%，每 4% 一张
            var ladder = new Texture2D[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float pct = i / (float)steps;
                ladder[i] = BuildArc("PanoArc" + i, pct);
            }
            return ladder;
        }

        // ------------------------------------------------------------ 形状判定

        /// <summary>以 (0.5,0.5) 为心、半径 0.47 的圆。留 0.03 余量给超采样过渡。</summary>
        static bool InCircle(float u, float v)
        {
            float dx = u - 0.5f, dy = v - 0.5f;
            return dx * dx + dy * dy <= 0.47f * 0.47f;
        }

        /// <summary>圆环：外半径 0.47、内半径 0.34，环宽约 28% 半径。</summary>
        static bool InRing(float u, float v)
        {
            float dx = u - 0.5f, dy = v - 0.5f;
            float d2 = dx * dx + dy * dy;
            return d2 <= 0.47f * 0.47f && d2 >= 0.34f * 0.34f;
        }

        /// <summary>
        /// 垃圾桶。v 从 0（底）到 1（顶）。
        ///
        /// 比例按扁平图标惯例：盖比桶身宽、提手在盖上方居中、桶身略呈倒梯形。
        /// 竖槽是**挖空**的 —— 挖空比另外画浅色竖线保险得多，
        /// 底下可能是缩略图上任意颜色，画上去的线会和背景撞色。
        /// </summary>
        static bool InTrash(float u, float v)
        {
            // 提手
            if (v >= 0.80f && v <= 0.93f && u >= 0.38f && u <= 0.62f) return true;

            // 桶盖
            if (v >= 0.70f && v < 0.80f && u >= 0.14f && u <= 0.86f) return true;

            // 桶身：从盖下沿 0.70 到 0.09，宽度线性收窄
            if (v >= 0.09f && v < 0.70f)
            {
                float t = (0.70f - v) / 0.61f;              // 0 = 上，1 = 下
                float half = Mathf.Lerp(0.345f, 0.275f, t);
                if (u < 0.5f - half || u > 0.5f + half) return false;

                // 三条竖槽
                for (int i = 0; i < 3; i++)
                {
                    float cx = 0.5f + (i - 1) * 0.145f;
                    if (Mathf.Abs(u - cx) < 0.026f && v > 0.19f && v < 0.62f) return false;
                }
                return true;
            }
            return false;
        }

        // ------------------------------------------------------------ 光栅化

        /// <summary>把「点是否在形状内」判定成 4×4 超采样的 alpha 遮罩。</summary>
        static Texture2D BuildMask(string name, System.Func<float, float, bool> inside)
        {
            var tex = NewTex(name);
            var px = new Color32[Size * Size];
            float step = 1f / (Size * SS);

            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    int hit = 0;
                    for (int sy = 0; sy < SS; sy++)
                    {
                        for (int sx = 0; sx < SS; sx++)
                        {
                            float u = (x * SS + sx + 0.5f) * step;
                            float v = (y * SS + sy + 0.5f) * step;
                            if (inside(u, v)) hit++;
                        }
                    }
                    // 白色 + alpha 覆盖度：颜色交给 RawImage.color 的 tint 决定
                    px[y * Size + x] = new Color32(255, 255, 255, (byte)(hit * 255 / (SS * SS)));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, false);
            return tex;
        }

        /// <summary>
        /// 从 12 点方向顺时针扫过 <paramref name="pct"/> 比例的一圈圆弧。
        ///
        /// 角度约定：0 = 正上方，顺时针增大。屏幕坐标 v 向上，
        /// 所以正上方是 +Y，顺时针在 u 增大方向 —— atan2(dy, dx) 的度量方式
        /// 与「从 +Y 起、顺时针」相差一个坐标轴交换，这里显式处理：
        ///   dir = (sin θ, cos θ)，θ 从 0 顺时针增大 → 起点 (0,1) 即正上方。
        /// </summary>
        static Texture2D BuildArc(string name, float pct)
        {
            var tex = NewTex(name);
            var px = new Color32[Size * Size];
            float step = 1f / (Size * SS);
            float sweep = Mathf.Clamp01(pct) * Mathf.PI * 2f;

            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    int hit = 0;
                    for (int sy = 0; sy < SS; sy++)
                    {
                        for (int sx = 0; sx < SS; sx++)
                        {
                            float u = (x * SS + sx + 0.5f) * step;
                            float v = (y * SS + sy + 0.5f) * step;
                            if (!InRing(u, v)) continue;

                            float dx = u - 0.5f, dy = v - 0.5f;
                            // 从正上方顺时针的角度，范围 [0, 2π)
                            float ang = Mathf.Atan2(dx, dy);
                            if (ang < 0f) ang += Mathf.PI * 2f;
                            if (ang <= sweep) hit++;
                        }
                    }
                    px[y * Size + x] = new Color32(255, 255, 255, (byte)(hit * 255 / (SS * SS)));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, false);
            return tex;
        }

        static Texture2D NewTex(string name)
        {
            var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
            tex.name = name;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.DontSave;
            return tex;
        }
    }
}
