// 立方体六面 → 等距柱状（equirectangular）。在 GPU 上一次 Blit 出整张全景。
//
// 【为什么放在 GPU 上做】
// CPU 版本（tools/720yun/cube2equirect.py）要按条带算，一颗 6400 的立方体面
// 转出来是 25600×12800，整幅 float32 中间量要 3.9 GB，分条带才能压住峰值。
// 头显只有 4 GB 内存，而 Unity 这边连一张 8192×4096 的 RGBA 贴图都要 128 MB ——
// CPU 上做这件事必然 OOM。放到 GPU 上，中间量就是一块 RenderTexture，
// 一次 Blit 出结果，CPU 只碰「一张纹理」。
//
// 【映射公式：和 cube2equirect.py 逐字对齐】
// 主轴判定选面，px = (sc/ma+1)*0.5*S-0.5、py = (tc/ma+1)*0.5*S-0.5，
// 面内坐标 v 轴要翻 —— Python 的图像第 0 行是「上」，Unity 贴图的第 0 行是「下」。
// 这两套约定只要错一个，全景就会上下颠倒或者左右镜像，而且不报任何错。
//
// 【像素坐标用 SV_POSITION 取，不用 uv】
// RenderTexture 的朝向、Blit 的翻转策略、ReadPixels 的行序，三者叠在一起
// 最容易搞错方向。SV_POSITION 在 GL 里永远是「左下角为原点」，与贴图朝向无关，
// 拿来算经纬度就绝对不会再错。
Shader "Pano/CubeToEquirect"
{
    Properties
    {
        _F ("Face F", 2D) = "black" {}
        _L ("Face L", 2D) = "black" {}
        _R ("Face R", 2D) = "black" {}
        _B ("Face B", 2D) = "black" {}
        _U ("Face U", 2D) = "black" {}
        _D ("Face D", 2D) = "black" {}
        _OutSize ("Output Size", Vector) = (8192, 4096, 0, 0)
        _VRange ("V Range", Vector) = (0, 1, 0, 0)
    }

    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest Always
        Blend Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _F;
            sampler2D _L;
            sampler2D _R;
            sampler2D _B;
            sampler2D _U;
            sampler2D _D;
            float4 _OutSize;

            // 分带渲染用：这一趟画的是整幅图的哪一段
            //   x = 这一带的起始行（占整幅高度的比例，从底部数）
            //   y = 这一带占整幅高度的比例
            // 整幅一次画完时是 (0, 1)，此时公式和原来完全一样。
            float4 _VRange;

            struct appdata
            {
                float4 vertex : POSITION;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                return o;
            }

            // 面内坐标：u 跟着 sc 走，v 相对 Python 的行序翻转
            float2 FaceUV(float sc, float tc, float ma)
            {
                float u = sc / ma * 0.5 + 0.5;
                float v = 1.0 - (tc / ma * 0.5 + 0.5);
                return float2(u, v);
            }

            float4 frag(v2f i) : SV_Target
            {
                float2 px = i.pos.xy;
                float lon = (px.x / _OutSize.x - 0.5) * 2.0 * UNITY_PI;

                // 纬度：整幅一次画完时 vNorm 就是 px.y / 整幅高度；
                // 分带时把它还原成「整幅里的第几行」，公式对两种情况统一。
                float vNorm = _VRange.x + (px.y / _OutSize.y) * _VRange.y;
                float lat = (vNorm - 0.5) * UNITY_PI;

                float cl = cos(lat);
                float3 d = float3(cl * sin(lon), sin(lat), cl * cos(lon));

                float3 a = abs(d);
                float sc, tc, ma;
                float2 fuv;
                float3 c;

                // 主轴判定，顺序与 cube2equirect.py 一致：z 优先，其次 x，最后 y
                if (a.z >= a.x && a.z >= a.y)
                {
                    if (d.z > 0.0) { sc = d.x;  tc = -d.y; ma = d.z;  fuv = FaceUV(sc, tc, ma); c = tex2D(_F, fuv).rgb; }
                    else           { sc = -d.x; tc = -d.y; ma = -d.z; fuv = FaceUV(sc, tc, ma); c = tex2D(_B, fuv).rgb; }
                }
                else if (a.x > a.z && a.x >= a.y)
                {
                    if (d.x > 0.0) { sc = -d.z; tc = -d.y; ma = d.x;  fuv = FaceUV(sc, tc, ma); c = tex2D(_R, fuv).rgb; }
                    else           { sc = d.z;  tc = -d.y; ma = -d.x; fuv = FaceUV(sc, tc, ma); c = tex2D(_L, fuv).rgb; }
                }
                else
                {
                    if (d.y > 0.0) { sc = d.x; tc = d.z;  ma = d.y;  fuv = FaceUV(sc, tc, ma); c = tex2D(_U, fuv).rgb; }
                    else           { sc = d.x; tc = -d.z; ma = -d.y; fuv = FaceUV(sc, tc, ma); c = tex2D(_D, fuv).rgb; }
                }

                return float4(c, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
