#!/bin/bash
# ============================================================
#  PICO G2 4K  <->  Mac 文件互传工具
#
#  为什么用 adb 而不是 Android File Transfer:
#    AFT 已被 Google 于 2024 年撤下维护(最终版 3.6.0/2019),
#    单文件 4GB 上限, macOS 10.14+ 兼容性劣化, 官网已无下载。
#    adb 是 Google 仍在活跃维护的官方工具, 且能做 AFT 做不到的事:
#    抓 logcat / 装 APK / 推送到任意路径 / WiFi 无线调试。
#
#  用法:
#    ./g2adb.sh doctor          诊断连接状态(排障首选)
#    ./g2adb.sh pull [远端路径]  拉取文件到 ./g2_pull/
#    ./g2adb.sh push <本地> <远端> 推送文件到设备
#    ./g2adb.sh logcat [秒数]   抓取 logcat (默认 10 秒)
#    ./g2adb.sh shot            截图并存到 ./g2_pull/
#    ./g2adb.sh install <apk>   安装 APK
#    ./g2adb.sh wifi <IP>       WiFi 方式连接(需先 USB 连过一次)
#    ./g2adb.sh shell <命令>    执行 shell 命令
#
#  可用环境变量:
#    ANDROID_SERIAL  指定设备(多设备时避免选错)
# ============================================================

set -u

# ---------- 定位 adb ----------
# 优先级: 1) ANDROID_HOME/SDK 2) 本脚本自带的 3) PATH
find_adb() {
    local candidates=(
        "${ANDROID_HOME:-}/platform-tools/adb"
        "${ANDROID_SDK_ROOT:-}/platform-tools/adb"
        "$HOME/android-tools/platform-tools/adb"
        "$HOME/Library/Android/sdk/platform-tools/adb"
        "/usr/local/bin/adb"
        "/opt/homebrew/bin/adb"
        "$(command -v adb 2>/dev/null || true)"
    )
    for c in "${candidates[@]}"; do
        [ -x "$c" ] && { echo "$c"; return 0; }
    done
    return 1
}

ADB="$(find_adb)" || {
    echo "找不到 adb。请先安装 Android Platform-Tools:"
    echo "  curl -LO https://dl.google.com/android/repository/platform-tools_r37.0.3-darwin.zip"
    echo "  unzip -q platform-tools_r37.0.3-darwin.zip -d ~/android-tools"
    echo "  ln -sf ~/android-tools/platform-tools/adb /usr/local/bin/adb"
    exit 1
}

PKG="com.wangguan.pano"        # Unity 版大帅VR
OUT_DIR="${G2_OUT:-$PWD/g2_pull}"

# ---------- 设备选择 ----------
# 返回可用设备序列号; 多设备时优先 ANDROID_SERIAL, 其次唯一在线设备。
pick_device() {
    local devices state serials
    devices="$(timeout 15 "$ADB" devices 2>/dev/null | awk 'NR>1 && $2!="" {print $1"\t"$2}')"
    [ -z "$devices" ] && return 1

    if [ -n "${ANDROID_SERIAL:-}" ]; then
        echo "$devices" | grep -q "^${ANDROID_SERIAL}[[:space:]]" && { echo "$ANDROID_SERIAL"; return 0; }
    fi

    # 只取状态为 device / offline 的; unauthorized 单独提示
    serials="$(echo "$devices" | awk -F'\t' '$2=="device" {print $1}')"
    if [ -z "$serials" ]; then
        if echo "$devices" | grep -q 'unauthorized'; then
            echo "[!] 设备处于 unauthorized: 请在头显里确认「允许 USB 调试」授权框" >&2
        fi
        return 1
    fi

    local n
    n="$(echo "$serials" | wc -l | tr -d ' ')"
    if [ "$n" -eq 1 ]; then
        echo "$serials"
        return 0
    fi
    echo "$serials" | head -1   # 多设备取第一个, 用 ANDROID_SERIAL 可精确指定
}

need_device() {
    DEV="$(pick_device)" || {
        echo "[x] 没有可用设备。"
        echo ""
        echo "请按顺序排查(完整说明见 ./g2adb.sh doctor):"
        echo "  1. 头显里开开发者模式: 设置>通用>关于本机, 连点「软件版本号」8 次"
        echo "  2. 设置>通用>开发者, 打开右上角「USB 调试」开关"
        echo "  3. 用支持数据传输的 USB-C 线直连电脑(别用充电-only线, 别走扩展坞)"
        echo "  4. 头显里确认「允许 USB 调试」弹窗, 勾「始终允许」"
        exit 1
    }
    export ANDROID_SERIAL="$DEV"
    echo "[*] 设备: $DEV"
}

