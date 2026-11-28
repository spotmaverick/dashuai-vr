using UnityEngine;
using UnityEngine.Rendering;

namespace Pano
{
    /// <summary>
    /// 手柄射线指针：从头部出发、朝手柄指的方向走的一束光 + 一个光标点。
    ///
    /// 【为什么射线起点不在手柄上】
    /// G2 是 3DoF，手柄只报姿态，位置恒在玩家脚下（0,0,0）。真从脚下发一束光，
    /// 稍微低头瞄准，光就从画面下沿跑出去了，看着像坏了。
    /// 换成「头为原点、手柄为方向」，指向和视线之间的偏差就是手柄相对头部的转角，
    /// 这是 3DoF 一体机上唯一稳定的做法（也是 PICO 自家浏览器光标的方式）。
    ///
    /// 【为什么不用 GraphicRaycaster + EventSystem】
    /// 那套要 EventSystem 单例、要 Canvas 的 worldCamera、要正确的事件模块，
    /// 在任何一环没配对上时**静默不工作**——头显上没有 Console，只能靠猜。
    /// 这里就是一条射线对一个平面做解析求交，命中与否当场能画在屏幕上。
    /// </summary>
    public class Pointer : MonoBehaviour
    {
        // 尺寸按「视角」定，不是按绝对值：物理半径必须随画布距离线性放大，
        // 否则画布一退远，光标在眼里就缩水。
        //   2.3 m → 0.020
        //   3.5 m → 0.028
        //   4.5 m → 0.036
        //   5.5 m → 0.044   （0.020 × 5.5/2.3）
        // 保持的是「半径 / 距离」这个比值，也就是屏幕上的角直径恒定。
        const float DotRadius = 0.044f;
        const float BeamRadius = 0.0098f;

        /// <summary>
        /// 光束最长画到多少米。
        /// 原来 2.6 m 是按「画布在 2.3 m」定的；画布拉到 3.5 m 之后
        /// 2.6 m 的光束够不到画布 —— 光标会浮在半空、看着像没命中。
        /// 留到 6.5 m，任何画布深度都罩得住。
        /// </summary>
        const float BeamMax = 8.0f;

        /// <summary>
        /// 虚拟「持手柄的手」相对头部的偏移（米）。
        ///
        /// 【为什么要造一个假的手】
        /// G2 是 3DoF，手柄只报姿态不报位置（位置恒在原点）。之前射线从
        /// 两眼中间射出，看着像「从额头打光」，用户明确要求改成右手持遥控器。
        /// 20/34/10 这三个数对应一个自然下垂、略抬起的右前臂：
        /// 右 20 cm、下 34 cm、前 10 cm —— 正好在右胯到右胸之间，
        /// 举起来指着画布时不会挡到视线。
        /// </summary>
        public float HandRight = 0.20f;
        public float HandDown = 0.34f;
        public float HandForward = 0.10f;

        /// <summary>
        /// 眼线的参考落点距离（米）。没有 AimPlane 时用它做近似。
        /// </summary>
        public float AimDistance = 3.5f;

        /// <summary>
        /// 射线要汇聚到的那个平面（画廊画布的 RectTransform）。
        ///
        /// 【为什么不能只用 AimDistance 近似】
        /// 近似式是 dist = AimDistance / dot(dir, 相机前向)。这在**正视**时是对的，
        /// 但用户一转过头，相机前向就偏离了画布法线 —— 分母算错，交汇点跑到
        /// 画布后面去了。实测头转 40° 落点偏 93 mm、60° 偏 191 mm，
        /// 指卡片边缘就会指空。
        /// 直接拿画布的 Plane 做一次求交，任何姿态下都精确，
        /// 而且和 Gallery.HitTest 用的是同一个平面，显示位置和判定位置严丝合缝。
        /// </summary>
        public Transform AimPlane;

        Camera _cam;
        Transform _dot, _beam;
        Material _dotMat, _beamMat;
        Vector3 _target;
        bool _onTarget;
        bool _shown = true;

