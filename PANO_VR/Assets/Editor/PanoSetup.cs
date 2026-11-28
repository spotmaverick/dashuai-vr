using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace Pano.EditorTools
{
    /// <summary>
    /// PICO G2 4K Plus 这条线的工程配置与打包，全部代码化、幂等。
    ///
    /// 用法（命令行）：
    ///   Unity -batchmode -quit -nographics -projectPath PANO_VR \
    ///         -executeMethod Pano.EditorTools.PanoSetup.BuildAll -logFile /tmp/pano.log
    ///
    /// 设备事实（来自 PICO-G2-DEV-ENV 手册，全部实测）：
    ///   Android 8.1 / API 27、3DoF、遥控器只有触摸板+扳机+菜单键、USB 不枚举（无 adb/logcat）。
    /// </summary>
    public static class PanoSetup
    {
        public const int MinSdk = 26;       // 设备是 27，留一档余量
        public const int TargetSdk = 29;    // Legacy SDK 的硬性下限
        public const int VersionCode = 68;
        public const string AppId = "com.wangguan.pano";
        public const string ScenePath = "Assets/Scenes/Main.unity";
        public const string OutputApk = "Build/DashuaiVR.apk";

        /// <summary>
        /// 每眼渲染缓冲的尺寸。
        ///
        /// 【每眼 1920×1920 —— 用户 2026-11-23 明确指定，不要再改】
        /// 比例 1.0（正方形）。这是用户确认过的目标值，中间我按官方标称的
        /// 3840×2160 试过 1920×2160，用户再次强调就是 1920×1920，以此为准。
        ///
        /// 像素量 3.69 M/眼，是 1440×1600 的 1.60 倍。
        /// 比例 1.0 与 0.9 那版不同，若出现左右被挤出屏幕（穿屏），
        /// 说明要回到 0.9，改成 1728×1920。
        ///
        /// 【靠 FFR 把填充率找回来】1920×2160 硬扛必然掉帧，所以同时开注视点渲染
        /// （Med 档）：中心全分辨率、周边逐级降采样。周边视觉本来不分辨细节，
        /// 视觉近乎无损，填充率能省 25~35%。见 PanoApp.ApplyEyeResolution。
        ///
        /// 【为什么用 useDefaultRenderTexture=0】
        /// 那个开关为 1 时 eyeRenderTextureResolution 整行不生效，实际取设备默认。
        /// 必须显式关掉，才能把分辨率钉死。
        /// </summary>
        public const int EyeWidth = 1920;
        public const int EyeHeight = 1920;

        [MenuItem("大帅VR/① 配置工程", false, 1)]
        public static void ApplyFromMenu() { Apply(); }

        [MenuItem("大帅VR/② 重建场景", false, 2)]
        public static void SceneFromMenu() { BuildScene(); }

        [MenuItem("大帅VR/③ 一键打包 APK", false, 3)]
        public static void BuildFromMenu() { BuildAll(); }

        public static void BuildAll()
        {
            try
            {
                Apply();
                BuildScene();

                Directory.CreateDirectory("Build");
                var report = BuildPipeline.BuildPlayer(
                    new[] { ScenePath }, OutputApk, BuildTarget.Android, BuildOptions.None);

                var s = report.summary;
                Debug.Log(string.Format("[PANO] result={0} size={1:F1} MB time={2:F0}s errors={3} warnings={4}",
                    s.result, s.totalSize / 1048576f, s.totalTime.TotalSeconds, s.totalErrors, s.totalWarnings));

                if (s.result != BuildResult.Succeeded || !File.Exists(OutputApk))
                {
                    Debug.LogError("[PANO] 构建失败");
                    EditorApplication.Exit(1);
                    return;
                }

                Debug.Log("[PANO] OK -> " + Path.GetFullPath(OutputApk));
                PublishToWeb();
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                // 批处理模式下未捕获异常不会让进程返回非零，必须自己兜住
                Debug.LogError("[PANO] 构建抛异常：" + e);
                EditorApplication.Exit(1);
            }
        }

        /// <summary>
        /// 把构建产物同步一份到本地静态服务目录，供头显通过浏览器直接安装。
        ///
        /// 【为什么发布到这里 —— 这是用户定的规矩，别再另起站点】
        /// `server.py` 的 ROOT 是 `<工作区>/app`（不是工作区根！），监听 8000。
        /// 所以对外地址是 `http://<电脑IP>:8000/apk/DashuaiVR.apk`，
        /// 对应磁盘上的 `<工作区>/app/apk/DashuaiVR.apk`。
        ///
        /// 【为什么需要这条路】
        /// 头显的 USB 调试开关一旦被重置，电脑的 USB 层就完全枚举不到设备
        /// （vendor 0x2d40 都不出现），adb 两个版本都连不上。
        /// 这时用户戴上头显、用浏览器下 APK 点安装是最快的兜底，不需要线。
        ///
        /// 发布两份：固定名 `DashuaiVR.apk` 给下载页用，带版本号的留档方便回滚。
        /// </summary>
        static void PublishToWeb()
        {
            try
            {
                // Application.dataPath = <工作区>/PANO_VR/Assets
                string proj = Directory.GetParent(Application.dataPath).FullName;   // PANO_VR
                string ws = Directory.GetParent(proj).FullName;                     // 工作区
                string dir = Path.Combine(ws, "app", "apk");

                if (!Directory.Exists(dir))
                {
                    Debug.LogWarning("[PANO] 发布目录不存在，跳过：" + dir);
                    return;
                }

                string src = Path.GetFullPath(OutputApk);
                File.Copy(src, Path.Combine(dir, "DashuaiVR.apk"), true);
                File.Copy(src, Path.Combine(dir,
                    "DashuaiVR-" + PlayerSettings.bundleVersion + "-v" + VersionCode + ".apk"), true);

                Debug.Log("[PANO] 已发布 -> http://<本机IP>:8000/apk/DashuaiVR.apk  (" + dir + ")");
            }
            catch (Exception e)
            {
                // 发布失败不能影响构建结果的判定
                Debug.LogWarning("[PANO] 发布到 app/apk 失败：" + e.Message);
            }
        }

        public static void Apply()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);

            PlayerSettings.companyName = "王冠";
            PlayerSettings.productName = "大帅VR";
            PlayerSettings.bundleVersion = "1.67";
            PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, AppId);
            PlayerSettings.Android.bundleVersionCode = VersionCode;

            // 全景只需要「原样显示」，用 Gamma 省掉一次 sRGB 往返，Adreno 上更划算
            PlayerSettings.colorSpace = ColorSpace.Gamma;

            PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
            PlayerSettings.statusBarHidden = true;
            try { PlayerSettings.SplashScreen.show = false; } catch { }

            PlayerSettings.Android.minSdkVersion = (AndroidSdkVersions)MinSdk;
            PlayerSettings.Android.targetSdkVersion = (AndroidSdkVersions)TargetSdk;

            // 设备用户态是 64 位；同一支 SDK 上的其他应用也都是纯 arm64 装成功的
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.SetApiCompatibilityLevel(BuildTargetGroup.Android, ApiCompatibilityLevel.NET_Standard_2_0);

            // 要从局域网 HTTP 取图，这条必须开；否则 APK 里没有 INTERNET 权限
            PlayerSettings.Android.forceInternetPermission = true;
            PlayerSettings.Android.forceSDCardPermission = false;
            PlayerSettings.Android.preferredInstallLocation = AndroidPreferredInstallLocation.Auto;

            // G2 的驱动对 Vulkan 支持不完整，只留 GLES3
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.OpenGLES3 });

            // Multithreaded Rendering 在 G2 上保持关闭。
            //
            // 【为什么不因为「官方说支持」就打开】
            // PXR 文档里 MT Rendering 确实列为支持项，但在这台机器上开着的实测结果是
            // PICO SDK 的 UnityPlugin.cpp 每秒报 40+ 次 GL_INVALID_ENUM
            // （logcat 里 E/Unity: OPENGL NATIVE PLUG-IN ERROR）。
            // 每一次 glGetError 都会强制 GPU 把管线里的命令跑完 —— 等于每帧把渲染打断
            // 四十多次，转头时那一下顿挫就是这么来的。实测优先于文档。
            //
            // 【而且它对性能没有意义】
            // MT Rendering 省的是 CPU 侧渲染线程的时间。实测这台机器 CPU 占用 0.0%、
            // 内存 294 MB，瓶颈 100% 在 GPU 填充率上 —— CPU 再快也没用。
            // 真正的杠杆是把眼缓冲从 2048² 降到面板真实的 1440×1600（见 ApplyPxrSettings）。
            PlayerSettings.SetMobileMTRendering(BuildTargetGroup.Android, false);
            PlayerSettings.MTRendering = false;
            PlayerSettings.gpuSkinning = false;

            // 优化帧调度会按显示刷新率重排帧时序，在 75 Hz 的 G2 上会和
            // TimeWarp 的重投影打架。VR 应用一律关掉。
            PlayerSettings.Android.optimizedFramePacing = false;

            // 【立体路径必须和 PXR 的 stereoRenderingModeAndroid 一致 —— 这是上一版漏掉的另一半】
            //
            // PXR 的 stereoRenderingModeAndroid 只是通过 UPxr_SetUserDefinedSettings 把
            // 枚举值交给原生插件（PXR_Loader.Initialize），它**不管 Unity 自己怎么走路**。
            // Unity 侧还有独立的一档 PlayerSettings.stereoRenderingPath：
            //   0 = Multi Pass，1 = Single Pass Instanced（GLES3 上即 Multiview）
            // 只改 SDK 那个字段、Unity 仍是 0，实际还是逐眼两遍渲染 ——
            // 这就是 v1.54 那版「代码里写了 Multiview、真机没变化」的原因。
            //
            // 这里两处一起钉死，并且顺手把实际值打到日志里，避免再出现
            // 「改了没生效、只能靠猜」的情况。
            SetStereoPathInstanced();

            // 运行时用的着色器构建期看不到引用，Unity 会把它们裁掉 —— 打包后 Shader.Find 返回 null。
            // 四支自有着色器都在 Assets/Resources/Shaders/ 下（进 Resources 必然进包），
            // 这里再登记一次是双保险：Always Included 会为所有目标平台编译全部变体。
            EnsureShaders("Pano/Pano360", "Pano/CubeToEquirect", "Pano/UiShape", "Pano/UiTex", "Pano/UiText", "Unlit/Texture");

            // 内置的这几支坚决不加：
            //   · Standard —— 49152 个变体，构建从 90 秒变 25 分钟
            //   · UI/Default、GUI/Text Shader、Sprites/Default —— 加进 Always Included 后
            //     构建会在写 Temp/StagingArea/Data/Resources/unity_builtin_extra 时失败。
            // 我们已经不用它们了（UI 全部走自有着色器），所以这里顺手清掉旧版本加进去的残留。
            RemoveShader("Standard");
            RemoveShader("UI/Default");
            RemoveShader("GUI/Text Shader");
            RemoveShader("Sprites/Default");

            ApplyPxrSettings();

            AssetDatabase.SaveAssets();
            Debug.Log("[PANO] 配置完成：id=" + AppId + " v" + VersionCode
                      + " minSdk=" + MinSdk + " targetSdk=" + TargetSdk
                      + " arch=" + PlayerSettings.Android.targetArchitectures
                      + " backend=" + PlayerSettings.GetScriptingBackend(BuildTargetGroup.Android)
                      + " gfx=" + JoinApis());
        }

        /// <summary>
        /// 把 Unity 侧的立体渲染路径设成 Single Pass Instanced，与 PXR 的 Multiview 配对。
        ///
        /// 【为什么必须两处都改 —— 这是 v1.54 的失败点】
        /// 完整的 Multiview 链条有两段，缺一段就退回逐眼两遍：
        ///   1. PXR_Settings.stereoRenderingModeAndroid = 1
        ///      → PXR_Loader.Initialize 里塞进 userDefinedSettings 交给原生插件；
        ///   2. PlayerSettings.stereoRenderingPath = SinglePassInstanced
        ///      → 决定 Unity 图形栈本身是画两遍还是把双眼塞进一张纹理数组。
        /// v1.54 只做了第 1 步，第 2 步留在默认的 MultiPass，所以真机行为没有任何变化。
        ///
        /// 【着色器是否已就绪】四支自有着色器的 UNITY_VERTEX_INPUT_INSTANCE_ID /
        /// UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO / UNITY_VERTEX_OUTPUT_STEREO /
        /// UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX 全部齐全（逐个 grep 确认过），
        /// 满足 Single Pass Instanced 的编译要求，不会出现「只有一只眼有内容」。
        /// </summary>
        static void SetStereoPathInstanced()
        {
            // 枚举在各 Unity 版本里叫法不同，用整型写入最稳（0=MultiPass, 1=Instanced）
            const int SinglePassInstanced = 1;
            try
            {
                var so = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
                var prop = so.FindProperty("m_StereoRenderingPath");
                if (prop == null)
                {
                    Debug.LogWarning("[PANO] 找不到 m_StereoRenderingPath，无法设置立体路径");
                }
                else if (prop.intValue != SinglePassInstanced)
                {
                    prop.intValue = SinglePassInstanced;
                    so.ApplyModifiedProperties();
                    AssetDatabase.SaveAssets();
                    Debug.Log("[PANO] Unity 立体路径 -> SinglePassInstanced(1)");
                }
                else
                {
                    Debug.Log("[PANO] Unity 立体路径已是 SinglePassInstanced");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PANO] 设置立体路径失败：" + e.Message);
            }
        }

        /// <summary>
        /// 立体渲染模式。**现在是 Multiview(1)，和 PICO 官方相册一致。**
        ///
        /// 【为什么从 MultiPass 改成 Multiview】
        /// 官方相册的合成缓冲是 3840×2160 **单层**、isVR=1 —— 这是双眼打包进一张
        /// 纹理数组的形态，也就是 Multiview。我们是 1920×1920 两层。
        ///
        /// 【但请注意：别把理由说错（这是上一版我犯的错）】
        /// 我上一版写的是「MultiPass 要把 537MB 纹理扫两遍，所以带宽翻倍」——
        /// **这个说法是错的**。MultiPass 与 Multiview 的片元总数完全相同
        /// （都是 3840×1920 个像素、同样的采样次数），纹理读取量也一样，
        /// 不存在 2 倍带宽。
        ///
        /// 两者真正的差别是：
        ///   · CPU 侧 draw call 减半（同一批提交带 instance id 一次走完）；
        ///   · 两个 pass 之间不再有纹理缓存的冷启动 / 状态切换；
        ///   · 眼缓冲从「两张 1920×1920」变成「一张 3840×1920 数组」，
        ///     合成器拿到的是原生双眼布局，少了它自己做拼接的那一步。
        /// 这些是真实收益，但量级远小于「带宽减半」。所以**不能指望换了 Multiview
        /// 就从 19.6ms 掉到 13.4ms** —— 真到不了，别把预期建立在错误算术上。
        ///
        /// 真正决定 16K 能否满帧的还是采样带宽（无 mip 双线性 4 texel/px），
        /// 那条已经由 NoMip=1 + filterMode=Bilinear + aniso=1 落实了。
        /// Multiview 是额外的正确性对齐 + 小幅收益。
        ///
        /// 【眼缓冲必须钉死成面板的真实尺寸】见上面 EyeWidth / EyeHeight 的注释。
        /// </summary>
        static void ApplyPxrSettings()
        {
            const string path = "Assets/XR/PXR_Settings.asset";
            var asset = AssetDatabase.LoadAssetAtPath<ScriptableObject>(path);
            if (asset == null) { Debug.LogWarning("[PANO] 找不到 " + path); return; }

            var so = new SerializedObject(asset);
            bool dirty = false;

            var prop = so.FindProperty("stereoRenderingModeAndroid");
            if (prop == null) { Debug.LogWarning("[PANO] PXR_Settings 里没有 stereoRenderingModeAndroid"); return; }

            // 【2026-11-25 改为 Multiview —— 对齐 PICO 官方相册的渲染形态】
            //
            // 官方相册的合成缓冲是 3840×2160 单层 isVR=1（Multiview 打包双眼），
            // 我们是 1920×1920 两层 MultiPass。对齐它是为了消除「形态不一致」这个变量，
            // 顺带拿到 draw call 减半、pass 间无缓存冷启动的收益。
            //
            // 【注意】这不是「带宽减半」。片元总数和采样次数两者完全相同，
            // 之前那条「扫两遍 → 2 倍带宽」的算术是错的，已在 ApplyPxrSettings 文档里订正。
            // 实测也证明了这点：v1.55 同时改了 Multiview 和 MaxTex(16384)，
            // 帧时间从 13.4ms 涨到 22.3ms —— 说明 Multiview 根本救不了 16K，
            // 决定帧率的仍是纹理尺寸。Multiview 保留只是因为它在 10440 上无害且形态更接近官方。
            //
            // 【为什么要连 Unity 那边一起改】见 SetStereoPathInstanced()：
            // PXR 这个字段只喂给原生插件，Unity 走哪条渲染路径由
            // PlayerSettings.stereoRenderingPath 决定。两处必须一致。
            const int Multiview = 1;
            if (prop.intValue != Multiview)
            {
                prop.intValue = Multiview;
                dirty = true;
                Debug.Log("[PANO] 立体模式 " + prop.intValue + " -> Multiview(1) · 照抄相册单遍渲染");
            }
            else
            {
                Debug.Log("[PANO] 立体模式已是 Multiview");
            }

            // useDefaultRenderTexture=1 时下面那行分辨率是不生效的，必须显式关掉
            var def = so.FindProperty("useDefaultRenderTexture");
            if (def != null && def.intValue != 0)
            {
                def.intValue = 0;
                dirty = true;
                Debug.Log("[PANO] 眼缓冲改为显式指定分辨率");
            }

            var res = so.FindProperty("eyeRenderTextureResolution");
            if (res != null)
            {
                var v = res.vector2Value;
                if (v.x != EyeWidth || v.y != EyeHeight)
                {
                    res.vector2Value = new Vector2(EyeWidth, EyeHeight);
                    dirty = true;
                    Debug.Log("[PANO] 眼缓冲 " + v.x + "x" + v.y + " -> " + EyeWidth + "x" + EyeHeight);
                }
            }

            if (dirty)
            {
                so.ApplyModifiedProperties();
                AssetDatabase.SaveAssets();
            }

            // 【构建前自检：把立体相关三个值全打出来】
            // 上一版的教训是「代码改了、包里没变」，而且没有任何一行日志能证明。
            // 现在三个值一起打，任何一条对不上都能立刻看见：
            //   stereo · Unity 侧走路     · 眼缓冲
            var soCheck = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
            var pathProp = soCheck.FindProperty("m_StereoRenderingPath");
            int unityPath = pathProp != null ? pathProp.intValue : -1;
            Debug.Log("[PANO] 立体自检 · pxr=" + prop.intValue
                      + " · unityStereoPath=" + unityPath + (unityPath == 1 ? "(Instanced)" : "(MultiPass)")
                      + " · eye=" + EyeWidth + "x" + EyeHeight
                      + " · noMip=" + TuneCfg.NoMip + " · maxTex=" + TuneCfg.MaxTex);
        }

        static string JoinApis()
        {
            var apis = PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
            var names = new string[apis.Length];
            for (int i = 0; i < apis.Length; i++) names[i] = apis[i].ToString();
            return string.Join(",", names);
        }

        static void EnsureShaders(params string[] names)
        {
            var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset");
            if (assets == null || assets.Length == 0) return;

            var so = new SerializedObject(assets[0]);
            var list = so.FindProperty("m_AlwaysIncludedShaders");
            if (list == null) return;

            var have = new HashSet<string>();
            for (int i = 0; i < list.arraySize; i++)
            {
                var sh = list.GetArrayElementAtIndex(i).objectReferenceValue as Shader;
                if (sh != null) have.Add(sh.name);
            }

            bool changed = false;
            foreach (var name in names)
            {
                if (have.Contains(name)) continue;
                var shader = Shader.Find(name);
                if (shader == null) { Debug.LogWarning("[PANO] 找不到着色器：" + name); continue; }

                list.InsertArrayElementAtIndex(list.arraySize);
                list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = shader;
                changed = true;
                Debug.Log("[PANO] 常驻着色器 + " + name);
            }
            if (changed) { so.ApplyModifiedProperties(); AssetDatabase.SaveAssets(); }
        }

        static void RemoveShader(string name)
        {
            var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset");
            if (assets == null || assets.Length == 0) return;

            var so = new SerializedObject(assets[0]);
            var list = so.FindProperty("m_AlwaysIncludedShaders");
            if (list == null) return;

            for (int i = list.arraySize - 1; i >= 0; i--)
            {
                var sh = list.GetArrayElementAtIndex(i).objectReferenceValue as Shader;
                if (sh == null || sh.name != name) continue;
                list.DeleteArrayElementAtIndex(i);
                so.ApplyModifiedProperties();
                AssetDatabase.SaveAssets();
                return;
            }
        }

        /// <summary>
        /// 场景里只有一个挂了 PanoApp 的空物体：相机、画布、天空盒全部运行时建。
        /// 这样换机型/换 UI 都不用动场景文件，也就没有「场景里少挂了一个引用」这类坑。
        /// </summary>
        public static void BuildScene()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var go = new GameObject("PanoApp");
            go.AddComponent<PanoApp>();

            RenderSettings.skybox = null;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.35f, 0.37f, 0.34f);

            Directory.CreateDirectory("Assets/Scenes");
            if (!EditorSceneManager.SaveScene(scene, ScenePath))
                throw new Exception("保存场景失败：" + ScenePath);

            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
            AssetDatabase.SaveAssets();
            Debug.Log("[PANO] 场景已重建：" + ScenePath);
        }
    }
}
