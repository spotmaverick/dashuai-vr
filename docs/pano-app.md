# 大帅VR · PICO G2 原生 App

网页版播放器在 G2 自带浏览器里始终不稳（没有 WebXR、`deviceorientation` 不上报、还要求 HTTPS），
所以改成一体机原生应用：**装到眼镜里，打开就连服务器读场景，直接沉浸观看**。

- 安装入口：`http://192.168.1.21:8000/apk/` → `DashuaiVR.apk`（18.4 MB）
- 产物：`PANO_VR/Build/DashuaiVR.apk`，包名 `com.wangguan.pano`，**v1.4（versionCode 5）**
- 工程：`PANO_VR/`（Unity 2020.3.49f1c1 + PICO Unity XR Platform SDK Legacy 1.2.3）
- 包名没改，所以 v1.4 会**覆盖安装**在旧版上；桌面图标名字是「大帅VR」

## 它做什么

1. 启动后请求 `http://192.168.1.21:8000/pano/assets/manifest.json`，把服务器上的全部场景列成 4×3 分页画廊。
2. **手柄指哪张选哪张，扳机打开**；也可以继续用触摸板 ←→↑↓ 选。
3. 观看时头转即视角（3DoF）。这一屏**没有任何常驻界面**：没有工具条、没有信息条、没有状态行、
   没有激光光标，整屏就是全景本身。按键仍然有效：←→ 换图、触摸板按下切画质、菜单键回列表；
   换图和切画质时弹一条 1 秒多就消失的提示，其余时间画面是干净的。
4. 场景列表是**运行时读的**：批量抓图任务新完成的场景，按菜单键刷新就出现在画廊里，不用重装。

## v1.4 改掉的三件事

### 1. 手柄射线成 90° → 自动识别指向轴

两轮实机反馈拼出了真相：v1.2 用局部 +Z 再翻 y，用户说「上下方向反了」；v1.3 用 +Z 不翻，
用户说「方向线与实际手柄成 90°」。一句话解释得通 —— G2 这根遥控器真正的「指向」是它的
局部 **+Y**（杆身轴线），不是 +Z。+Z 与 +Y 垂直，所以永远差 90°，翻 y 也救不回来。

不写死轴：六根候选轴（±X/±Y/±Z，默认 +Y），画廊出现后开一个 2.5 s 窗口，按「手柄各轴
变换到世界后与视线前向的点积」投票，最高分 ≥0.55 就采纳，最多三轮；投不出来就沿用默认 +Y。
状态行 `ptr:R/+Y` 显示实际选中的轴，上机一眼能看出校准对不对。俯仰不做任何分量翻转 ——
`deviceRotation` 与 Unity 同约定（左手系、+Z 前、+Y 上）。

### 2. 转头周期性抖动 → 不锁帧率，交给 XR 运行时

v1.3 写死 `targetFrameRate = 72` + `vSyncCount = 0`。「每转一定角度抖一次」正是这种组合的典型
表现：若屏幕是 90 Hz，72/90 构成 4:5 固定节拍，每 5 个刷新里必有一次重复帧；合成器再按
最新姿态补时间扭曲，转头时就是规律性的顿一下。现改为 `vSyncCount = 1` + `targetFrameRate = -1`，
帧率与 vsync 全交给 XR 运行时，应用只负责让单帧够快。状态行新增「屏 NHz · 观看 平均/最大 ms」，
上机能直接读出屏幕刷新率与观看态帧时间。

### 3. 图像远一倍 → 半径 120 → 240 m（视差减半）

3DoF 下半径不影响构图（等距柱状的角度分布与半径无关），只改变双眼视差：视差角 ≈ IPD / R，
大脑读成距离 D = R。所以「远一倍」= 半径翻倍，120 → 240 m。

没有在着色器里逐眼改视差 —— 查 Unity 的 `UnityShaderVariables.cginc` 实证：
`unity_StereoEyeIndex` 只在 Multiview / Instanced / Single-Pass 下声明，本工程的 MultiPass
下根本不存在，硬用会让整幅画退化成单眼。改半径是零风险的等价解。