        /// <summary>
        /// 世界空间的射线：**从右手出发**，指向眼睛射线落在画布上的那个点。
        ///
        /// 【为什么方向要用「汇聚」而不是直接照抄】
        /// 直接把起点挪到右手、方向不变，等于整条射线平移了 20 cm 右 + 34 cm 下。
        /// 那样画布上所有落点会整体偏右下，原本指得准的地方就指不准了 ——
        /// 用户明确说「指向没问题」，这个不能改坏。
        ///
        /// 所以这么算：先在眼线上取一个「画布深度处」的点（aim），
        /// 再从手的位置指向 aim。一条过 aim 的直线，与画布的交点自然就是 aim ——
        /// **远处打哪还是哪，只有近处的光束从右手升起**。
        /// 这跟真实拿遥控器指东西的几何完全一致。
        /// </summary>
        public Ray Ray
        {
            get
            {
                if (_cam == null)
                    return new Ray(Vector3.up * 1.6f, XRInput.PointerDir);

                Transform ct = _cam.transform;
                Vector3 eye = ct.position;
                Vector3 dir = XRInput.PointerDir;

                // 虚拟的右手位置
                Vector3 hand = eye
                             + ct.right * HandRight
                             - ct.up * HandDown
                             + ct.forward * HandForward;

                // 交汇点：眼线打在画布平面上的那一点。
                Vector3 aim;
                if (AimPlane != null)
                {
                    // 精确解：和 Gallery.HitTest 用同一个平面，
                    // 显示的光标位置和实际判定位置不会有任何偏差。
                    var plane = new Plane(AimPlane.forward, AimPlane.position);
                    float enter;
                    if (plane.Raycast(new Ray(eye, dir), out enter) && enter > 0.01f)
                        aim = eye + dir * enter;
                    else
                        aim = eye + dir * AimDistance;   // 指向背后/平行，兜底
                }
                else
                {
                    // 没有平面可依时的近似：dist = AimDistance / cos(偏角)。
                    // 夹到 0.3 是兜底，指向接近 90° 侧向时不至于算出无穷远。
                    float fwd = Vector3.Dot(dir, ct.forward);
                    aim = eye + dir * (AimDistance / Mathf.Max(0.3f, fwd));
                }

                Vector3 fromHand = aim - hand;
                if (fromHand.sqrMagnitude < 1e-6f) fromHand = dir;
                return new Ray(hand, fromHand.normalized);
            }
        }

        public bool OnTarget { get { return _onTarget; } }

        public void Build(Camera cam)
        {
            _cam = cam;
            transform.SetParent(cam.transform.parent, false);

            _dotMat = MakeMat("PointerDot", new Color(1f, 0.86f, 0.56f, 0.95f));
            _beamMat = MakeMat("PointerBeam", new Color(0.86f, 0.72f, 0.46f, 0.42f));

            _dot = Primitive(PrimitiveType.Sphere, "PointerDot", _dotMat).transform;
            _dot.SetParent(transform, false);
            _dot.localScale = Vector3.one * (DotRadius * 2f);
            _beam = Primitive(PrimitiveType.Cylinder, "PointerBeam", _beamMat).transform;
            _beam.SetParent(transform, false);

            SetShown(false);
        }

        static Material MakeMat(string name, Color c)
        {
            // 复制一份 Ui.ShapeMaterial：直接改共享材质会把整套 UI 一起染色
            var baseMat = Ui.ShapeMaterial;
            if (baseMat == null) return null;
            var m = new Material(baseMat);
            m.name = name;
            m.SetColor("_Color", c);
            m.renderQueue = 3000;    // Transparent，画在球体之后
            return m;
        }

