#!/bin/bash
# 编译剪贴板 Java 插件
#
# 为什么要有这个脚本：PanoClip.java 里的取值逻辑必须待在 Java 侧
# （Unity 2020.3 的 Call<string> 碰到 CharSequence 返回值会直接把进程打崩，
#  详见源码里的注释）。改完 .java 后跑这个脚本重新生成 jar 即可。
#
# 用的是 Unity 自带的 JDK 和 Android SDK —— 不要用系统的，
# 系统那个是 stub（没有真正的 JRE），跑不起来。
set -e

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
UNITY="/Applications/Unity/Hub/Editor/2020.3.49f1c1/Unity.app"
AND="$UNITY/../PlaybackEngines/AndroidPlayer"

JDK="$AND/OpenJDK/bin"
SDK="$AND/SDK/platforms/android-30/android.jar"
SRC="$ROOT/tools/android/PanoClip.java"
OUT="$ROOT/PANO_VR/Assets/Plugins/Android/PanoClip.jar"
TMP="/tmp/pano_clip_build"

if [ ! -f "$JDK/javac" ]; then
  echo "找不到 Unity 自带的 JDK：$JDK/javac"
  echo "Unity 的 Android 模块可能没装（Unity Hub → Install Module → Android Build Support）"
  exit 1
fi
if [ ! -f "$SDK" ]; then
  echo "找不到 android.jar：$SDK"
  exit 1
fi

rm -rf "$TMP"
mkdir -p "$TMP"

echo "编译 PanoClip.java ..."
"$JDK/javac" -source 1.8 -target 1.8 -bootclasspath "$SDK" -classpath "$SDK" \
            -d "$TMP" "$SRC"

mkdir -p "$(dirname "$OUT")"
"$JDK/jar" cf "$OUT" -C "$TMP" .

echo "完成 → $OUT"
"$JDK/jar" tf "$OUT" | grep class