**一个必须记住的回归**：这版曾顺手把 `Cull Off` 改成 `Cull Front`（信了旧 CullProbe 的结论），
结果自建球的可见**正面**被整片剔掉，离屏三张观看图全变纯背景色 `#0B0E0A`（全图 1 种颜色）。
已改回 `Cull Off`。球心投影是双射，每像素只着一次色，Cull 省不了填充，只会剔错。

## 渲染与采样

- **球**：半径 240 m（视差等效距离），自己按经纬 96×48 生成（约 4.7k 顶点）。不用内置 Sphere —— 它只有 515 个顶点，
  从内部看方向映射被多边形化切成十几度的块，天顶/地面会有棱面感。
- **方向**：物体空间顶点位置就是球心到该点的方向，透视插值后在片元里 `normalize`。
  不碰 `UNITY_MATRIX_V` 与 `unity_CameraToWorld` 之间的 Z 翻转约定（混用会让画面正好差 180°）。
- **采样**（左手系）：`u = atan2(x,z)/2π+0.5`、`v = asin(y)/π+0.5`。
  照搬 three.js 的 `atan2(z,x)` 是整体左右**镜像**（旋转保手性，镜像不保）。
  对照：`cube2equirect.py` 里 u=0.5 是 f 面、0.75 是 r 面，向右转必须看到 u 变大。
- **`_Rotation`**：相机偏航角，**只在 `Show()` 里算一次**。每帧跟着头重算等于把画面钉在脸上。
- **经度接缝**：`tex2D(uv, ddx, ddy)`，导数跳变清零。u 从 1 跳到 0 时导数突变，那一列会被 mip 成糊线。
- **画质档位只留 8K 以上**：4K/1K 在这块 4K 屏上只有 0.7 倍分辨率，糊得像蒙了层油纸，已删。
  默认 8K（`RGBA32` 128 MB），可切 12K（288 MB）/ 16K（512 MB）；解码或显存不够自动降一档。
- **Cull Off**：不能用 Front/Back，自建球从内部看可见面是正面，剔掉就全黑（v1.4 踩过）。
- **取图**：按 `SystemInfo.maxTextureSize` 与档位预算挑，`UnityWebRequestTexture` + `nonReadable`，
  换场景时先解绑再 `Destroy`，不然第二张就 OOM。
- **字体**：子集化 CJK（GB2312 + `←→↑↓` + 场景名用字），放 `Assets/Resources/Fonts/`。
  内置 Arial 没有汉字；放错目录编辑器正常、装机空白。
- **输入**：`XR.InputDevices` + `CommonUsages`，`pad = primary2DAxisClick`。
  `PXR_Input` 只有手性/电量/震动；触摸板点击不能与菜单键共用一个 keycode。
- **触摸板**：死区 0.30；「按下」切画质要求杆回中 + 0.35 s 内没导航 ——
  推杆时手指必然压到板子，否则每推一次就重载一张 128 MB 的图。

## 五条实机/构建约束（踩过，别回头）

- **不能用 `TrackedPoseDriver`**：它把 `TrackedPose.Center` 写死映射到 `XRNode.CenterEye`，
  PICO Legacy SDK 在 G2 上只上报 `XRNode.Head`，拿不到就整帧不写相机 —— 表现是「头怎么转画面都不动」。
  改用 `HeadPose`（CenterEye → Head → 左右眼依次找，只取旋转）。
- **姿态一帧只能写一次，且只能写在 `LateUpdate`**：`OnBeforeRender` 每只眼调一次，
  在那里写等于一帧写两遍 —— 延迟一帧 + 左右眼不一致，两个都是拖影。
- **全景必须世界固定**：任何挂在相机下的全景载体都会「跟着头转」，既不是全景，
  又因为世界矩阵与 view matrix 的结算时刻不同而滑动。
- **UI 不能依赖内置着色器**：`Image` / `Text` 默认走 `UI/Default`、`GUI/Text Shader`，
  而本工程 UI 全是运行时 `new` 的，构建期没有资产引用 → 被剥离 → 真机整片洋红。
  现在用 `Pano/UiShape`、`Pano/UiTex`、`Pano/UiText` 三支自有着色器，放 `Assets/Resources/Shaders/`。
  注意 `Pano/UiText` 的 rgb 必须取顶点色、只把 alpha 乘字形 —— 动态字体图集是 Alpha8。
  内置 UI 着色器**也不能**加进 Always Included（写 `unity_builtin_extra` 时会失败）。
