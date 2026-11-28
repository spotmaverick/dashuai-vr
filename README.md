# 大帅VR（Dashuai VR）· 一体式 VR 眼镜看遍世界全景

**戴上一体式 VR 眼镜（PICO G2 4K），直接走进世界各地的全景实景。**
Unity 2020.3 + PICO Legacy XR SDK 1.2.3，Android arm64，不接电脑、不接手机，开机即看。

> APK 由构建脚本生成，不入库。场景素材由使用者自行导入，见下文「内容由你自己决定」。

---

## 它是什么

一台一体式 VR 眼镜 + 一个 App，把真实拍摄的 360° 全景场景装进头显。

**选场景 → 沉浸观看 → 想看哪就站到哪。** 内置场景由使用者自行准备，
再通过导入功能持续补充——**这个 App 不绑定任何固定的景点清单**。

单张最高 **16K（16384×8192）**，超出 G2 面板分辨率，近看细节仍然清楚。

---

## 内容由你自己决定

内置场景不入库、不在文档里列举。仓库只提供**容器和导入通道**，看什么由你自己安排：

| 导入方式 | 怎么做 | 适用 |
| --- | --- | --- |
| **头显内直连链接** | 长按触摸板 0.8 秒 → 选来源（网页提交 / 剪贴板 / 手动输入）→ 填链接 → 现场抓取入画廊 | 手上有作品的分享链接，想立刻戴上眼镜看 |
| **服务端批量入库** | 把全景图放进 `app/pano/assets/`，跑 `python3 tools/720yun/sync_assets.py --index` 重建清单 | 自己拍摄或已获授权的素材，一次性进几十个 |

两条路都遵循同一套规范：等距柱状（equirectangular）投影、baseline JPEG、内嵌 GPano XMP。

服务端那条具体的做法：

```bash
# 1. 复制模板，填入你自己的场景（slug / title / master / tiers）
cp tools/720yun/panos.config.example.json tools/720yun/panos.config.json

# 2. 把母版放进 app/pano/assets/master/，然后生成各档位并重建清单
python3 tools/720yun/sync_assets.py

# 只重建清单（图片已齐）时加 --index
python3 tools/720yun/sync_assets.py --index
```

`panos.config.json` 已被 `.gitignore` 排除，**不会入库**。档位由你声明的 `tiers` 决定，
上限不超过母版宽度，脚本会自动跳过超限档位。

**关于素材版权**：仓库不附带任何全景图片，也不记录任何景点或作者名。
使用者导入的内容由其自行确保权利——自拍自建、已获授权、或使用开放许可素材。

---

## 怎么用

1. **戴上眼镜**，从 PICO 桌面点「大帅VR」图标启动（不要用 `am start` 直启，会卡在 `JNI_OnLoad`）。
2. 画廊以 **4×3 网格**排列你已导入的场景。手柄指哪张选哪张，扣扳机打开；也可以触摸板 ←→↑↓ 导航。
3. **进入观看**：头转即视角（3DoF）。这一屏没有任何常驻界面——没有工具条、没有状态行、没有光标，整屏就是那片实景本身。
4. 按键仍然有效：←→ 换图、触摸板按下切画质、菜单键回列表。换图与切画质只弹一条 1 秒多的提示。
5. 想看新场景，**长按触摸板 0.8 秒**打开导入面板，按上表选来源即可。

---

## 功能

- **场景跨页浏览**：4×3 网格分页，缩略图按需加载（并发 2 + 退避重试），进入即看
- **沉浸观看**：3DoF 头动视角；观看态 ↑↓ 实时切换 16/14/12/10/8K 纹理档位，导入输出始终 16K
- **一键补齐到本地**：把服务器上的场景存进头显最高档，画布下方环形进度盘显示百分比与「N / M 个」
- **离线可看**：本地副本在缩略图左上角打绿点，右下角垃圾桶删除；断网也能进
- **系统播放器接管全景**：通过 JNI 调 PICO 本地播放器解码 16K；返回后按渲染矩阵姿态把画布对齐到当前视线
- **三种方式现场导入**：网页提交 / 剪贴板 / 头显内逐字键入，链接原文不上屏
- **清单运行时读取**：批量入库后菜单键刷新即出现，不用重装 APK
- **顺序稳定**：下载、刷新、重启都不改变卡片在画布上的位置
- **HUD**：场景名称、分辨率、页码提示，与缩略图同一焦平面

---

## 构建

### 环境

- Unity `2020.3.49f1c1`（macOS：`/Applications/Unity/Hub/Editor/2020.3.49f1c1/`）
- PICO Unity Integration SDK 1.2.3（`PANO_VR/_sdk/picoxr-1.2.3/`）
- Android SDK / JDK（Unity Hub 安装）
- 构建方法：`Pano.EditorTools.PanoSetup.BuildAll`

### 命令行构建

```bash
cd PANO_VR
"/Applications/Unity/Hub/Editor/2020.3.49f1c1/Unity.app/Contents/MacOS/Unity" \
  -batchmode -quit -nographics \
  -projectPath "$PWD" \
  -executeMethod Pano.EditorTools.PanoSetup.BuildAll \
  -logFile /tmp/pano_build.log
```

产物：`PANO_VR/Build/DashuaiVR.apk`，构建成功后自动复制到 `app/apk/`。

### 版本

版本号在 `PANO_VR/Assets/Editor/PanoSetup.cs`：

