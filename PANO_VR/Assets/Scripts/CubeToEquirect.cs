using System;
using UnityEngine;

namespace Pano
{
    /// <summary>
    /// 立方体六面 → 等距柱状（equirectangular）。整件事在 GPU 上完成。
    ///
    /// 【为什么值得单独写一个转换器】
    /// 抓回来的原始数据是 720yun 的立方体切片（六面），而 App 显示的是等距柱状。
    /// 这两种格式没法直接互转，中间必须过一次重采样。
    /// CPU 上做（tools/720yun/cube2equirect.py 那样）峰值要 3.9 GB，
    /// 头显只有 4 GB 内存而且还得留给引擎、眼缓冲和 IL2CPP 运行时 —— 必然 OOM。
    /// GPU 上做，中间量就是一块 RenderTexture。
    ///
    /// 【输出朝向 —— 实测确认过，不要动】
    /// 拉回电脑看过：天空在上、地平线正常、无撕裂。约定是：
    ///   RT 的第 0 行（GL 的下沿）= 球的底部（南极）
    ///   ReadPixels 不翻转，RT 第 r 行 → 贴图第 r 行
    ///   EncodeToJPG 把贴图第 0 行写成图片的**下**沿
    ///   所以图片顶部是北极。
    /// 这与 Pano360.shader 里 v = asin(y)/π + 0.5（抬头 v 增大）对得上。
    ///
    /// 【为什么要分带渲染】
    /// 16K 输出（16384×8192）时，中间量的峰值很吓人：
    ///   六面纹理  6 × 4096² × 4 = 402 MB
    ///   整幅 RT    16384 × 8192 × 4 = 536 MB
    ///   输出贴图   16384 × 8192 × 3 = 402 MB
    ///   合计约 1.3 GB —— G2 的 4 GB 内存扛不住，Android 会在中途把进程杀掉。
    ///
    /// 分带之后，RT 只需要覆盖整幅的一条横带，峰值降到 ~940 MB：
    ///   每一带单独渲染 + 回读，写进输出贴图对应的行区间，然后立刻释放这条 RT。
    /// 8K 的时候带高 = 整幅高度，走的还是原来那条一次成图的路径，输出完全不变。
    /// </summary>
    public static class CubeToEquirect
    {
        public const string ShaderName = "Pano/CubeToEquirect";

        /// <summary>
        /// 单条 RT 的像素数上限（33.5 Mpx ≈ 8192×4096）。
        /// 按这个上限算带高：16384 宽 → 带高 2048；8192 宽 → 带高 4096。
        /// </summary>
        const long MaxBandPixels = 33554432L;

        /// <summary>
        /// 六面 → 等距柱状。faces 的顺序必须是 f/l/r/b/u/d。
        /// 失败返回 null（不会抛异常，调用方只需要处理一个空结果）。
        /// </summary>
        /// <param name="bandRows">每一带的高度（行）。传 0 表示整幅一次画完。</param>
        public static Texture2D Convert(Texture2D[] faces, int outW, int outH, int bandRows = 0)
        {
            if (faces == null || faces.Length < 6) return null;
            for (int i = 0; i < 6; i++) if (faces[i] == null) return null;
            if (outW <= 0 || outH <= 0) return null;

            Shader sh = Resources.Load<Shader>("Shaders/PanoCubeToEquirect");
            if (sh == null) sh = Shader.Find(ShaderName);
            if (sh == null)
            {
                Debug.LogError("[Pano] 找不到立方体转换着色器：" + ShaderName);
                return null;
            }

            if (bandRows <= 0 || bandRows > outH) bandRows = outH;

            Material mat = null;
            Texture2D outTex = null;
            RenderTexture rt = null;

            try
            {
                mat = new Material(sh);
                mat.SetTexture("_F", faces[0]);
                mat.SetTexture("_L", faces[1]);
                mat.SetTexture("_R", faces[2]);
                mat.SetTexture("_B", faces[3]);
                mat.SetTexture("_U", faces[4]);
                mat.SetTexture("_D", faces[5]);

                outTex = new Texture2D(outW, outH, TextureFormat.RGB24, false);

                var prev = RenderTexture.active;

                for (int y0 = 0; y0 < outH; y0 += bandRows)
                {
                    int bandH = Mathf.Min(bandRows, outH - y0);

                    if (rt == null)
                    {
                        rt = new RenderTexture(outW, bandH, 0, RenderTextureFormat.ARGB32);
                        rt.wrapMode = TextureWrapMode.Clamp;
                        rt.filterMode = FilterMode.Bilinear;
                        rt.Create();
                        if (!rt.IsCreated())
                        {
                            Debug.LogError("[Pano] RenderTexture 创建失败 " + outW + "×" + bandH);
                            RenderTexture.active = prev;
                            UnityEngine.Object.Destroy(outTex);
                            return null;
                        }
                    }

                    // 这一带在整幅里的位置：y0 是起始行（从下往上数）
                    mat.SetVector("_OutSize", new Vector4(outW, bandH, 0f, 0f));
                    mat.SetVector("_VRange", new Vector4((float)y0 / outH, (float)bandH / outH, 0f, 0f));

                    // 白图当源：这个材质根本不看 _MainTex，Blit 只是拿它来铺一张全屏四边形。
                    // 顶点用 SV_POSITION 算经纬度，所以正反面朝向都不会错。
                    Graphics.Blit(Texture2D.whiteTexture, rt, mat);

                    RenderTexture.active = rt;
                    // Unity 2020.3 没有 (x,y,w,h,dx,dy,recalc) 这个重载，只有 Rect 那一版
                    outTex.ReadPixels(new Rect(0, 0, outW, bandH), 0, y0, false);
                    RenderTexture.active = prev;
                }

                outTex.Apply(false, false);

                outTex.wrapModeU = TextureWrapMode.Repeat;
                outTex.wrapModeV = TextureWrapMode.Clamp;
                outTex.filterMode = FilterMode.Bilinear;
                outTex.anisoLevel = 0;
                return outTex;
            }
            catch (Exception e)
            {
                Debug.LogError("[Pano] 立方体转等距柱状失败：" + e);
                if (outTex != null) UnityEngine.Object.Destroy(outTex);
                return null;
            }
            finally
            {
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                if (mat != null) UnityEngine.Object.Destroy(mat);
            }
        }

        /// <summary>
        /// 按输出宽度算合适的带高。
        /// 目标是让单条 RT 的像素数不超过 MaxBandPixels。
        /// </summary>
        public static int BandRowsFor(int outW, int outH)
        {
            if (outW <= 0 || outH <= 0) return 0;
            int rows = (int)(MaxBandPixels / outW);
            if (rows < 512) rows = 512;
            if (rows > outH) rows = outH;
            return rows;
        }
    }
}