# ---------- 子命令 ----------
cmd_doctor() {
    echo "=============================================="
    echo " PICO G2 4K  连接诊断"
    echo "=============================================="
    echo "[1] adb 路径"
    echo "    $ADB"
    "$ADB" version 2>&1 | sed 's/^/    /'

    echo ""
    echo "[2] adb 服务"
    "$ADB" start-server 2>&1 | sed 's/^/    /'

    echo ""
    echo "[3] 设备列表"
    "$ADB" devices -l 2>&1 | sed 's/^/    /'

    echo ""
    echo "[4] USB 枚举 (macOS 层面)"
    if system_profiler SPUSBDataType 2>/dev/null | grep -qiE 'PICO|Android|HiSilicon|MTP|USB Debug'; then
        system_profiler SPUSBDataType 2>/dev/null | grep -iE 'PICO|Android|HiSilicon|MTP|USB Debug|Product ID|Vendor ID' | sed 's/^/    /'
    else
        echo "    [!] 未在 USB 总线上发现 PICO/Android 设备"
        echo "        - 确认线是数据线(不是仅充电)"
        echo "        - 换线 / 换 USB 口 / 直连电脑不走扩展坞"
        echo "        - 头显保持开机并解锁, 确认「允许 USB 调试」"
    fi

    echo ""
    echo "[5] 可选: WiFi 调试"
    echo "    adb connect <头显IP>:5555"
    echo "    (需先用 USB 连过一次并开过 USB 调试; 头显 IP 在 设置>通用>关于本机>网络信息)"

    echo ""
    echo "[6] 网络回传通道 (零依赖备份, 无需 USB)"
    local host="${G2_HOST:-192.168.1.21}"
    echo "    上传站: http://${host}:8001/  (设备端 App 会自动回传诊断)"
    curl -s -o /dev/null -w "    连通性: HTTP %{http_code}\n" --max-time 4 "http://${host}:8001/" 2>/dev/null || echo "    连通性: 不可达"
}

cmd_pull() {
    need_device
    local remote="${1:-/sdcard}"
    mkdir -p "$OUT_DIR"
    echo "[*] 拉取 $remote -> $OUT_DIR"
    # logcat 顺手一起带, 这是排障最常要的东西
    "$ADB" logcat -d -v time > "$OUT_DIR/logcat_full.txt" 2>/dev/null && echo "[ok] logcat -> $OUT_DIR/logcat_full.txt ($(wc -l < "$OUT_DIR/logcat_full.txt") 行)"
    if [ "$remote" = "/sdcard" ]; then
        "$ADB" pull /sdcard/. "$OUT_DIR/sdcard/" 2>&1 | tail -3
        echo "[ok] 公共存储 -> $OUT_DIR/sdcard/"
    else
        "$ADB" pull "$remote" "$OUT_DIR/" 2>&1 | tail -3
    fi
    echo ""
    echo "现在可以拖拽 $OUT_DIR 里的文件到 Mac 任意位置。"
}

# 专门拉大帅VR 的诊断文件 —— 这是我们排查黑屏/残影时最需要的东西。
# 文件在 /sdcard/Android/data/com.wangguan.pano/files/
cmd_diag() {
    need_device
    mkdir -p "$OUT_DIR"
    local remote="/sdcard/Android/data/com.wangguan.pano/files"

    echo "[*] 拉取诊断文件 <- $remote/"
    local ok=0
    for f in dazhuai_diag.txt unity_log.txt; do
        if "$ADB" pull "$remote/$f" "$OUT_DIR/$f" 2>&1 | grep -q '1 file'; then
            echo "[ok] $OUT_DIR/$f"
            ok=1
        else
            echo "[--] $f 不存在（App 可能还没启动过）"
        fi
    done

    if [ "$ok" = "1" ]; then
        echo ""
        echo "===== dazhuai_diag.txt ====="
        cat "$OUT_DIR/dazhuai_diag.txt" 2>/dev/null
        if [ -s "$OUT_DIR/unity_log.txt" ]; then
            echo ""
            echo "===== unity_log.txt (最后 30 行) ====="
            tail -30 "$OUT_DIR/unity_log.txt"
        fi
    else
        echo ""
        echo "[!] 一个都没拉到。可能原因:"
        echo "    1. App 还没启动过（诊断文件是启动时写的）"
        echo "    2. 刚卸载重装过，Android 清掉了 Android/data 目录"
        echo ""
        echo "    先启动 App 再拉。启动方式（两种都要试）:"
        echo "    A. 戴着头显，从 PICO 桌面点开「大帅VR」  ← 正确方式"
        echo "    B. ADB 直启（命令行环境下 VR 上下文缺失，可能卡住）:"
        echo "       $0 launch"
        echo ""
        echo "    看设备上到底有什么:"
        "$ADB" shell 'ls -l /sdcard/Android/data/ 2>/dev/null' 2>/dev/null | sed 's/^/    /'
    fi
}

