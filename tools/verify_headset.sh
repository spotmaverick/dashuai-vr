#!/usr/bin/env bash
# 头显实机一键体检：把判断「这版行不行」需要的指标一次抓齐。
#
# 用法：./tools/verify_headset.sh [秒数]
#
# 抓什么：
#   1. 诊断文件（帧时间 / 眼缓冲比例 / 轴点积 / 导入记录）
#   2. logcat 里的 GL 错误频率与引擎帧率
#   3. 头显本地全景库的落盘情况
#
# 判读标准见 .workbuddy/memory/ 下的当日日志。

set -u
PKG=com.wangguan.pano
DIR=/storage/emulated/0/Android/data/$PKG/files
DUR=${1:-20}

echo "==================== 头显状态 ===================="
adb devices -l | grep -i pico || { echo "头显未连接"; exit 1; }
adb shell "dumpsys package $PKG | grep -E 'versionName|versionCode'" | head -2

echo
echo "==================== 本地全景库 ===================="
adb shell "ls -la $DIR/pano/ 2>&1 | head -15"
echo "--- 清单里的条目数 ---"
adb shell "cat $DIR/pano/manifest.json 2>/dev/null | tr ',' '\n' | grep -c slug" || echo 0

echo
echo "==================== 指向轴设置 ===================="
echo -n "pointer_axis.txt: "; adb shell "cat $DIR/pointer_axis.txt 2>/dev/null" || echo "(不存在 = 自动校准)"

echo
echo "==================== 采集 ${DUR}s 诊断 ===================="
adb logcat -c 2>/dev/null
sleep "$DUR"

echo "--- 诊断文件尾部 ---"
adb shell "cat $DIR/dazhuai_diag.txt 2>&1 | tail -12"

echo
echo "--- GL 错误频率 ---"
N=$(adb logcat -d 2>&1 | grep -c "GL_INVALID_ENUM")
echo "$DUR 秒内 $N 条 (≈ $(echo "scale=1; $N/$DUR" | bc) 次/秒)"

echo
echo "--- 引擎帧率 ---"
adb logcat -d 2>&1 | grep -E "DIATW" | tail -4

echo
echo "==================== 关键指标判读 ===================="
adb shell "cat $DIR/dazhuai_diag.txt 2>&1" | grep -oE "眼[0-9]+x[0-9]+\([0-9.]+\)" | tail -1 | while read -r e; do
  case "$e" in
    *"(0.90)"*) echo "✅ 眼缓冲比例 0.90 —— 与 G2 4K 面板一致，穿屏根因已消";;
    *) echo "⚠️  眼缓冲 $e —— 期望 (0.90)";;
  esac
done
adb shell "cat $DIR/dazhuai_diag.txt 2>&1" | grep -oE "帧[0-9.]+/[0-9.]+ms" | tail -1 | while read -r f; do
  echo "📊 $f （平均 ≤16.7ms 即满帧）"
done
