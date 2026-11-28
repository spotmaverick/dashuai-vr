#!/usr/bin/env python3
"""把打包好的 APK 发布到局域网页面（192.168.1.21:8000），头显浏览器直接下载安装。

G2 的 USB 口完全不枚举，没有 adb，装机只能走局域网 HTTP 侧载：
  1. 本机跑着 server.py（8000）
  2. 头显浏览器打开 http://192.168.1.21:8000/apk/
  3. 点下载 -> 通知栏/文件管理器点安装

用法：
  python3 tools/publish_apk.py Build/PANO.apk
"""
import argparse
import os
import re
import shutil
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
BASE = os.path.dirname(os.path.dirname(HERE))      # 工程外层 = 网页服务的根
DEST = os.path.join(BASE, "app", "apk")
IP = "192.168.1.21"
PORT = 8000

APK_NAME = "DashuaiVR.apk"

PAGE = """<!doctype html>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>大帅VR · 安装包</title>
<style>
  body{{margin:0;min-height:100vh;background:radial-gradient(120% 90% at 50% 30%,#0e1a14,#050807 70%);
       color:#eef2ea;font:16px/1.7 -apple-system,"PingFang SC","Microsoft YaHei",sans-serif;
       display:flex;align-items:center;justify-content:center;padding:28px}}
  .card{{max-width:540px;width:100%;background:rgba(10,16,13,.86);border:1px solid rgba(238,242,234,.13);
        border-radius:4px;padding:34px 32px;box-shadow:0 40px 90px -40px #000}}
  h1{{font-size:25px;font-weight:400;letter-spacing:.14em;margin:0 0 6px}}
  h1 span{{color:#c9a96a}}
  .sub{{color:#8f9a92;font-size:10px;letter-spacing:.3em;margin:0 0 24px}}
  a.dl{{display:block;text-align:center;background:#8c6f3c;color:#0d100c;text-decoration:none;
       font-weight:600;padding:17px;border-radius:3px;letter-spacing:.22em;font-size:14px}}
  a.dl:active{{background:#a5854a}}
  .meta{{color:#7b8a80;font-size:12px;margin-top:14px;line-height:1.9}}
  ol{{color:#b9c4b2;font-size:12.5px;line-height:2;padding-left:18px;margin:18px 0 0}}
  .ops{{border-top:1px solid rgba(238,242,234,.1);margin-top:22px;padding-top:16px;
        color:#8f9a92;font-size:12px;line-height:2}}
  .ops b{{color:#c9a96a;font-weight:500}}
  .back{{display:inline-block;margin-top:20px;color:#c9a96a;font-size:12px;text-decoration:none;letter-spacing:.1em}}
</style>
<div class="card">
  <h1>大帅<span>VR</span></h1>
  <p class="sub">PANO 360 · PICO G2 4K · v{ver}（versionCode {code}）</p>
  <a class="dl" href="./{apk}" download>下载安装包 {size}</a>
  <p class="meta">原生 VR 应用（不是浏览器）· 3DoF · 更新于 {time}</p>
  <ol>
    <li>下载完成后，从通知栏或文件管理器点安装</li>
    <li>如提示「未知来源」，允许本次安装</li>
    <li>包名 <code>com.wangguan.pano</code> 不变，versionCode 递增，可直接覆盖旧版</li>
    <li>装好后在「应用」里打开</li>
  </ol>
  <div class="ops">
    <b>720yun 作品</b>：画廊里点「＋ 添加 720yun 链接」，把手机上复制的链接从剪贴板粘进来<br>
    （或手输 11 位作品 ID）。头显自己直连外网抓切片、转等距柱状、存到本机，不经电脑。<br>
    <b>批量</b>：「⇩ 全部下载到头显」把服务器上的图存进头显，之后离线也能看。<br>
    <b>选图</b>：用手柄指着卡片，<b>扳机</b> 打开（触摸板 ←→↑↓ 也能选）<br>
    <b>看的时候</b>：整屏只有全景，没有工具条和光标<br>
    <b>←→</b> 上一张 / 下一张　<b>触摸板按下</b> 切画质（8K / 12K / 16K）　<b>菜单键</b> 回列表<br>
    图从 <code>http://{ip}:{port}/pano/assets/</code> 现取，电脑上的服务要开着。
  </div>
</div>
"""



AAPT2_CANDIDATES = [
    "/Applications/Unity/Hub/Editor/2020.3.49f1c1/PlaybackEngines/AndroidPlayer/SDK/build-tools/30.0.2/aapt2",
]


def apk_version(apk):
    """从 APK 里读 versionName / versionCode。

    下载页上写死版本号是这个脚本最早的坑：包一出新版，页面还挂着旧的
    「v1.4」，头显上装完根本不知道装的是哪一版。这里直接问 aapt2。
    """
    name, code = "?", "?"
    for tool in AAPT2_CANDIDATES + ["aapt2", "aapt"]:
        path = tool if os.path.isabs(tool) else shutil.which(tool)
        if not path or not os.path.exists(path):
            continue
        try:
            out = subprocess.run([path, "dump", "badging", apk],
                                 capture_output=True, text=True, timeout=60).stdout
        except Exception:
            continue
        m = re.search(r"versionName='([^']+)'", out)
        c = re.search(r"versionCode='(\d+)'", out)
        if m:
            name = m.group(1)
        if c:
            code = c.group(1)
        if name != "?":
            break
    return name, code


def human(n):
    return "%.1f MB" % (n / 1048576.0)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("apk")
    args = ap.parse_args()

    src = os.path.abspath(args.apk)
    if not os.path.isfile(src):
        print("找不到 APK：%s" % src, file=sys.stderr)
        return 2

    os.makedirs(DEST, exist_ok=True)
    dst = os.path.join(DEST, APK_NAME)
    if os.path.realpath(src) != os.path.realpath(dst):
        shutil.copyfile(src, dst)

    ver, code = apk_version(dst)
    html = PAGE.format(apk=APK_NAME, size=human(os.path.getsize(dst)),
                       time=time.strftime("%Y-%m-%d %H:%M"), ip=IP, port=PORT,
                       ver=ver, code=code)
    for name in ("index.html", "download.html"):
        with open(os.path.join(DEST, name), "w", encoding="utf-8") as f:
            f.write(html)

    print("APK 已发布：http://%s:%d/apk/ （%s，%s）"
          % (IP, PORT, APK_NAME, human(os.path.getsize(dst))))
    return 0


if __name__ == "__main__":
    sys.exit(main())
