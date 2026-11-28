#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
从 720yun 抓取 CUBE 全景切片并拼成六张完整面图。

720yun 的 krpano 配置里写的是：
    <cube url="%$cdnDomain91%/resource/.../%s/l3/%0v/l3_%s_%0v_%0h.jpg"/>
其中 %0v / %0h 是"补零两位、从 1 开始"的行列号，%s 是面名 f/l/r/b/u/d。

用法：
    python3 fetch_720yun.py --base <切片根目录> --level l3 --face-size 2688 --out <输出目录>
"""

import argparse
import os
import time
import urllib.request
import urllib.error
from concurrent.futures import ThreadPoolExecutor

UA = ("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) "
      "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/150.0.0.0 Safari/537.36")
REFERER = "https://www.720yun.com/"
FACES = ("f", "l", "r", "b", "u", "d")
TILE = 512


def fetch(url, out, retries=8):
    if os.path.exists(out) and os.path.getsize(out) > 0:
        return out
    last = None
    for i in range(retries):
        try:
            req = urllib.request.Request(url, headers={
                "User-Agent": UA,
                "Referer": REFERER,
                "Accept": "image/avif,image/webp,image/apng,image/*,*/*;q=0.8",
                "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
            })
            with urllib.request.urlopen(req, timeout=30) as r:
                data = r.read()
            if not data:
                raise RuntimeError("空响应")
            # CDN 有时对不存在的 key 也回 200 + XML 错误体，必须验真
            if data[:64].lstrip().startswith(b"<?xml"):
                raise urllib.error.HTTPError(url, 404, "NoSuchKey(XML body)", None, None)
            with open(out, "wb") as f:
                f.write(data)
            return out
        except urllib.error.HTTPError as e:
            # 404 **不代表文件不存在**：720yun 的 CDN 会间歇性对确实存在的切片
            # 回 NoSuchKey。必须当瞬时失败重试，否则会漏片、并把面尺寸算错。
            last = "HTTP %s" % e.code
        except Exception as e:  # noqa: BLE001
            last = str(e)
        time.sleep(0.9 * (i + 1))
    raise RuntimeError("下载失败 %s (%s)" % (url, last))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", required=True, help="切片根目录，以 /imgs 结尾")
    ap.add_argument("--level", default="l3")
    ap.add_argument("--face-size", type=int, default=2688)
    ap.add_argument("--out", required=True)
    ap.add_argument("--jobs", type=int, default=6)
    args = ap.parse_args()

    n = args.face_size // TILE + (1 if args.face_size % TILE else 0)
    tiles_dir = os.path.join(args.out, "tiles")
    os.makedirs(tiles_dir, exist_ok=True)

    jobs = []
    for face in FACES:
        for v in range(1, n + 1):
            for h in range(1, n + 1):
                url = "%s/%s/%s/%02d/%s_%s_%02d_%02d.jpg" % (
                    args.base, face, args.level, v, args.level, face, v, h)
                out = os.path.join(tiles_dir, "%s_%02d_%02d.jpg" % (face, v, h))
                jobs.append((url, out))

    print("共 %d 张切片，%d×%d 网格 × 6 面" % (len(jobs), n, n))
    ok = 0
    fail = []

    def work(j):
        nonlocal ok
        try:
            fetch(*j)
            ok += 1
        except Exception as e:  # noqa: BLE001
            fail.append((j[0], str(e)))

    t0 = time.time()
    with ThreadPoolExecutor(max_workers=args.jobs) as ex:
        list(ex.map(work, jobs))
    print("完成 %d/%d，用时 %.1fs" % (ok, len(jobs), time.time() - t0))
    if fail:
        print("失败清单：")
        for u, e in fail[:20]:
            print("  ", u, e)


if __name__ == "__main__":
    main()
