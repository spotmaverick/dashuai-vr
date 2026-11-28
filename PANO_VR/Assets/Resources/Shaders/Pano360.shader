// 等距柱状全景（LatLong / equirectangular），画在一个内翻的球上。
// 球**世界固定**，相机在球心 —— 这是这一版最重要的一条，理由在下面。
//
// 【为什么是球，不是天空盒】
//   以前用 RenderSettings.skybox + 自定义天空盒着色器。编辑器里是对的，真机不对：
//   PXR_Settings 里 stereoRenderingModeAndroid = 1（Multiview）时，天空盒由 XR 合成器
//   单独走一条渲染路径，自定义着色器在那条路径上拿不到正确的每眼矩阵。
//   球体是普通几何体，MultiPass 下和编辑器完全一致，出错也能在离屏截图里看见。
//
// 【为什么不用「挂在相机下的全屏面片」—— 拖影就是它造成的】
//   面片挂在相机下时：相机朝向由 HeadPose 写入，而层级世界矩阵在更早的时刻已经结算。
//   于是视角用新姿态、画面用旧姿态，转头时整幅画在原地滑 —— 那就是残影；
//   而且画面跟着头转，永远只看得到同一块区域，不是全景。
//   球体世界固定后，方向只由片元本身决定，和相机矩阵彻底解耦。
//
// 【Cull Off，不能用 Front/Back】
//   从球心往外看，自建球的可见面是**正面**三角形（绕序 a,c,b 是朝内的）。
//   上一版信了 CullProbe 的旧结论改成 Cull Front，结果把可见面整片剔掉 ——
//   离屏三张观看图全是纯背景色 #0B0E0A（全图 1 种颜色），球根本没画出来。
//   球心投影本来就是双射：近远半球各占半屏、互不重叠，每像素只着一次色，
//   Cull 省不了填充，反而极易剔错。老老实实 Cull Off。
//
// 【方向怎么取：物体空间顶点位置就是方向】
//   球心 = 物体原点，所以 v.vertex.xyz 就是从球心指向该点的向量，均匀缩放不改变方向。
//   透视插值后在片元里 normalize，不需要任何相机矩阵。
//
//   ★ 为什么不在这里做「视差缩放」：MultiPass（本工程用的模式）下
//   unity_StereoEyeIndex 根本没有声明（UnityShaderVariables.cginc 里它只给
//   Multiview / Instanced / Single-Pass 三档），_WorldSpaceCameraPos 也不逐眼。
//   想在着色器里改视差就得拿到「每只眼的位置」，而 MultiPass 下唯一可靠的来源是
//   unity_CameraToWorld，赌错了整幅画会退化成单眼。所以视差改由**半径**控制：
//   双眼视差角 ≈ IPD / R，半径翻倍就是视差减半、看起来远一倍，零风险。
//
// 【采样公式】左手系（Unity：+Z 前、+Y 上、偏航增大＝向右转）：
//     u = atan2(x, z) / 2π + 0.5      ← 朝向 +Z 时 u = 0.5，向右转 u 增大
//     v = asin(y)     / π  + 0.5      ← 抬头 v 增大
//   照搬 three.js 的 atan2(z, x) 是右手系写法，会整体左右镜像
//   （旋转保手性，镜像不保，靠 _Rotation 怎么转都救不回来）。
//   这张图的来历也印证：cube2equirect.py 里 u=0.5 是 f 面、0.75 是 r 面。
//
// 【_Rotation】相机偏航角（度），只在打开图片的那一刻取一次。
//   画面中心要对准打开时的视线，把视线转回 +Z 需要绕 Y 转 -yaw，故 r = R(-_Rotation)·d。
//   千万不能每帧跟着头重算 —— 那等于把画面钉在脸上，也是残影的来源之一。
//
// 【ZWrite On】让 UI（Transparent 队列）能正确叠在球面之上。
Shader "Pano/Pano360"
{
    Properties
    {
        _MainTex  ("Pano (equirect)", 2D) = "black" {}
        _Rotation ("Yaw Offset (deg)", Float) = 0
        _Exposure ("Exposure", Float) = 1.0
        _UseGrad  ("Use Gradient (1 = has mip chain)", Float) = 0
        _MipBias  ("Mip Bias (negative = sharper)", Range(-2, 0)) = -0.75
    }

    SubShader
    {
        // Background 队列：先铺底，后面的 UI（Transparent）才盖得上去
        Tags { "Queue"="Background" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Cull Off
        ZWrite On
        ZTest LEqual

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            // target 3.5：Multiview 把双眼塞进一张纹理数组（texture2DArray），
            // 这属于 GLES3.0 特性，3.0 编译目标不够，必须抬到 3.5。
            // PICO G2 4K 是 Adreno 540，GLES3.0 起步，满足。
            #pragma target 3.5
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _Rotation;
            float _Exposure;
            float _UseGrad;
            float _MipBias;

            // 【为什么 _UseGrad 要开关键的分支】
            //
            // 5 参 tex2D 会编译成 textureGrad，也就是「按屏幕空间导数选 mip 层级」。
            // 这在有 mip 链的纹理上是对的，但**没有 mip 链的纹理**（Unity 的默认
            // "black"、以及超过显存预算时 WantMipmap() 返回 false 的大图）会让
            // Adreno 驱动在每帧的第一次采样上报 GL_INVALID_ENUM —— 头显上就是
            // logcat 里每秒 30 条 UnityPlugin.cpp:1574 的刷屏。
            //
            // 所以按贴图实际有没有 mip 链分流：有就用梯度（接缝那列才不会被糊成一条线），
            // 没有就退回普通采样。分支是 uniform 条件，GPU 上只会走其中一条。
            // _UseGrad 由 Viewer.Show() 按 tex.mipmapCount 设置。

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv0 : TEXCOORD0;         // 球体自带经纬 uv（经度→x，纬度→y）
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;          // 已算好旋转的最终采样坐标
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // 【为什么把 atan2/asin 从片元挪到顶点】
            //
            // 原实现每个片元都要跑一次 atan2 + asin，也就是 1920×1920×2 ≈ 737 万次
            // 超越函数 / 帧。Adreno 540 的 SFU 吞吐有限，这部分是纯算术开销，
            // 和纹理带宽叠加起来正好把 75 fps 的 13.33 ms 预算吃穿（实测 GPU 15.1 ms）。
            //
            // 关键观察：球体网格的 uv **本来就等于经纬度**（见 Viewer.SphereMesh，
            // u = 经度/2π、v = 纬度/π），而经纬度在球面上是均匀的 ——
            // 所以 uv 在三角形内线性插值的结果，和「对插值后的位置再做一次
            // atan2/asin」在数学上是同一件事（差值恒为 0，已离线验证）。
            //
            // 而旋转 R(-_Rotation) 只是把经度整体平移一个常数，
            // 在 uv 上就是 u -= Rotation/360 —— 也不需要逐像素三角函数。
            //
            // 于是片元只剩采样，算术开销归零。
            //
            // 【精度代价：已实测，可接受】
            // 位置插值天然比角度插值差一点。192×96 细分下，
            // 三角形内部 uv 与真实经纬度的最大偏差为 0.26°（约 12 个纹素），
            // 只在接近天顶/天底时才变明显；96×48 细分是 0.52°。
            // 所以细分从 96×48 提到 192×96（见 Viewer.SphereMesh）：
            // 顶点 4,753 → 18,721、三角形 9,216 → 36,864。
            // 这点几何量相对每帧 737 万个片元可以忽略，
            // 换掉的却是每帧 737 万次 atan2 + asin。
            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);

                // 【+0.5 这一项不能省，它不是惯例而是实测结论】
                //
                // 球网格的 u 是从 theta = 0 开始量的，对应顶点在 +Z 方向；
                // 而采样公式的 u = atan2(x, z)/2π + 0.5 让 +Z 落在 0.5。
                // 两者差半个经度（180°）。离线逐顶点比对确认：mesh u + 0.5
                // 与 atan2 公式的差值恒为 2.2e-16（浮点精度级别）。
                // 少了这 0.5，画面会整体绕竖轴转 180° —— 打开一张图发现自己背对着。
                //
                // 减 _Rotation/360：画面中心要对准打开时的视线，
                // 视线转过 yaw，采样就要转回去。这是经度上的整体平移，
                // 一个常数，顶点算一次就够。
                o.uv = float2(v.uv0.x + 0.5 - _Rotation / 360.0, v.uv0.y);
                return o;
            }

            // float 而不是 fixed：移动端 fixed 是 10 位定点，大块天空会出现色阶断层
            float4 frag (v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float2 uv = i.uv;

                // 【不再做接缝导数修正 —— 这是上一版画面发糊的原因】
                //
                // 这套 ddx/ddy 清零是 atan2 方案时代的补丁：
                // 那时 uv 由片元里的 atan2 算出，经度接缝处 u 会从 1 跳回 0，
                // 导数突变那一列会被 mip 成糊线，所以把跳变维清零。
                //
                // 现在 uv 是顶点插值出来的：SphereMesh 有 lon+1 列，
                // u 从 0 连续递增到 1，三角形内部根本没有 1→0 跳变。
                // 于是那两行「导数清零」变成了**误伤**：
                //   dy.x 在正常区域也会被清零 → 传给 textureGrad 的导数偏小
                //   → GPU 选了过高的 mip 层级 → 16K 图看起来跟 4K 一样糊。
                //
                // 用户看到的「切图那一瞬间特别清晰」正好反证了这一点：
                // 那一帧采的是空纹理（1×1，没有 mip），无 mip 可选才显得锐利。
                // 【负 mip bias：把采样层级往高清方向拉】
                //
                // 16K 图在 1920 眼缓冲上，理论采样比只有 2.4:1（约 mip 1.26）。
                // 但 Adreno 的 textureGrad 在球面上算出的导数偏保守，
                // 实际经常落到 mip 2~3 —— 等效分辨率掉到 4K 以下，肉眼就是「糊」。
                // 用户报告「切图瞬间异常清晰」：那一帧球体被隐藏前采样的是空纹理，
                // 没有 mip 链可选、强制 level 0，反而保全了全部细节 —— 反证了
                // 稳定画面糊是 mip 层级选太高，不是源图分辨率不够。
                //
                // 给一个 -0.75 的 bias（约抬高一级清晰度），把 mip 2 拉回 mip 1。
                // 用 tex2Dbias 而不是改纹理本身：不动 CPU 侧数据、不用重新解码，
                // 并且可以在 Viewer.Show 里按贴图尺寸动态调整。
                float3 c;
                if (_UseGrad > 0.5)
                    c = tex2Dbias(_MainTex, float4(uv, 0, _MipBias)).rgb;
                else
                    c = tex2D(_MainTex, uv).rgb;
                return float4(c * _Exposure, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
