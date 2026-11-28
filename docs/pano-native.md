# 大帅VR · 原生 Android 版

第三条路线，也是 WebXR 在 G2 浏览器上跑不通之后的落地方案。不用 Unity、不用浏览器，
直接用 **PICO Android Native SDK** 写 GLSurface 渲染。

## 打开方式

- 安装页：`http://192.168.1.21:8000/apk/` → 两版并列，点「下载原生版」→ `DashuaiVR-Native.apk`（16 MB）
- 包名 `com.wangguan.pano.app`，versionCode 1，与 Unity 版（`com.wangguan.pano`）**并存**，不会覆盖
- 桌面图标「大帅VR原生」，打开即进全景，**不依赖服务器**（图内置在包里）
- 转头环视；**扳机**切下一张（内置几张不同场景、不同档位的样片）

## 工程结构

```
PANO_NATIVE/
  build.sh                    构建入口：借用 Unity 自带的 JDK+SDK+Gradle
  build.gradle / settings.gradle
  gradle/wrapper/             wrapper jar（实际构建用 Unity 的 Gradle 6.1.1 lib）
  app/
    build.gradle              AGP 4.0.2 + compileSdk 30 + arm64-v8a
    libs/pvrSDK-release.aar   PICO Native SDK（从 PANO_VR/_sdk 复制）
    src/main/
      AndroidManifest.xml     pvr.app.type=vr + 权限
      java/com/wangguan/pano/
        PanoActivity.java     继承 VRActivity，实现 RenderInterface
        PanoRenderer.java     GLES2 全景球渲染
      res/raw/                3 张内置全景图
```

## 构建（本机没有独立 Android Studio）

Unity 2020.3 自带完整的 Android 工具链，`build.sh` 直接借用：

```bash
cd PANO_NATIVE && ./build.sh
# [PANO-NATIVE] OK -> app/build/outputs/apk/release/app-release.apk (16M)
python3 tools/publish_apk.py
```

关键点：
- **JDK**：Unity 的 `AndroidPlayer/OpenJDK`（1.8）
- **SDK**：Unity 的 `AndroidPlayer/SDK`（platforms android-29/30，build-tools 30.0.2）
- **Gradle**：Unity 的 `Tools/gradle/lib/gradle-launcher-6.1.1.jar` 直接启动，
  不走 wrapper（wrapper jar 是精简版，缺 `org.gradle.cli` 依赖；发行版下载又不稳）
- **AGP 4.0.2**：与 Gradle 6.1.1 官方配套（4.1.3 需要 Gradle 6.5）
- 包名不能用 `native` 这个 Java 关键字做段名（曾用 `com.wangguan.pano.native` 编译失败）

## 技术要点

- **Activity 继承 `com.picovr.vractivity.VRActivity`**（官方 Native SDK 要求），实现 `RenderInterface`。
  SDK 管 SurfaceView / GL 线程 / 双目视口 / 透镜畸变；manifest 必须有 `pvr.app.type=vr`。
- **渲染自己算矩阵**：`onFrameBegin(HmdState)` 读四元数 `getOrientation()`（float[4]）、IPD、FOV，
  `PanoRenderer` 用它构造 view（含左右眼 ±IPD/2 偏移）+ projection，不依赖 SDK 的黑盒投影。
  和 Unity 版 `Pano360.shader` / WebXR 版是同一套数学。
- **全景球**：96×48 细分的球，UV 烘在顶点（`u=atan2(x,z)/2π+0.5`，左手系），片元一次纹理采样；
  `Cull Off`（从球心看可见面是背面，Cull Front 会剔错全黑）。
- **换图走 `RenderEventPush`**：手柄扳机在 UI 线程读 `ControllerClient.getControllerKeyEvent(0)`，
  推事件（>100）到 GL 线程，在 `renderEventCallBack` 里加载纹理 —— GL 资源只能在 GL 线程碰。

## 「显示在其他应用上层」弹窗的修复

打开应用时 PICO SDK 会弹系统的「此应用试图显示在其他应用上层，会造成问题」提示——
这不是我们申请的权限，而是 `VRActivity.onResume()` 无条件调用私有方法 `startMiracast()` 导致的：
只要 `SDK_INT >= 23` 且 `Settings.canDrawOverlays() == false`，它就
`startActivity(ACTION_MANAGE_OVERLAY_PERMISSION)` 跳授权页。那套逻辑只服务于 Miracast/WiFi-Display
投屏（创建 ExternalDisplay Presentation），和 VR 全景渲染无关；本应用也没声明 `SYSTEM_ALERT_WINDOW`，
跳过去根本授不了权，属于 SDK 的无害但恼人的副作用。

