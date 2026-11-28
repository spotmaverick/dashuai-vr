#!/bin/bash
# ============================================================
#  G2 实时日志监听器
#
#  用途：用户戴上头显、从桌面点开 App 的同时，在 Mac 上跑这个脚本，
#        就能看到完整的启动日志 —— 这是判断 App 有没有真正跑起来的唯一可靠办法。
#
#  为什么不能只用 adb logcat：
#    Release 构建的 Debug.Log 不进 logcat，所以 Unity 侧的 [Pano] 日志看不到。
#    但 PICO SDK 和 Android 框架层的日志是有的，足以判断 VR 运行时是否就绪。
#
#  用法:
#    ./g2watch.sh          监听并高亮关键行
#    ./g2watch.sh raw      全量原始日志
#    ./g2watch.sh diag     拉设备上的诊断文件
# ============================================================

set -u

ADB="${ADB:-/usr/local/bin/adb}"
D="${ANDROID_SERIAL:-}"
OUT_DIR="${G2_OUT:-$PWD/g2_pull}"

if [ -z "$D" ]; then
    D="$("$ADB" devices | awk 'NR>1 && $2=="device" {print $1; exit}')"
fi
[ -z "$D" ] && { echo "[x] 没有可用设备。先跑 ./g2adb.sh doctor"; exit 1; }

export ANDROID_SERIAL="$D"
mkdir -p "$OUT_DIR"
STAMP="$(date +%H%M%S)"
LOG="$OUT_DIR/watch_$STAMP.txt"

echo "=============================================="
echo " 监听设备 $D"
echo " 现在可以戴上头显，从桌面点开「${1:-大帅VR}」"
echo " 日志: $LOG"
echo " 按 Ctrl+C 停止"
echo "=============================================="

"$ADB" logcat -c 2>/dev/null
"$ADB" logcat -v time > "$LOG" 2>&1 &
LOG_PID=$!

cleanup() {
    kill "$LOG_PID" 2>/dev/null
    echo ""
    echo ""
    echo "===== 关键日志摘要 ====="
    grep -iE 'Unity|IL2CPP|stereo|PVR_|vrshell|VirtualDisplay|presentationDisplay|PicoVR|Pano|wangguan|AndroidRuntime|FATAL|Exception' "$LOG" 2>/dev/null | tail -60
    echo ""
    echo "完整日志: $LOG"
    exit 0
}
trap cleanup INT TERM

# 实时高亮
if [ "${1:-}" != "raw" ]; then
    tail -f "$LOG" | grep --line-buffered -iE 'Unity|IL2CPP|stereo|PVR_|vrshell|VirtualDisplay|PicoVR|Pano|wangguan|FATAL|Exception|Surface'
fi
