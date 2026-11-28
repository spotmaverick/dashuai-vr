#!/bin/bash
# ============================================================
#  抓 SurfaceFlinger 帧时序，用来对比「不同视线区域」的流畅度
#
#  用法：
#    ./scan_frames.sh start <标签>   采 20 秒，存到 tools/frames_<标签>.csv
#    ./scan_frames.sh quick <标签>   只抓一次（最近 127 帧，约 1.7 秒）
#
#  为什么要循环抓：
#    dumpsys SurfaceFlinger --latency 只返回最近 127 帧的环形缓冲。
#    单次调用最多 1.7 秒，抓不到「用户慢慢转头看一圈」的完整过程。
#    所以每 0.4 秒调一次，把时间戳合并去重，累积成一条连续时间线。
#
#  输出格式（CSV）：
#    present_ns,interval_ms
#    第一列是该帧实际上屏时间戳（纳秒），第二列是与上一帧的间隔（毫秒）
#
#  注意：本脚本只读，不改设备任何状态。
# ============================================================

set -u

ADB=$(command -v adb 2>/dev/null || echo /usr/local/bin/adb)
SF="SurfaceView - com.wangguan.pano/com.unity3d.player.UnityPlayerActivity#0"
OUTDIR="$(cd "$(dirname "$0")" && pwd)"

mode="${1:-start}"
label="${2:-default}"
out="$OUTDIR/frames_${label}.csv"

# 抓一次，输出原始三列
grab() {
    "$ADB" shell "dumpsys SurfaceFlinger --latency '$SF'" 2>/dev/null
}

case "$mode" in
    quick)
        grab > "$out.raw"
        # 跳过第一行（刷新周期），只留有有效时间戳的行
        awk -F'\t' 'NR>1 && $2+0>0 {print $2}' "$out.raw" > "$out.ts"
        echo "已抓取 $(wc -l < "$out.ts" | tr -d ' ') 帧 -> $out.ts"
        ;;

    start)
        dur="${3:-20}"
        tmp=$(mktemp)
        echo "开始采集 ${dur}s · 标签=$label"
        echo ">>> 请现在开始转头，保持匀速，覆盖你要对比的区域 <<<"

        end=$(( $(date +%s) + dur ))
        while [ "$(date +%s)" -lt "$end" ]; do
            grab | awk -F'\t' 'NR>1 && $2+0>0 {print $2}' >> "$tmp"
            sleep 0.4
        done

        # 去重 + 升序（环形缓冲会重复返回同一批帧）
        # 【必须滤掉哨兵值】dumpsys 环形缓冲里空槽返回的是 Long.MAX_VALUE
        # （9223372036854775807），它不是帧时间戳。不过滤会算出一个
        # 9.2e12 ms 的假间隔，把整条数据的统计全部毁掉 —— 第一次采集就踩到了。
        sort -n -u "$tmp" | awk '$1+0 < 9000000000000000000' > "$out.ts"
        rm -f "$tmp"

        # 算间隔。同时丢弃 >200ms 的跳变（超过 15 帧的空洞，说明中间是
        # 采集间隙而不是真实卡顿，算进去会凭空造出一个尖刺）
        awk 'NR==1{p=$1; next} {
                d=($1-p)/1000000;
                if (d>0 && d<200) printf "%s,%.2f\n", $1, d;
                p=$1
             }' "$out.ts" > "$out"

        n=$(wc -l < "$out" | tr -d ' ')
        echo "完成 · $n 帧 -> $out"
        ;;

    *)
        echo "用法: $0 {start|quick} <标签> [秒数]"
        exit 1
        ;;
esac
