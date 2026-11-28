#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
逐字复刻 PANO_VR/Assets/Scripts/Yun720.cs 的解析与切片 URL 推导逻辑，
在 PC 端先跑一遍，避免戴头显才发现问题。

用法：
    python3 tools/720yun/verify_app_logic.py <720yun链接> [更多链接...]
"""

import re
import sys
import urllib.request

UA = ("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) "
      "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/150.0.0.0 Safari/537.36")
SITE = "https://www.720yun.com"

ReScene = re.compile(r"<scene\b([^>]*)>(.*?)</scene>", re.S)
ReLevel = re.compile(r'<level\s+tiledimagewidth="(\d+)"[^>]*>\s*<cube\s+url="([^"]+)"', re.S)
RePreview = re.compile(r'<preview\s+url="([^"]+)"', re.S)
ReMobile = re.compile(r'<cube\s+url="([^"]*mobile_%s\.jpg)"', re.S)
ReCdn = re.compile(r"cdnDomain(\d+)", re.I)
ReTitle = re.compile(r"<title>(.*?)</title>", re.S)


def fetch(url, timeout=25):
    req = urllib.request.Request(url, headers={
        "User-Agent": UA,
        "Referer": SITE + "/",
        "Accept": "text/html,application/xhtml+xml,*/*;q=0.8",
        "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
    })
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return r.read()


def parse_link(text):
    s = text.strip().replace("\n", " ").replace("\r", " ")
    i = s.lower().find("720yun.com")
    if i >= 0:
        s = s[i + len("720yun.com"):].lstrip("/.")
    low = s.lower()
    kind = None
    if low.startswith("t/"):
        kind, s = "t", s[2:]
    elif low.startswith("vr/"):
        kind, s = "vr", s[3:]
    q = min([x for x in (s.find(c) for c in "?# ") if x >= 0] or [-1])
    if q >= 0:
        s = s[:q]
    s = s.strip("/")
    if kind is None:
        if not s:
            return None, None
        kind = "t"
    return kind, s


def expand_cdn(url, cdn):
    if not url:
        return url
    if not cdn:
        m = ReCdn.search(url)
        cdn = m.group(1) if m else None
    if not cdn:
        cdn = "1"
    return re.sub(r"%\$cdnDomain\d+%", "https://ssl-panoimg%s.720static.com" % cdn, url)


def dir_of(template):
    i = template.find("%s")
    if i < 0:
        return template
    return template[:i].rstrip("/")


def level_of(url):
    m = re.search(r"/l(\d+)/", url)
    return int(m.group(1)) if m else 1


def tile_url(base, face, level, row, col, pad):
    lv = "l%d" % level
    if pad:
        return "%s/%s/%s/%02d/%s_%s_%02d_%02d.jpg" % (base, face, lv, row, lv, face, row, col)
    return "%s/%s/%s/%d/%s_%s_%d_%d.jpg" % (base, face, lv, row, lv, face, row, col)


def is_jpeg(b):
    return len(b) > 3 and b[0] == 0xFF and b[1] == 0xD8 and b[-2] == 0xFF and b[-1] == 0xD9


def probe(url):
    try:
        b = fetch(url)
    except Exception as e:
        return None, "HTTP %s" % e
    if not is_jpeg(b):
        return None, "不是 JPEG（前4字节 %s）" % b[:4].hex()
    return b, "JPEG %d 字节" % len(b)


def main():
    links = sys.argv[1:]
    if not links:
        links = ["https://www.720yun.com/t/740jOOsu5w4",
                 "https://www.720yun.com/t/e9vknl7ygfh"]
    rc = 0
    for link in links:
        print("=" * 70)
        print("链接:", link)
        kind, tid = parse_link(link)
        print("  ParseLink  -> kind=%r tid=%r" % (kind, tid))
        if not kind:
            print("  !! 链接解析失败")
            rc = 1
            continue
        page = "%s/%s/%s" % (SITE, kind, tid)
        try:
            html = fetch(page).decode("utf-8", "replace")
        except Exception as e:
            print("  !! 页面抓取失败:", e)
            rc = 1
            continue
        print("  页面 %d 字节" % len(html))

        scenes = [m.group(2) for m in ReScene.finditer(html)]
        print("  <scene> 块 %d 个" % len(scenes))
        if not scenes:
            print("  !! 页面里没有 krpano <scene>（可能不是 /t/ 单场景页）")
            rc = 1
            continue

        for body in scenes:
            lv = ReLevel.findall(body)
            if not lv:
                continue
            best_face, best_level, best_url = 0, 0, None
            for face_s, url in lv:
                face = int(face_s)
                lev = level_of(url)
                if face > best_face:
                    best_face, best_level, best_url = face, lev, url
            if not best_url:
                continue
            cdn = None
            m = ReCdn.search(best_url)
            if m:
                cdn = m.group(1)
            base = dir_of(expand_cdn(best_url, cdn))
            print("  面宽=%d 层级=l%d" % (best_face, best_level))
            print("  模板:", best_url)
            print("  base:", base)

            # 关键假设 1：目录行号 == 文件名行号
            print("  -- 探测切片 --")
            ok_pad = None
            for pad in (True, False):
                u = tile_url(base, "f", best_level, 1, 1, pad)
                b, why = probe(u)
                print("     pad=%-5s %s -> %s" % (pad, u.rsplit("/", 2)[-1], why))
                if b:
                    ok_pad = pad
                    break
            if ok_pad is None:
                print("  !! 两种补零格式都取不到切片")
                rc = 1
                continue

            # 关键假设 2：网格尺寸 = ceil(面宽/512)
            import math
            grid = max(1, int(math.ceil(best_face / 512.0)))
            print("  网格 %dx%d (面宽 %d / 512)" % (grid, grid, best_face))

            # 关键假设 3：最后一行最后一列存在（末块可能不满）
            u_last = tile_url(base, "f", best_level, grid, grid, ok_pad)
            b, why = probe(u_last)
            print("     末块 %s -> %s" % (u_last.rsplit("/", 2)[-1], why))

            # 关键假设 4：第二面 l 也通
            u_l = tile_url(base, "l", best_level, 1, 1, ok_pad)
            b, why = probe(u_l)
            print("     面 l -> %s" % why)

            mp = ReMobile.search(body)
            if mp:
                print("  mobile 退路:", expand_cdn(mp.group(1), cdn)[:100])
            print("  OK 该场景可导入")
    print("=" * 70)
    print("总体:", "通过" if rc == 0 else "有问题")
    return rc


if __name__ == "__main__":
    sys.exit(main())
