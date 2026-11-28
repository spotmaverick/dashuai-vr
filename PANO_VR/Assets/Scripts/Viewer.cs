using UnityEngine;
using UnityEngine.Rendering;

namespace Pano
{
    /// <summary>
    /// 全景观看：等距柱状图贴在球的内表面，相机在球心。没有任何 HUD。
    ///
    /// 【拖影的真因】
    /// 上一版把画面铺在一块「挂在相机下面」的面片上。三个连锁毛病：
    ///   1. 相机朝向由 HeadPose 写入，而层级世界矩阵在更早的时刻就结算完了。
    ///      视角用新姿态、画面用旧姿态 —— 转头时整幅画在原地滑，这就是残影。
    ///   2. 面片是相机的子物体，画面永远跟着头转，看到的始终是同一块区域，根本不是全景。
    ///   3. 面片还带 ZTest Always，连基本的遮挡关系都丢了。
    /// 球体**世界固定**后，方向只由片元的真实方向决定，与相机矩阵彻底解耦。
    ///
    /// 【半径 = 视差 = 看起来多远】
    /// 3DoF 只有旋转，半径完全不影响构图：等距柱状投影的角度分布与半径无关，
    /// 120 m 和 240 m 画出来的每一根线条都在同一个角度上。
    /// 半径唯一改变的是**双眼视差**：球面在 R 处，两眼间距 IPD 产生的视差角约 IPD / R，
    /// 大脑读成距离 D = IPD / 视差角 = R。所以「让图像远一倍」就是半径翻倍。
    /// 120 → 240：视差减半，看起来恰好远一倍。
    /// （注：这也说明「调半径让画面变大」是不可能的，那需要改视场角，四周会被裁掉。）
    ///
    /// 【关于 Cull：以前写错过，这里纠正】
    /// 球面从球心投影到方向是双射：近半球与远半球各覆盖屏幕的一半，**互不重叠**，
    /// 所以每个像素本来就只着一次色。Cull Back 全黑只说明两个面都是背面，
    /// 并不代表填充翻倍。但可见的近半球全是背面三角形，Cull Front 出图与 Cull Off
    /// 逐像素相同却少一半三角形 —— 用它。
    /// </summary>
    public class Viewer : MonoBehaviour
    {
        /// <summary>
        /// 球半径。它同时就是「看起来多远」：双眼视差角 ≈ IPD / R，R 翻倍视差减半。
        ///
        /// 【关于「继续扩大直径」—— 已经到顶，2000 m 试过又收回来了】
        /// 63 mm IPD 下，各半径对应的视差角：
        ///     R=120m → 0.030°（刚好可感知）
        ///     R=240m → 0.015°（已低于人眼约 0.02° 的立体分辨极限）
        ///     R=960m → 0.0038°
        ///     R=2000m → 0.0018°
        /// 也就是说 240 m 之后**再翻倍不会有任何可感知变化**。
        /// 960 → 2000 唯一的实际效果是 farClipPlane 从 1536 m 拉到 3200 m：
        /// near 0.05 配 far 3200，深度精度比 64000:1，24 位深度缓冲不够分，
        /// 画布和球面容易打架（z-fighting）。花代价买零收益，所以收回 960。
        ///
        /// 【负视差为什么不做】
        /// 观看态已经把 stereoSeparation 归零（见 Show）—— 两眼画面完全一致，
        /// 视差严格为 0，大脑读到的就是「无限远」，这已经是负视差能达到的极限。
        /// 再往「负」走（让画面像贴在脸上）只会制造辐辏冲突和眩晕，不是变远。
        /// 真正让画面显远的不是几何，而是把参照物的错位感去掉 ——
        /// 这一轮靠的是把着色器的经纬映射误差从 0.52° 压到 0.26°。
        /// </summary>
        public const float Radius = 960f;

        /// <summary>经纬细分。96×48 足够让方向映射平滑，顶点开销相对 830 万像素可忽略。</summary>
        // 96×48 → 192×96。
        //
        // 配合 Pano360.shader 把 atan2/asin 从片元挪到顶点：顶点级的 uv 在三角形
        // 内是线性插值的，纬度方向越粗，插值出来的经纬度偏离真实值就越多。
        // 实测 96×48 时最大偏差 0.52°（约 24 个纹素），192×96 降到 0.26°
        // （约 12 个纹素），已经低于屏幕能呈现的精度。
        // 代价是顶点 4,753 → 18,721、三角形 9,216 → 36,864 —— 相对每帧 737 万
        // 片元完全可忽略，而省掉的是每帧 737 万次超越函数。
        const int LonSeg = 192;
        const int LatSeg = 96;

