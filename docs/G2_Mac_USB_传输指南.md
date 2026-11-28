# PICO G2 4K ↔ Mac 文件互传实操指引

> 结论先说：**不要装 Android File Transfer**。改用 Google 官方的 **adb**（Android Platform-Tools），
> 它是 Google 至今仍在维护的工具，能做 AFT 做不了的事（抓 logcat、装 APK、推送到任意路径、无线调试）。

---

## 一、为什么不装 Android File Transfer

| 项目 | Android File Transfer (AFT) | adb (Platform-Tools) |
|---|---|---|
| 维护状态 | **Google 2024 年已停止维护并从官网撤下** | 官方持续更新（当前 r37.0.3） |
| 下载来源 | 官网已无下载，只能找第三方镜像（有捆绑风险） | `dl.google.com` 官方直链，校验 SHA256 |
| 单文件大小 | **4GB 上限** | 无限制 |
| 抓 logcat | 不行 | 行（`adb logcat`） |
| 安装 APK | 不行 | 行（`adb install`） |
| 推送到任意路径 | 不行 | 行 |
| 无线调试 | 不行 | 行（`adb tcpip 5555`） |
| macOS 12 兼容性 | 经常连不上 | 正常 |

你机器上装不了 AFT 的原因很可能是：官网已撤下、第三方镜像不可信、Apple Silicon 需要 Rosetta。

**本机已装好 adb**：`/usr/local/bin/adb`（版本 37.0.3，universal binary 支持 Intel/Apple Silicon）。

---

## 二、Mac 端（已完成，无需再操作）

```
adb version          # 应输出 1.0.41 / 37.0.3
adb devices -l       # 插上头显后应看到序列号 + device
```

> 注意：Unity 自带一份旧版 adb（server version 40），会和新版抢 5037 端口。
> 本次已通过 `/usr/local/bin/adb` 软链解决，PATH 里它优先。

---

## 三、PICO G2 4K 端开启 USB 调试（关键步骤）

G2 是 Android 8.1 老系统，**路径和现在的 PICO 设备不一样**。官方 FAQ 给的是组合键入口。

### 3.1 打开开发者选项

**方法 A（推荐，官方 FAQ 路径）**

1. 头显开机、戴好
2. 按 **「确认键 + 音量减」** 组合键 → 进入 **2D 设置**（脱离 VR 的平板式设置界面）
3. 进入 **系统 → 开发者选项**
4. 打开 **USB 调试** 开关

**方法 B（若「开发者选项」不存在）**

1. 2D 设置里进入 **系统 → 关于设备**
2. 对准 **PUI 版本** **快速连点 8 次** 并确认
3. 返回上一层，此时 **系统** 界面下会出现 **开发者选项**
4. 进入后打开 **USB 调试**

> PICO 4 / Neo 3 等新机型是「设置 → 通用 → 关于本机 → 点软件版本号 8 次 → 开发者 → 右上角 USB 调试开关」，
> 但 **G2 系列走上面那套 2D 设置路径**。

### 3.2 接线

- 用 **USB-C 数据线**（⚠️ 很多线只供电不传数据，这是最常见的坑）
- **直连电脑**，不要走扩展坞 / Hub
- 头显保持开机、屏幕亮着
- 首次连接时头显会弹 **「允许 USB 调试吗？」** → 勾选 **「始终允许」** → 确定

### 3.3 验证

```bash
cd /Users/wangguan/WorkBuddy/2026-11-20-13-08-15/tools
./g2adb.sh doctor
```

---

## 四、一键取件脚本

位置：`tools/g2adb.sh`（已 chmod +x）

```bash
cd tools

./g2adb.sh doctor          # 连接诊断（排障首选，六步全查）
./g2adb.sh diag            # 拉大帅VR 诊断文件（排障核心）
./g2adb.sh logcat 15       # 抓 15 秒 logcat 并高亮关键行
./g2adb.sh shot            # 截图
./g2adb.sh pull            # 拉整个 /sdcard + 完整 logcat
./g2adb.sh pull /sdcard/Movies   # 只拉某个目录
./g2adb.sh push 本地文件 /sdcard/Download/   # 推文件到头显
./g2adb.sh install app.apk        # 直接装 APK
./g2adb.sh wifi 192.168.1.55      # WiFi 方式连接
./g2adb.sh shell ls               # 执行任意 shell
```

所有拉取的文件都落在 `tools/g2_pull/`。

### 诊断文件在哪

Unity 版 v1.6 起会把诊断写进公共目录：

```
/sdcard/Android/data/com.wangguan.pano/files/dazhuai_diag.txt
```

这个位置 **adb 和 MTP 都能看到**，App 启动时屏幕会 Toast 出完整路径。

内容形如：

```
13:20:11  [UNITY] BOOT · 着色器:ok · 字体:ok · 贴图上限:4096
13:20:14  [UNITY] GALLERY · 84 张 · 手柄:ok · IPD=63mm · 屏90Hz
13:21:02  [UNITY] VIEW · 京都 · 贴图4096x2048 · IPD=63mm · 帧13.9/18.2ms · pose=Head
```

**排查判据**（看这三条就能定性）：

- `IPD=0mm` → **单眼渲染**，视差/距离/画质的所有努力全部作废
- `帧` 平均贴着 `13.9` / `11.1` → 锁在 72/90Hz，转头会顿
- `pose=Head` → 头追真的进来了；否则是控制器数据在冒充

---

## 五、故障排查

| 现象 | 原因 | 处置 |
|---|---|---|
| `adb devices` 完全不列出 | 线只供电 / 没开 USB 调试 | 换数据线；开调试；直连不走 Hub |
| 显示 `unauthorized` | 头显里没点授权 | 头显上点「始终允许」 |
| 显示 `offline` | USB 枚举握手卡住 | 拔插重连；重启头显；`adb kill-server && adb start-server` |
| macOS 不弹权限框 | 系统隐私设置拦了 | 系统设置 → 隐私与安全性 → 允许 USB 配件 |
| 能连但拉不到 App 私有目录 | release 包不可调试 | 正常现象；已改为写公共目录（v1.6 起） |
| `adb: command not found` | PATH 未生效 | 用绝对路径 `/usr/local/bin/adb`，或新开终端 |
| server version 不匹配 | Unity 的旧 adb 抢端口 | `adb kill-server` 后重连 |

---

## 六、两条通道的分工

| 通道 | 用途 | 依赖 |
|---|---|---|
| **USB + adb** | 拿 logcat、截图、装 APK、推文件、完整文件操作 | 数据线 + 开 USB 调试 |
| **WiFi + HTTP 回传**（上传站 8001） | App 主动把诊断推给电脑，**零操作** | 同一局域网 |
| **WiFi + adb tcpip 5555** | 不插线也能 adb | 需先用 USB 连过一次（开过调试） |

**推荐做法**：平时用 HTTP 回传（自动，不用管）；需要完整 logcat / 截图 / 装包时用 USB adb。

---

## 七、当前状态

- ✅ adb r37.0.3 已装并注册全局（`/usr/local/bin/adb`）
- ✅ `tools/g2adb.sh` 九个子命令可用
- ✅ Unity v1.6（versionCode 7）已发布，诊断文件自动落盘到公共目录
  - 下载：`http://192.168.1.21:8000/apk/DashuaiVR.apk`
- ⏳ **待上机验证**：G2 开启 USB 调试后能否被 Mac 枚举
- ❌ OpenMTP 未装（117MB / 网速 30KB/s，adb 已覆盖全部需求，优先级低）
