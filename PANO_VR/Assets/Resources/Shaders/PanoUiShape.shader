// UI 实色块（面板、选中描边、进度条）。
//
// 为什么自己写：这个工程里所有 UI 都是运行时用脚本建的，构建期没有任何资产引用
// 内置的 UI/Default，Unity 会把它剥掉；真机上 CanvasRenderer 拿到没有着色器材质的
// Graphic，画出来就是 Unity 标志性的洋红方块。所以 UI 用到的三支着色器全部自己带，
// 放 Resources 下、用 Resources.Load 取 —— 只要进了 Resources 就一定会打进包。
//
// 顶点色就是 uGUI 传下来的 tint（Image.color），所以不需要额外属性。
Shader "Pano/UiShape"
{
    Properties
    {
        // uGUI 会对每个 Graphic 调 CanvasRenderer.SetTexture，材质上没有 _MainTex 时
        // 某些 Unity 版本会报 "material doesn't have texture property"。声明但不采样即可。
        _MainTex ("(unused)", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Transparent"
            "IgnoreProjector" = "True"
            "RenderType" = "Transparent"
            "PreviewType" = "Plane"
        }
        Cull Off
        Lighting Off
        ZWrite Off
        ZTest Always          // UI 永远压在场景前面，球体和 HUD 不会互相裁切
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            fixed4 _Color;

            struct appdata
            {
                float4 vertex : POSITION;
                fixed4 color  : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos   : SV_POSITION;
                fixed4 color : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color * _Color;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                return i.color;
            }
            ENDCG
        }
    }
    Fallback Off
}