        static GameObject Primitive(PrimitiveType type, string name, Material mat)
        {
            GameObject go;

            // 不用 GameObject.CreatePrimitive：它会顺带加一个 Collider，
            // 而这个工程没打 Physics 模块，AddComponent(SphereCollider) 会直接报
            // "Can't add component because class 'SphereCollider' doesn't exist!"
            // —— 启动日志里那两条红字就是这么来的。手工搭一个 MeshFilter+MeshRenderer
            // 就干净了，形状还更可控（内置网格是单位尺寸，靠 localScale 放大）。
            Mesh mesh = (type == PrimitiveType.Sphere) ? BuiltinMesh("Sphere") : BuiltinMesh("Cylinder");
            if (mesh != null)
            {
                go = new GameObject(name);
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                go.AddComponent<MeshRenderer>();
            }
            else
            {
                // 内置资源改名了就退回 CreatePrimitive，形状对就行，Collider 多一个也不致命
                go = GameObject.CreatePrimitive(type);
                var c = go.GetComponent<Collider>();
                if (c != null) Destroy(c);
            }

            go.name = name;

            var mr = go.GetComponent<MeshRenderer>();
            if (mat != null) mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;

            // 【渲染层次 —— 这是「激光被画廊挡住」的根因】
            // 画廊是 WorldSpace Canvas，sortingOrder = 10（Ui.NewCanvas 的默认值）；
            // 覆盖层面板是 50。而普通 MeshRenderer 的 sortingOrder 默认是 0，
            // 于是整块画布都压在激光上面 —— 只有在卡片之间的缝隙里才看得见那束光，
            // 因为缝里没有 UI 四边形挡着。
            //
            // 注意：这里比的是 sortingOrder，不是「离相机远近」。透明队列里
            // Canvas 的 sortingOrder 优先级高于深度排序，所以激光再近也盖不过画布。
            // 抬到 20：压住画廊(10)，但仍然让位给覆盖层面板(50)，
            // 进度条和错误面板不会被激光戳穿。
            mr.sortingOrder = 20;
            return go;
        }

        /// <summary>
        /// 取 Unity 内置网格。Unity 2020 里这些资源的名字带不带 "New-" 前缀
        /// 各版本不一，所以按顺序试几个写法。
        /// </summary>
        static Mesh BuiltinMesh(string baseName)
        {
            string[] candidates = { baseName + ".fbx", "New-" + baseName + ".fbx", baseName };
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    var m = Resources.GetBuiltinResource<Mesh>(candidates[i]);
                    if (m != null) return m;
                }
                catch { }
            }
            return null;
        }

        public void SetShown(bool on)
        {
            _shown = on;
            if (_dot != null) _dot.gameObject.SetActive(on);
            if (_beam != null) _beam.gameObject.SetActive(on);
            if (!on) _onTarget = false;
        }

        /// <summary>命中目标时把光标移到落点上；没命中就落在射线上 2.2 m 处。</summary>
        public void SetTarget(Vector3 worldPoint, bool onTarget)
        {
            _target = worldPoint;
            _onTarget = onTarget;
        }

        void LateUpdate()
        {
            if (!_shown || _cam == null) return;

            Ray ray = Ray;
            Vector3 origin = ray.origin;
            Vector3 dir = ray.direction;

            float toTarget = _onTarget ? Vector3.Distance(origin, _target) : 0f;
            // 没命中（指着画布外的空白）时也要画到画布那个深度，
            // 太短会像「光束断了」，太长又会戳穿背景。0.9 倍深度刚好。
            float idleLen = Mathf.Clamp(AimDistance * 0.9f, 1.6f, BeamMax);
            float len = (_onTarget && toTarget > 0.05f) ? Mathf.Min(toTarget, BeamMax) : idleLen;
            Vector3 end = origin + dir * len;

            if (_dot != null)
            {
                _dot.position = end;
                _dot.localScale = Vector3.one * (DotRadius * (_onTarget ? 1.5f : 1f) * 2f);
            }

            if (_beam != null)
            {
                Vector3 from = origin + dir * 0.14f;
                Vector3 span = end - from;
                float l = span.magnitude;
                if (l < 0.02f) { _beam.gameObject.SetActive(false); return; }
                _beam.gameObject.SetActive(true);
                _beam.position = from + span * 0.5f;
                _beam.rotation = Quaternion.FromToRotation(Vector3.up, span / l);
                // 内置圆柱高 2、直径 1
                _beam.localScale = new Vector3(BeamRadius * 2f, l * 0.5f, BeamRadius * 2f);
            }
        }
    }
}
