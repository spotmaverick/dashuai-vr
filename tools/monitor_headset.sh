#!/bin/bash
# 头显实机监控：持续把 logcat 和诊断文件抓到本机，方便边测边看。
# 用法：./monitor_headset.sh [秒数]
D=/tmp/pano_live
DUR=${1:-900}
mkdir -p "$D"
rm -f "$D"/logcat.txt "$D"/diag.txt

adb logcat -c 2>/dev/null
adb logcat -v time > "$D/logcat.txt" 2>&1 &
LP=$!

trap 'kill $LP 2>/dev/null' EXIT INT TERM

echo "监控启动 ${DUR}s → $D"
END=$(( $(date +%s) + DUR ))
while [ "$(date +%s)" -lt "$END" ]; do
    adb shell "cat /storage/emulated/0/Android/data/com.wangguan.pano/files/dazhuai_diag.txt" > "$D/diag.txt" 2>/dev/null
    sleep 4
done
echo "监控结束"
