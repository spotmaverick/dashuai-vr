// UI 文字。uGUI 的 Text 通过 CanvasRenderer 把「动态字体图集」绑到 _MainTex。
//
// 关键一点：动态字体图集是 Alpha8 —— 采样出来的 rgb 全是 0，只有 a 是字形覆盖度。
// 所以颜色必须整块取自顶点色，只把 alpha 乘上字形 alpha。
// 如果这里写成 color * tex（和 UiTex 一样），中文会渲染成一堆纯黑方块。
//
// 这也是上一版「文字全看不见」的另一半原因：内置的 GUI/Text Shader 被打包剥离后，
// Text 的默认材质没有着色器，直接变成洋红。
Shader "Pano/UiText"
{
    Properties
    {
        _MainTex ("Font Texture", 2D) = "white" {}
        _Color   ("Tint", Color) = (1,1,1,1)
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
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                fixed4 color  : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos   : SV_POSITION;
                float2 uv    : TEXCOORD0;
                fixed4 color : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.color = v.color * _Color;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                fixed4 c = i.color;
                c.a *= tex2D(_MainTex, i.uv).a;
                return c;
            }
            ENDCG
        }
    }
    Fallback Off
}
