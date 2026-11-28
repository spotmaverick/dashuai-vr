using UnityEngine;
using UnityEngine.UI;

namespace Pano
{
    /// <summary>
    /// 极简 uGUI 工具。全部用 World Space Canvas 手搭 —— 不用预制体、不用 Layout 组件，
    /// 因为这套 UI 要在一台没有 adb、没有 logcat 的头显上跑，出了问题只能在屏幕上找线索，
    /// 越少的隐式行为越好。
    ///
    /// 【必须自己带着色器】
    /// 这个工程里所有 Canvas / Image / Text 都是运行时 new 出来的，构建期没有任何资产
    /// 引用内置的 UI/Default、GUI/Text Shader，Unity 会把它们当垃圾剥掉。真机上
    /// CanvasRenderer 拿到"没有着色器的材质"，画出来就是 Unity 标志性的洋红方块 ——
    /// 上一版"菜单和 HUD 全是粉色方块"就是这么来的。
    ///
    /// 所以三支 UI 着色器全部自带，放在 Assets/Resources/Shaders/ 下用 Resources.Load 取：
    /// 进了 Resources 就一定会打进包，构建期有没有人引用都不影响。
    ///
    /// 尺寸约定：Canvas 的 localScale = 0.001，所以 1 UI 像素 = 1 毫米。
    /// 字号 32 就是 3.2 cm 高，在 1.65 m 外大约是 1.1° 的视高，正合适。
    /// </summary>
    public static class Ui
    {
        public static readonly Color Ink      = new Color(0.043f, 0.055f, 0.039f, 1f);   // #0B0E0A
        public static readonly Color Card     = new Color(0.079f, 0.098f, 0.071f, 0.96f); // #141A12
        public static readonly Color CardOn   = new Color(0.145f, 0.184f, 0.129f, 1f);
        public static readonly Color Brass    = new Color(0.788f, 0.663f, 0.416f, 1f);   // #C9A96A
        public static readonly Color Paper    = new Color(0.847f, 0.886f, 0.824f, 1f);   // #D8E2D2
        public static readonly Color Muted    = new Color(0.498f, 0.541f, 0.486f, 1f);   // #7F8A7C
        public static readonly Color Danger   = new Color(0.878f, 0.494f, 0.408f, 1f);

        static Font _font;
        static Shader _shapeShader, _texShader, _textShader;
        static Material _shapeMat, _texMat, _textMat;
        static bool _probed;

        /// <summary>子集化的黑体（GB2312 + 箭头符号）。Unity 内置 Arial 没有汉字字形。</summary>
        public static Font Font
        {
            get
            {
                if (_font == null)
                {
                    Probe();   // Font 会被 Label 先于 Paint 调用，这里必须先保证着色器已探测
                    _font = Resources.Load<Font>("Fonts/PanoCJK");
                    if (_font != null && _font.material != null && _textShader != null)
                    {
                        // 顺手把字体自带材质的着色器也换掉：动态字体图集本身没问题，
                        // 有问题的是 GUI/Text Shader 被打包剥掉。换掉之后，
                        // 万一别处用 TextMesh / 默认材质画字，也不会变洋红。
                        _font.material.shader = _textShader;
                    }
                    if (_font == null)
                    {
                        try { _font = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { }
                    }
                }
                return _font;
            }
        }

        /// <summary>字体是否真的加载到了（不是 Arial 兜底）。</summary>
        public static bool FontLoaded { get { var f = Font; return f != null && f.name != "Arial"; } }

        /// <summary>动态字体的图集纹理有没有生成。中文整片空白时，先看这里。</summary>
        public static bool FontAtlas
        {
            get
            {
                var f = Font;
                return f != null && f.material != null && f.material.mainTexture != null;
            }
        }

        public static Material ShapeMaterial { get { Probe(); return _shapeMat; } }
        public static Material TexMaterial   { get { Probe(); return _texMat; } }
        public static Material TextMaterial  { get { Probe(); return _textMat; } }

        /// <summary>一行字的状态，直接贴到画廊底部的诊断行上。</summary>
        public static string ShaderStatus
        {
            get
            {
                Probe();
                bool s = Usable(_shapeMat), t = Usable(_texMat), x = Usable(_textMat);
                if (s && t && x) return "UI:ok";

                var miss = new System.Text.StringBuilder("UI!");
                if (!s) miss.Append(" Shape");
                if (!t) miss.Append(" Tex");
                if (!x) miss.Append(" Text");
                return miss.ToString();
            }
        }

        /// <summary>
        /// 材质可用 = 着色器资产在，且目标图形 API 编译出了可用程序。
        /// 只看 null 是不够的：着色器被打进包、但当前 API 没编出变体时，
        /// 画出来同样是洋红，所以必须查 isSupported。
        /// </summary>
        static bool Usable(Material m)
        {
            return m != null && m.shader != null && m.shader.isSupported;
        }

        /// <summary>
        /// 只在第一次取材质时探测。用 Resources.Load 而不是 Shader.Find：
        /// Resources 里的东西一定会打进包，Shader.Find 在真机上经常返回 null。
        /// </summary>
        static void Probe()
        {
            if (_probed) return;
            _probed = true;

            _shapeShader = Load("Shaders/PanoUiShape", "Pano/UiShape");
            _texShader   = Load("Shaders/PanoUiTex",   "Pano/UiTex");
            _textShader  = Load("Shaders/PanoUiText",  "Pano/UiText");

            _shapeMat = Make(_shapeShader, "UiShape");
            _texMat   = Make(_texShader,   "UiTex");
            _textMat  = Make(_textShader,  "UiText");

            // 故意把探测结果打到 log：万一哪天又变洋红，先看这三行
            Debug.Log("[Pano] " + ShaderStatus
                      + " shape=" + Name(_shapeShader) + " tex=" + Name(_texShader) + " text=" + Name(_textShader));
        }

        static string Name(Shader s) { return s == null ? "null" : s.name; }

        static Shader Load(string resourcePath, string fallbackName)
        {
            var s = Resources.Load<Shader>(resourcePath);
            if (s == null) s = Shader.Find(fallbackName);
            return s;
        }

        static Material Make(Shader shader, string tag)
        {
            if (shader == null) return null;
            var m = new Material(shader);
            m.name = "Pano" + tag;
            m.hideFlags = HideFlags.DontSave;
            // 着色器在目标机上编译失败时，会退化成 Unity 的 error shader（洋红）。
            // 这种情况宁可让诊断行报出来，也不要静默地整屏粉色。
            if (!shader.isSupported)
                Debug.LogError("[Pano] 着色器不被当前图形 API 支持：" + shader.name);
            return m;
        }

        public static Canvas NewCanvas(string name, Transform parent, Vector2 sizePx, Vector3 localPos, Camera cam)
        {
            Probe();

            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);

            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = cam;
            canvas.sortingOrder = 10;

            var rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = sizePx;
            rt.localScale = Vector3.one * 0.001f;
            rt.localPosition = localPos;
            rt.localRotation = Quaternion.identity;

            var scaler = go.AddComponent<CanvasScaler>();
            // 2x 而不是 4x：动态字体的字形图集是有限的（最大 4096），
            // 60 多个场景名去掉重后仍有近 400 个汉字，4x 光栅化会把图集撑爆，
            // 表现是「部分字莫名其妙变成空白」，而且没有任何报错。
            scaler.dynamicPixelsPerUnit = 2f;
            return canvas;
        }