# 启动大帅VR。用 VRSHELL 走 PICO 桌面那套流程，比直接 am start 靠谱。
cmd_launch() {
    need_device
    echo "[*] 通过 PICO vrshell 启动大帅VR"
    "$ADB" shell am force-stop com.wangguan.pano 2>/dev/null
    sleep 2
    "$ADB" shell 'am start -a pvr.intent.action.VRSHELL -n com.pvr.vrshell/.MainActivity --es packagename com.wangguan.pano' 2>&1 | tail -2
    echo "[*] 已发起。若头显没进 VR 模式会卡在初始化 —— 戴着头显点桌面图标更可靠。"
}

cmd_push() {
    need_device
    local local_file="${1:-}" remote="${2:-/sdcard/Download/}"
    [ -z "$local_file" ] && { echo "[x] 用法: $0 push <本地文件> [远端路径]"; exit 1; }
    [ -e "$local_file" ] || { echo "[x] 本地文件不存在: $local_file"; exit 1; }
    echo "[*] 推送 $local_file -> $remote"
    "$ADB" push "$local_file" "$remote" 2>&1 | tail -3
}

cmd_logcat() {
    need_device
    local secs="${1:-10}"
    mkdir -p "$OUT_DIR"
    local out="$OUT_DIR/logcat_$(date +%H%M%S).txt"
    echo "[*] 抓取 ${secs}s logcat -> $out"
    # 启动前先清空, 保证抓到的是这一段而不是历史堆积
    "$ADB" logcat -c 2>/dev/null
    timeout "$secs" "$ADB" logcat -v time > "$out" 2>&1
    echo "[ok] $(wc -l < "$out") 行 -> $out"
    echo "--- 关键行预览 ---"
    grep -iE 'Unity|Pano|PICO|pvr|AndroidRuntime|FATAL|glError|XR' "$out" 2>/dev/null | head -40 || echo "(无关键行)"
}

cmd_shot() {
    need_device
    mkdir -p "$OUT_DIR"
    local out="$OUT_DIR/screen_$(date +%H%M%S).png"
    echo "[*] 截图 -> $out"
    # 优先 exec-out screencap(不依赖 sdcard 写入权限)
    if "$ADB" exec-out screencap -p > "$out" 2>/dev/null && [ -s "$out" ]; then
        echo "[ok] $(du -h "$out" | cut -f1) -> $out"
    else
        local tmp="$OUT_DIR/_sc.png"
        "$ADB" shell screencap -p /sdcard/_sc.png 2>/dev/null && "$ADB" pull /sdcard/_sc.png "$tmp" >/dev/null 2>&1 && mv "$tmp" "$out" && echo "[ok] -> $out"
    fi
}

cmd_install() {
    need_device
    local apk="${1:-}"
    [ -z "$apk" ] && { echo "[x] 用法: $0 install <apk路径>"; exit 1; }
    [ -e "$apk" ] || { echo "[x] APK 不存在: $apk"; exit 1; }
    echo "[*] 安装 $apk"
    "$ADB" install -r -d "$apk" 2>&1 | tail -5
}

cmd_wifi() {
    local ip="${1:-}"
    [ -z "$ip" ] && { echo "[x] 用法: $0 wifi <头显IP>  例如: $0 wifi 192.168.1.55"; exit 1; }
    echo "[*] 连接 ${ip}:5555"
    "$ADB" connect "${ip}:5555" 2>&1
    sleep 2
    "$ADB" devices -l 2>&1 | sed 's/^/    /'
}

cmd_shell() {
    need_device
    "$ADB" shell "$@"
}

case "${1:-doctor}" in
    doctor)    cmd_doctor ;;
    pull)      shift; cmd_pull "$@" ;;
    push)      shift; cmd_push "$@" ;;
    diag)      shift; cmd_diag ;;
    launch)    shift; cmd_launch ;;
    logcat)    shift; cmd_logcat "$@" ;;
    shot)      shift; cmd_shot ;;
    install)   shift; cmd_install "$@" ;;
    wifi)      shift; cmd_wifi "$@" ;;
    shell)     shift; cmd_shell "$@" ;;
    *)
        echo "用法: $0 {doctor|pull|diag|launch|push|logcat|shot|install|wifi|shell}"
        echo ""
        echo "  doctor          连接诊断(排障首选)"
        echo "  pull [路径]     拉取文件到 ./g2_pull/"
        echo "  diag            拉取大帅VR 诊断文件(排障核心)"
        echo "  launch          通过 PICO vrshell 启动大帅VR"
        echo "  push <本地> <远端>  推送文件"
        echo "  logcat [秒数]   抓 logcat (默认 10 秒)"
        echo "  shot            截图"
        echo "  install <apk>   安装 APK"
        echo "  wifi <IP>       WiFi 连接"
        echo "  shell <命令>    执行 shell"
        exit 1
        ;;
esac