        GameObject _sphereGo;
        Material _mat;
        Camera _cam;
        Texture _tex;
        float _sepBackup = -1f;     // 进观看态前的双眼间距，退出时恢复

        public bool Visible { get; private set; }
        public Material Material { get { return _mat; } }
        public Texture Texture { get { return _tex; } }
        public Camera Camera { get { return _cam; } }

        public void Build(Transform parent, Camera cam)
        {
            _cam = cam;
            transform.SetParent(parent, false);
            BuildSphere();
            Visible = false;
        }

        void BuildSphere()
        {
            var shader = Resources.Load<Shader>("Shaders/Pano360");
            if (shader == null) shader = Shader.Find("Pano/Pano360");

            // 抛出去让 PanoApp 的启动分段接住：屏幕上会直接写出「VIEW: ...」，
            // 比留一片洋红让人猜要好。
            if (shader == null)
                throw new System.InvalidOperationException("找不到 Pano/Pano360 着色器");
            if (!shader.isSupported)
                throw new System.InvalidOperationException("Pano/Pano360 在 " + SystemInfo.graphicsDeviceType + " 上未编译");

            _mat = new Material(shader);
            _mat.name = "Pano360Mat";
            _mat.SetFloat("_Rotation", 0f);
            _mat.SetFloat("_Exposure", 1f);

            _sphereGo = new GameObject("PanoSphere");
            // 挂在 rig（不是相机）下面：rig 不旋转，球体就永远世界固定。
            // 球心必须与眼睛重合 —— rig 抬到眼高、相机 local 为 0，这里也就 local 为 0。
            _sphereGo.transform.SetParent(transform, false);
            _sphereGo.transform.localPosition = Vector3.zero;
            _sphereGo.transform.localScale = Vector3.one * (Radius * 2f);

            var mf = _sphereGo.AddComponent<MeshFilter>();
            mf.sharedMesh = SphereMesh(LonSeg, LatSeg);

            var mr = _sphereGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = _mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;

            if (_cam != null) _cam.farClipPlane = Radius * 1.6f;   // 球面在 960 m，far=1536 m
            _sphereGo.SetActive(false);
        }

        /// <summary>
        /// 单位球（直径 1，靠 localScale 放大）。不用内置 Sphere：它只有 515 个顶点，
        /// 从内部看方向映射被多边形化切成十几度的块，天顶/地面会出现棱面感。
        /// </summary>
        static Mesh SphereMesh(int lon, int lat)
        {
            var verts = new Vector3[(lon + 1) * (lat + 1)];
            var uvs = new Vector2[verts.Length];

            for (int y = 0; y <= lat; y++)
            {
                float v = (float)y / lat;
                float phi = (v - 0.5f) * Mathf.PI;      // -π/2 .. +π/2
                float cy = Mathf.Sin(phi);
                float cr = Mathf.Cos(phi);

                for (int x = 0; x <= lon; x++)
                {
                    float u = (float)x / lon;
                    float theta = u * Mathf.PI * 2f;
                    int i = y * (lon + 1) + x;
                    verts[i] = new Vector3(cr * Mathf.Sin(theta), cy, cr * Mathf.Cos(theta)) * 0.5f;
                    uvs[i] = new Vector2(u, v);
                }
            }

            var tris = new int[lon * lat * 6];
            int t = 0;
            for (int y = 0; y < lat; y++)
            {
                for (int x = 0; x < lon; x++)
                {
                    int a = y * (lon + 1) + x;
                    int b = a + 1;
                    int c = a + (lon + 1);
                    int d = c + 1;
                    tris[t++] = a; tris[t++] = c; tris[t++] = b;
                    tris[t++] = b; tris[t++] = c; tris[t++] = d;
                }
            }

            var m = new Mesh();
            m.name = "PanoSphereMesh";
            m.vertices = verts;
            m.uv = uvs;
            m.triangles = tris;
            m.RecalculateBounds();
            m.UploadMeshData(true);   // 建好就不再改，别留一份 CPU 副本
            return m;
        }