        public static RectTransform NewRect(string name, Transform parent, float x, float y, float w, float h)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);
            return rt;
        }

        /// <summary>给任意 Graphic 挂上对应的自有着色器材质（Overlay 里有手工 AddComponent 的 Image）。</summary>
        public static T Paint<T>(T g) where T : Graphic
        {
            Probe();
            if (g == null) return g;
            var mat = (g is Text) ? _textMat : (g is RawImage ? _texMat : _shapeMat);
            if (mat != null) g.material = mat;
            g.raycastTarget = false;
            return g;
        }

        public static Image Panel(Transform parent, string name, float x, float y, float w, float h, Color color)
        {
            var rt = NewRect(name, parent, x, y, w, h);
            var img = rt.gameObject.AddComponent<Image>();
            img.color = color;
            return Paint(img);
        }

        public static RawImage Raw(Transform parent, string name, float x, float y, float w, float h, Color color)
        {
            var rt = NewRect(name, parent, x, y, w, h);
            var img = rt.gameObject.AddComponent<RawImage>();
            img.color = color;
            img.enabled = true;
            return Paint(img);
        }

        public static Text Label(Transform parent, string name, float x, float y, float w, float h,
                                 string text, int size, Color color, TextAnchor anchor = TextAnchor.MiddleCenter)
        {
            var rt = NewRect(name, parent, x, y, w, h);
            var t = rt.gameObject.AddComponent<Text>();
            t.font = Font;
            t.fontSize = size;
            t.color = color;
            t.text = text;
            t.alignment = anchor;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.supportRichText = false;
            return Paint(t);
        }

        /// <summary>深底 + 左侧黄铜竖条的条幅，和下载页的观感一致。</summary>
        public static Image Bar(Transform parent, string name, float x, float y, float w, float h, Color line)
        {
            var bg = Panel(parent, name, x, y, w, h, Card);
            Panel(bg.transform, "Accent", -w * 0.5f + 3f, 0f, 6f, h, line);
            return bg;
        }

        public static void SetAlpha(Graphic g, float a)
        {
            if (g == null) return;
            var c = g.color;
            c.a = a;
            g.color = c;
        }

        // ------------------------------------------------------------ 射线命中（手柄点选用）

        /// <summary>
        /// 把一条世界射线打到世界空间画布所在的平面上。
        /// 画布是轴的、无旋转的，所以一块平面就够，不需要 GraphicRaycaster / EventSystem —
        /// 那套东西要相机、要 Canvas 排序、要 EventSystem 单例，出问题在头显上根本查不出来。
        /// </summary>
        public static bool RayToPlane(RectTransform root, Ray ray, out Vector3 world, out float dist)
        {
            world = Vector3.zero;
            dist = 0f;
            if (root == null) return false;

            var plane = new Plane(root.forward, root.position);
            float enter;
            if (!plane.Raycast(ray, out enter)) return false;
            if (enter <= 0f) return false;

            world = ray.GetPoint(enter);
            dist = enter;
            return true;
        }

        /// <summary>
        /// 世界点是否落在某个 RectTransform 的矩形里。
        /// 用 InverseTransformPoint 而不是自己减 anchoredPosition：卡片有 1.045 的选中缩放，
        /// 按钮还嵌在条幅里，手算层级必错。
        /// </summary>
        public static bool Contains(RectTransform target, Vector3 worldPoint)
        {
            if (target == null || !target.gameObject.activeInHierarchy) return false;
            Vector3 local = target.InverseTransformPoint(worldPoint);
            if (Mathf.Abs(local.z) > 0.05f) return false;
            return target.rect.Contains(new Vector2(local.x, local.y));
        }

        public static string Ellipsis(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= max) return s;
            return s.Substring(0, max - 1) + "…";
        }
    }
}