- **立体模式必须是 MultiPass**（`PXR_Settings.stereoRenderingModeAndroid = 0`）。
  `PanoSetup.ApplyPxrSettings()` 每次打包都把它钉回 0。
- **`Standard` 永远不加进 Always Included**：49152 个变体，构建从 85 秒变 25 分钟。
- **`pvr.app.type=vr` 必须进清单**：由 Legacy SDK 的后处理写入，`aapt2 dump xmltree` 能看到，
  否则 PUI 会把应用塞进 2D 虚拟大屏。

## 出包

```bash
cd PANO_VR
UNITY="/Applications/Unity/Hub/Editor/2020.3.49f1c1/Unity.app/Contents/MacOS/Unity"
"$UNITY" -batchmode -quit -nographics -projectPath "$PWD" \
         -executeMethod Pano.EditorTools.PanoSetup.BuildAll -logFile /tmp/pano_build.log
python3 tools/publish_apk.py Build/DashuaiVR.apk
```

约 85 秒，产物 `Build/DashuaiVR.apk`。日志里应有 `result=Succeeded errors=0`。

## 没有头显怎么验收

`PanoShot` 用运行时同一套代码离屏渲四张（画廊 / 正前方 / 右转 90° / 转 180°）到 `Screenshots/`。
**不要加 `-nographics`** —— 加了 `Camera.Render()` 什么都画不出来，四张图是同一块灰（205,205,205）。

```bash
"$UNITY" -batchmode -quit -projectPath "$PWD" -executeMethod Pano.EditorTools.PanoShot.Shoot
```

「有没有镜像 / 是不是真的转到了别的方向」不靠肉眼：`tools/sim_uv.py` 把预期画面按公式正演出来，
和实拍图算相关度，并报出画面中心对应等距柱状图的哪个 u。v1.4 实测：

| 相机朝向 | 画面中心 u | 相关度 |
| --- | --- | --- |
| 正前方 | 0.500 | 0.944 |
| 右转 90° | 0.750 | 0.975 |
| 转 180° | 0.000 | 0.944 |

写反手性会得到 0.25 / 0.50 / 0.75，相关度掉到 0.2 左右。

## 验收状态

已在 Mac 上完成（无头显）：

- 离屏四图：方向 u = 0.500 / 0.750 / 0.000，相关度 0.944 / 0.975 / 0.944；接缝无痕；
  观看图里**没有任何 UI、按钮、指针**（这正是本轮要求的「取消固定 HUD」）。
- 右转 90° 的画面换成了另一片景而不是正面主体 —— 说明球体确实世界固定，转头能看到不同区域。
- 构建日志：`result=Succeeded size=98.6 MB time=85s errors=0`，四支自有着色器
  （`Pano/Pano360`、`Pano/UiShape`、`Pano/UiTex`、`Pano/UiText`）全部编译进包，
  `PXR_Settings.stereoRenderingModeAndroid = 0`。
- APK：`aapt2` 核实 `com.wangguan.pano` / versionCode 5 / versionName 1.4 / label「大帅VR」/
  minSdk 26 / targetSdk 29 / arm64-v8a。
- 脚本核对：`.cs` 字符串字面量里的 155 个非 ASCII 字符全部在字体子集内，没有缺字。

**待上机确认**（只能戴上去看）：

1. 指向轴校准对不对 —— 画廊状态行看 `ptr:R/+Y`（或其他轴），手柄指卡片能不能选中。
2. 抖动是否消失 —— 转头时画面边缘的栏杆/灯柱有没有规律性顿一下；状态行读出「屏 NHz」和帧时间。
3. 图像远近是否符合预期 —— 相比 v1.3 应该明显「远一倍」。
4. 触摸板按下能不能切画质 —— 状态行的 `键:` 里有没有 `pad`。
5. 16K 那档会不会闪退（512 MB 贴图）。

## 下一步可选

- 8K 首帧等待略长：可在下载完成到解码之间显示「解码中」，或把最近几张缓存到 `persistentDataPath`。
- 画廊加「按作品分组」的二级页（现在是平铺，84 个场景 7 页）。
- 若之后要支持 PICO Neo 3 / 4，需换 PICO Integration SDK（Legacy 只支持 G2 系列）。