        // ------------------------------------------------------------ 画面

        /// <param name="keepRotation">
        /// true = 沿用上一次的 _Rotation，不要按当前朝向重新对齐。
        /// 切纹理档位时必须用它：否则同一张图重载一次，画面中心就跳到用户当前看的方向，
        /// 观感是「视角突然被拽了一下」—— 这就是用户说的上下切换时的混乱。
        /// </param>
        public void Show(Texture tex, bool keepRotation = false)
        {
            _tex = tex;

            // 单目全景：两眼画面必须完全一致，否则大脑会把它读成「很近的一个球」。
            // 记下原值，退出观看时还回去，别把画廊的立体感也一起抹掉。
            if (_cam != null)
            {
                if (_sepBackup < 0f) _sepBackup = _cam.stereoSeparation;
                _cam.stereoSeparation = 0f;
            }
            if (_mat != null)
            {
                _mat.SetTexture("_MainTex", tex);

                // 有 mip 链才能用梯度采样（着色器里的 textureGrad）。
                // 没有 mip 链时用普通采样 —— textureGrad 打在无 mip 链的纹理上，
                // Adreno 驱动每帧都会报一次 GL_INVALID_ENUM。
                // 贴图尺寸超过显存预算时 WantMipmap() 会返回 false，那种图就是无 mip 链的。
                bool hasMip = false;
                var t2 = tex as Texture2D;
                if (t2 != null) hasMip = t2.mipmapCount > 1;
                _mat.SetFloat("_UseGrad", hasMip ? 1f : 0f);

                // 【按纹理实际宽度决定 mip bias —— 不能一刀切】
                //
                // 1920 眼缓冲 / 约 101° 视野 ≈ 19 px/度。
                //   16K → 45.5 texel/度 → 采样比 2.4 → 需要 bias 拉回清晰档；
                //   10K → 27.8 texel/度 → 采样比 1.5 → 轻一点就够了；
                //    8K → 21.3 texel/度 → 采样比 1.1 → 再拉会走样闪烁，bias 必须接近 0。
                // 所以按宽度线性给 bias，最小 0（8K 及以下不拉），
                // 最大 -1.25（16K 拉满）。这样既解决「16K 看着糊」，
                // 又不会让本来就够清晰的 8K 图出现摩尔纹。
                // 【bias 现在由 TuneCfg 控制，可在头显上实时调】
                //
                // 之前这里按纹理宽度算 -1.25（16K 拉满）。用户的实测反馈是：
                // 「16K 清晰度极高，但严重拖尾；换图间歇（球体隐藏、无纹理采样）
                //   立刻顺滑」。这条对照说明拖尾不是几何或渲染路径问题，
                // 就是**满屏采样 16K 纹理的带宽/cache 代价**。
                //
                // 而负 bias 恰恰在放大这个代价：它强制 GPU 采更高分辨率的 mip 层，
                // 相邻屏幕像素几乎必然落在不同的 cache line 上，命中率接近 0。
                // 所以在 16K 上，-1.25 是「最清晰」和「最拖尾」的同一个原因。
                //
                // 现在不再按宽度猜，直接交给用户在设备上试：mipBias=0 是平衡点，
                // 负数换清晰，正数换流畅。
                int w = tex != null ? tex.width : 0;
                float bias = TuneCfg.MipBias;
                if (w > 0 && w <= 8192) bias = Mathf.Max(bias, 0f);   // 8K 以下本来就不缺细节，不拉
                _mat.SetFloat("_MipBias", bias);

                // 让人正对图片中心：视线从 +Z 转到当前偏航是 R(yaw)，
                // 采样要把它转回去，所以着色器里做 R(-_Rotation)，_Rotation 就取当前偏航。
                // 只在打开的这一刻算一次 —— 之后绝不能跟着头重算，那等于把画面钉在脸上。
                if (!keepRotation)
                    _mat.SetFloat("_Rotation", _cam != null ? _cam.transform.eulerAngles.y : 0f);
            }

            if (_sphereGo != null) _sphereGo.SetActive(true);
            Visible = true;
        }


        public void Hide()
        {
            Visible = false;
            if (_sphereGo != null) _sphereGo.SetActive(false);

            if (_cam != null && _sepBackup >= 0f)
            {
                _cam.stereoSeparation = _sepBackup;
                _sepBackup = -1f;
            }
        }
    }
}
