# G2 4K ↔ Mac 文件互传 · 实测报告

> 2026-11-22 实测完成。**USB 通道已完全打通**，双向传输、APK 安装、截图全部验证通过。

---

## 一、连接状态（实测）

```
adb devices -l
PA7A10OGE9290330B      device usb:336592896X product:A7910 model:Pico_G2_4K device:PICOA7910
```

| 项 | 值 |
|---|---|
| 序列号 | `PA7A10OGE9290330B` |
| 型号 | `Pico_G2_4K`（product A7910） |
| 系统 | Android 8.1.0 |
| 架构 | arm64-v8a |
| USB 描述 | `APQ8098-MTP`，Vendor ID `0x2d40`（Pico），480 Mb/s |

macOS 层面 `system_profiler SPUSBDataType` 能直接看到 PICO 设备。

---

## 二、实测通过的能力

| 能力 | 命令 | 结果 |
|---|---|---|
| **Mac → G2 推送** | `adb push 本地 /sdcard/Android/data/com.wangguan.pano/files/` | ✅ G2 端 `cat` 读回内容一致 |
| **G2 → Mac 拉取** | `adb pull /sdcard/Android/data/com.wangguan.pano/files/x.txt` | ✅ Mac 端读回内容一致 |
| **安装 APK** | `adb install -r -d x.apk` | ✅ Success（v1.7 已装上） |
| **截图** | `adb exec-out screencap -p > x.png` | ✅ 3840×2160 PNG |
| **抓 logcat** | `adb logcat -v time` | ✅ 正常 |
| **WiFi 调试** | `adb connect <IP>:5555` | 可用（需先 USB 连过一次） |

### 双向传输实测记录

```
# Mac → G2
$ echo "USB-RTT-MAC-TO-G2-1795330876" > /tmp/rtt.txt
$ adb push /tmp/rtt.txt /sdcard/Android/data/com.wangguan.pano/files/
/tmp/rtt.txt: 1 file pushed, 0 skipped. 0.0 MB/s (29 bytes in 0.001s)
$ adb shell 'cat /sdcard/Android/data/com.wangguan.pano/files/rtt.txt'
USB-RTT-MAC-TO-G2-1795330876                    ← 一致

# G2 → Mac
$ adb shell 'echo G2-TO-MAC-OK-... > /sdcard/.../g2out.txt'
$ adb pull /sdcard/Android/data/com.wangguan.pano/files/g2out.txt /tmp/rtt2.txt
/sdcard/.../g2out.txt: 1 file pulled, 0 skipped.
$ cat /tmp/rtt2.txt
G2-TO-MAC-OK-1795330876                         ← 一致
```

---

## 三、⚠️ 关键坑：ADB 直启 PICO VR 应用必然卡死

**这是本次排查最重要的发现。**

用 `adb shell am start` 直接启动大帅VR，看起来"启动了"，实际**永远卡在初始化**：

```
IL2CPP: JNI_OnLoad
E/stereo: PackageName:com.wangguan.pano type:null
```

之后 Unity 场景从不加载：`Awake()` 不执行、`Debug.Log` 一条不出、CPU 占用 0.0%（TIME+ 只有 0:00.11）、
SurfaceView 层存在但不刷新。

### 排除法：不是代码问题

装回 **v1.1**（用户明确确认过画面能显示的版本），症状**完全相同**。→ 问题在启动路径，不在代码。

### 根因

```
$ adb shell dumpsys display
mGlobalDisplayState=OFF
Display Devices: size=1        ← 只有内置屏，没有 VR VirtualDisplay
```

```
E/PVRShell: VirtualDisplay is null!
I/UnityNativeActivityPico: presentationDisplays.length 0
```

**VirtualDisplay（VR 虚拟显示通道）只有在头显真正进入 VR 模式时才会被 vrshell 创建。**
命令行启动时 vrshell 跑在 2D 面板模式，没有 VR 显示上下文，于是：
stereo 拿不到渲染目标 → Unity 卡在等 SDK 初始化 → 永远黑屏。

用 `pvr.intent.action.VRSHELL` 启动能看到完整 VR 就绪信号
（`UnityNativeActivityPico: onCreate/create`、`UnityPlugin: PVR_SetGpuLevel`），
但仍缺 VirtualDisplay —— 因为设备当时 `mGlobalDisplayState=OFF`，头显没进 VR。

### 正确启动方式

**戴上头显，从 PICO 桌面点开图标。** 这条路径 vrshell 会进入 VR 模式、建立 VirtualDisplay、正常拉起应用。

ADB 只能用来**抓日志佐证**，不能替代真机操作。

---

## 四、顺带发现的两处差异（待真机验证）

对比设备上已注册运行的 VR 应用（`com.dreampico.app`、`com.LabPano.Player`）：

| 项 | 已注册 VR App | 我们的包 |
|---|---|---|
| Activity | `com.unity3d.player.UnityPlayerNativeActivityPico` | `com.unity3d.player.UnityPlayerActivity` |
| `com.picovr.hummingbirdsvc.AutoConnectService` | 有 | **无** |
| `HummingBirdControllerService` | 有 | **无** |
| `installerPackageName` | `com.picovr.store` | 无（ADB 侧装） |

→ **手柄功能可能因此失效**（hummingbird 是 PICO 手柄服务），需在头显里实测确认。

---

## 五、Release 构建的 Debug.Log 不进 logcat

实测 `adb logcat -s Unity` 返回空，Unity tag 计数为 0。
Unity 侧日志只能靠 App 自己写文件。

**v1.7 的对策**：
- `Assets/Scripts/LogCapture.cs` —— 用 `Application.logMessageReceivedThreaded`
  钩住所有日志（含未捕获异常），写入公共目录 `unity_log.txt`
- `Assets/Scripts/DevicePaths.cs` —— JNI 取 `Environment.getExternalStorageDirectory()`，
  拼出 `/storage/emulated/0/Android/data/<pkg>/files`
  （Unity 2020.3 **没有** `Application.externalFilePath`，会报 CS0117）
- `PanoApp.Awake()` 加 A1~A6 阶段标记，卡在哪一步一目了然

---

## 六、工具

```bash
cd tools

./g2adb.sh doctor      # 连接诊断
./g2adb.sh diag        # 拉诊断文件(dazhuai_diag.txt + unity_log.txt)
./g2adb.sh launch      # 通过 vrshell 启动
./g2adb.sh logcat 15   # 抓 15 秒 logcat
./g2adb.sh shot        # 截图
./g2adb.sh pull        # 拉整个 /sdcard
./g2adb.sh push <本地> <远端>
./g2adb.sh install <apk>
./g2watch.sh           # 常驻实时监听（另开终端用）
```

---

## 七、当前设备状态

已安装包：

| 包名 | 版本 | 说明 |
|---|---|---|
| `com.wangguan.pano` | v1.7 (versionCode 8) | Unity 版大帅VR ← 当前主力 |
| `com.wangguan.pano.app` | v1.0 | 原生版（已废弃路线，进程常驻但 CPU 0%） |
| `com.wangguan.tixiang` | v1.0.5 | 另一独立应用 |
| `com.wangguan.oldhouse` | — | 老房子 |

---

## 八、下一步

1. 戴头显从桌面点开大帅VR → 看画面是否正常（v1.7 已装）
2. 同时在 Mac 跑 `./g2watch.sh` 抓启动日志
3. 跑 `./g2adb.sh diag` 拉诊断文件，确认 `unity_log.txt` 里有 A1~A6 标记
4. 验证手柄功能（hummingbird 服务缺失的影响）