```csharp
public const int VersionCode = 68;              // Android versionCode
PlayerSettings.bundleVersion = "1.67";          // versionName
```

---

## 设备与发布

- **设备**：PICO G2 4K（Pico A7910，Android 8.1，arm64，Adreno 540，4GB）
- **每眼渲染分辨率**：1920×1920（不要用官方标称的 3840×2160 去反推）
- **刷新率**：75 fps（`targetFrameRate` 必须 75，60 会产生 60:75 judder）
- **启动方式**：**必须戴上头显从 PICO 桌面点图标启动**。`adb shell am start` 会卡在 `IL2CPP: JNI_OnLoad`
- **静态服务**：根目录是 `<工作区>/app`，端口 8000
- **安装包地址**：`http://<电脑IP>:8000/apk/DashuaiVR.apk`

诊断日志：`/storage/emulated/0/Android/data/com.wangguan.pano/files/dazhuai_diag.txt`

---

## 目录结构

```
PANO_VR/
  Assets/
    Scripts/          # 全部运行时代码（PanoApp / Gallery / HeadPose / UiIcon / RingProgress ...）
    Editor/           # PanoSetup：版本号、构建入口、发布逻辑
    Resources/
      Fonts/          # PanoCJK.ttf（子集化黑体）
      Shaders/        # 4 支自带着色器（UI 形状/纹理/文字 + 全景）
  ProjectSettings/    # Unity 项目配置
  Packages/           # Package Manager 依赖
  _sdk/               # PICO Unity Integration SDK 1.2.3
  tools/              # PICO JNI 桥接构建脚本

app/                  # 配套网站与下载页（index.html / app.js / style.css）
tools/                # 离线验算与素材处理脚本（verify_align.py / verify_icons.py 等）
docs/                 # 文档与截图
.workbuddy/artifacts/ # 历次版本的技术交付说明
```

---

## 关键技术决策

- **自渲染全景已下线**（v1.60 起）：全景交给系统播放器，解决 16K 图在 Unity 内的解码与显存压力。APK 从 1.4 GB 降到 36 MB。
- **UI 着色器自带**：全部在 `Assets/Resources/Shaders/`，用 `Resources.Load` 取。Unity 构建会剥掉没有被资产引用的内置 UI/Default，真机表现为洋红方块。
- **图标程序化生成**：`UiIcon.cs` 逐像素生成圆点/垃圾桶/圆环遮罩，4×4 超采样抗锯齿。不依赖任何图片资源，构建期零资产引用。
- **对齐用渲染矩阵**：从系统播放器返回后，`cam.transform.forward` 是脚本层姿态，与 SDK 合成层的真实渲染前向可能不一致。`Gallery.AlignToView()` 用 `GetStereoViewMatrix().inverse` 第 2 列取真实前向。
- **顺序稳定**：`MergeItems` 按远程清单顺序铺满、同 slug 本地可播则原位替换；`Upsert` 原位覆盖；`SetItems` 按 slug 找回选中格。

### PICO G2 平台的硬性前提（三条，与项目无关但必须照做）

这三条骨架级的坑在 G2 + Legacy XR SDK 上通用，换个项目照样会踩：

1. **`pvr.app.type=vr` 必须写进 AndroidManifest**。缺了它 PUI 会把应用塞进一个 2D 虚拟大屏里跑。
   SDK 的后处理有时会静默 return，所以构建脚本里要做兜底写入。
2. **`PXR_Settings.stereoRenderingModeAndroid` 默认值是 0 = MultiPass**，整个场景会被完整画两遍，
   Adreno 540 上帧率直接腰斩。必须显式钉成 `1`（Multiview）。见 `PanoSetup.cs` 里那两处成对设置：
   PXR 侧的 `stereoRenderingModeAndroid` 与 Unity 侧的 Single Pass Instanced 必须一致。
3. **切 Multiview 后，自定义 shader 必须补齐 stereo 宏**：`appdata` 加 `UNITY_VERTEX_INPUT_INSTANCE_ID`、
   `v2f` 加 `UNITY_VERTEX_OUTPUT_STEREO`、vert 里 `UNITY_SETUP_INSTANCE_ID` +
   `UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO`、frag 里 `UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX`，
   再加 `#pragma multi_compile_instancing`。缺任何一个，两眼会共用同一套 view/proj 矩阵——
   不是黑屏，而是**立体感消失、画面变成贴脸的平面**，比报错更难发现。

另外 **`TrackedPoseDriver` 只认 `XRNode.CenterEye`**：G2 上 Legacy XR 只上报 `XRNode.Head`，
拿不到 `CenterEye` 就返回 `NoData`、整帧不写相机姿态，表现为世界钉在脸上、抬低头画面不动。
本项目的 `HeadPose.cs` 就是为此自写的（`CenterEye → Head → 左右眼` 依次尝试）。

---

## 常用命令

```bash
# 安装到设备
adb install -r PANO_VR/Build/DashuaiVR.apk

# 启动（用 monkey，不要 am start）
adb shell monkey -p com.wangguan.pano -c android.intent.category.LAUNCHER 1

# 抓诊断日志
adb shell cat /storage/emulated/0/Android/data/com.wangguan.pano/files/dazhuai_diag.txt

# 几何验证（离线，不需要头显）
python3 tools/verify_align.py
python3 tools/verify_icons.py
```