**修法**：`PanoActivity` override `startActivity(Intent)`，只拦这一个 action 并放行其他所有 Intent。
javap 反编译确认 SDK 内部是通过 `Activity.startActivity()`（`invokevirtual`）发起的，
子类 override 能截住；`VRActivity.onResume()` 后续的 `nativeResume` / 渲染初始化照常执行。
全 jar 扫描确认只有 `VRActivity` 和 `UnityPlayerNativeActivityPico`（Unity 版用，本工程不继承）
引用该 action，所以堵这一处足够。

## 打开后黑一下闪退的修复

现象：戴上打开，屏幕黑一下就退回桌面。根因指向**加载首张 8K 图时的内存峰值**：
- 原实现 `BitmapFactory.decodeStream` 解出 7680×3840 ARGB_8888 = **112 MB**；
- 又用 `bitmapBuf()` 里的 `ByteBuffer.allocateDirect` 再复制一份 112 MB；
- GL 上传时驱动可能再拷一份 → 峰值 300+ MB，远超 G2 单应用 heap 上限（~192 MB）→ OOM 闪退。

修法（都在 `PanoRenderer.loadTexture` / `PanoActivity`）：
- 改用 **`GLUtils.texImage2D(tex, 0, bm, 0)`** 直接把 Bitmap 交给驱动，去掉 Java 侧 DirectBuffer 拷贝；
- `inSampleSize=2`（8K→3840×1920）+ `RGB_565`，解码峰值 ~15 MB；NPOT 纹理用
  `CLAMP_TO_EDGE + LINEAR` 且无 mipmap（WebXR 版踩过 NPOT+REPEAT 全黑的坑，这里提前避开）；
- 按 skill 铁律 5 做**分段容错**：`initGL` / `loadCurrentPano` / `onFrameBegin` / `onDrawEye`
  各自 try/catch（连 `OutOfMemoryError` 一起接），SDK GL 线程里任何未捕获异常都会直接终结进程；
- 装全局 `UncaughtExceptionHandler`，崩溃栈写到 `Android/data/com.wangguan.pano.app/files/crash.txt`
  （G2 无 adb，这是唯一能拿到 logcat 之外线索的途径；安装页也写了取法）。

若这一版仍闪退，取 crash.txt 发来即可精确定位；最可能剩下的嫌疑是 SDK 自身
`VRActivity.onCreate/PicoVRInit` 的 native 层（在 crash logger 安装之后、我们代码之前）。

### crash.txt 没生成时：启动进度主动上报

实机反馈 `Android/data/com.wangguan.pano.app/files/` 里**根本没有 crash.txt** —— 说明崩溃很可能
不在 Java 层：要么 native 崩溃（SIGSEGV，`UncaughtExceptionHandler` 抓不到），要么崩在
`super.onCreate()` 的 SDK native 初始化（早于 handler 安装）。

于是改成**主动上报**：`PanoActivity.report(stage)` 用异步 HTTP POST 把进度发到上传站
`http://192.168.1.21:8001/log`（1.5 s 超时、失败静默，诊断绝不拖垮应用）。八个断点依次上报：
`1 onCreate enter` → `2 super.onCreate OK` → `3 controller bound` → `4 initGL enter` →
`5 initGL OK` → `6 texture decode start` → `7 texture OK` → `8 first onDrawEye`。
**最后一条停在哪，就是崩在哪一步**。日志落在上传站的 `uploads/device.log`，
页面顶部「设备启动日志」区每 3 秒自动刷新，戴着头也能看（或直接在开发机读文件）。

判读：
- 停在第 1 条 → SDK 的 `PicoVRInit` native 层崩了（我们代码还没跑）
- 停在第 4/5 条 → shader 编译或 GL 初始化
- 停在第 6/7 条 → 纹理解码/OOM（虽然已降采样到 ~15 MB）
- 到第 8 条还闪退 → 渲染循环已起来，问题在 SDK 的双目合成或 native 层

注意：上报依赖电脑开着且同一 Wi-Fi；不上报不代表没崩溃，只代表日志没收到。

## 已知限制 / 待实机验证

Mac 上无头显、G2 无 adb，**沉浸渲染路径无法在桌面验证**。以下靠实机第一次打开确认：

1. `HmdState.getOrientation()` 的四元数分量顺序（代码按 `{x,y,z,w}`，若头追乱转可能是 `{w,x,y,z}`）
2. `onDrawEye` 回调里 SDK 是否已设好 framebuffer/viewport（代码假设已设，只画球）
3. 手柄扳机 keycode（代码认 1/3/17，若切图没反应需抓 `getControllerKeyEvent` 实际值）
4. 8K 图（7680×3840）的 Bitmap 解码峰值内存 ~118 MB，G2 4K 4GB 内存应可，若 OOM 用 4K 档

如果第一版有问题，最可能出在这四处，都是小改动，改完重出包即可。
