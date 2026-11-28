#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
把 720yun 的 CUBE 切片拼成六张面图，再转成等距柱状（equirectangular）全景图。

cube -> equirect 用标准 OpenGL cubemap 约定。输出按行条带处理：
一颗 6400 的立方体面转出来是 25600×12800，整幅 float32 中间量要 3.9 GB，
分条带算才能把峰值压到 2 GB 以内。

用法：
    python3 cube2equirect.py --tiles /tmp/x/tiles --face-size 6400 \
        --out /tmp/x --width 25600 --height 12800
"""

import argparse
import os
import numpy as np
from PIL import Image

Image.MAX_IMAGE_PIXELS = None          # 25600×12800 会被当成"解压炸弹"，手动放行

FACES = ("f", "l", "r", "b", "u", "d")
TILE = 512


def assemble(tiles_dir, face_size, out_dir):
    """拼六个面，逐面落盘。最后一格可能不满 512，按实际尺寸贴。"""
    n = face_size // TILE + (1 if face_size % TILE else 0)
    os.makedirs(out_dir, exist_ok=True)
    paths = {}
    for face in FACES:
        canvas = Image.new("RGB", (face_size, face_size))
        for v in range(1, n + 1):
            for h in range(1, n + 1):
                p = os.path.join(tiles_dir, "%s_%02d_%02d.jpg" % (face, v, h))
                if not os.path.exists(p):
                    raise SystemExit("缺切片 " + p)
                canvas.paste(Image.open(p).convert("RGB"), ((h - 1) * TILE, (v - 1) * TILE))
        dst = os.path.join(out_dir, "face_%s.jpg" % face)
        canvas.save(dst, quality=96)
        canvas.close()
        paths[face] = dst
        print("拼好 %-2s %s" % (face, dst))
    return paths


def cube_to_equirect(face_paths, width, height, strip=256):
    """条带式 cube->equirect。返回 uint8 的 HxWx3 数组。"""
    w, h = width, height
    arr = {k: np.asarray(Image.open(p).convert("RGB"), dtype=np.uint8)
           for k, p in face_paths.items()}
    S = arr["f"].shape[0]

    out = np.empty((h, w, 3), dtype=np.uint8)

    lon = ((np.arange(w, dtype=np.float64) + 0.5) / w * (2 * np.pi) - np.pi)[None, :]
    # 只开一条条带的缓冲，整幅 float32 要 3.9 GB，直接 OOM
    inv = np.empty((min(strip, h), w, 3), dtype=np.float32)

    for y0 in range(0, h, strip):
        y1 = min(y0 + strip, h)
        lat = np.pi / 2 - (np.arange(y0, y1, dtype=np.float64) + 0.5) / h * np.pi
        LAT = lat[:, None]

        cl = np.cos(LAT)
        x = cl * np.sin(lon)
        y = np.sin(LAT) * np.ones_like(lon)
        z = cl * np.cos(lon)

        ax, ay, az = np.abs(x), np.abs(y), np.abs(z)

        # 主轴向 -> 面   0 f, 1 l, 2 r, 3 b, 4 u, 5 d
        face_idx = np.zeros((y1 - y0, w), dtype=np.int8)
        m = (az >= ax) & (az >= ay)
        face_idx[m & (z > 0)] = 0
        face_idx[m & (z <= 0)] = 3
        mx = (ax > az) & (ax >= ay)
        face_idx[mx & (x > 0)] = 2
        face_idx[mx & (x <= 0)] = 1
        my = ~m & ~mx
        face_idx[my & (y > 0)] = 4
        face_idx[my & (y <= 0)] = 5

        sc = np.zeros_like(x)
        tc = np.zeros_like(x)
        ma = np.ones_like(x)

        def put(mask, a, b, c):
            sc[mask] = a[mask]
            tc[mask] = b[mask]
            ma[mask] = c[mask]

        put(face_idx == 0, x, -y, z)
        put(face_idx == 3, -x, -y, -z)
        put(face_idx == 2, -z, -y, x)
        put(face_idx == 1, z, -y, -x)
        put(face_idx == 4, x, z, y)
        put(face_idx == 5, x, -z, -y)

        px = np.clip((sc / ma + 1.0) * 0.5 * S - 0.5, 0, S - 1.001)
        py = np.clip((tc / ma + 1.0) * 0.5 * S - 0.5, 0, S - 1.001)
        ix0 = np.floor(px).astype(np.int32)
        iy0 = np.floor(py).astype(np.int32)
        ix1 = np.minimum(ix0 + 1, S - 1)
        iy1 = np.minimum(iy0 + 1, S - 1)
        fx = (px - ix0)[..., None].astype(np.float32)
        fy = (py - iy0)[..., None].astype(np.float32)

        band = inv[:y1 - y0]
        for fi, name in enumerate(FACES):
            msk = face_idx == fi
            if not msk.any():
                continue
            a = arr[name]
            tl = a[iy0[msk], ix0[msk]].astype(np.float32)
            tr = a[iy0[msk], ix1[msk]].astype(np.float32)
            bl = a[iy1[msk], ix0[msk]].astype(np.float32)
            br = a[iy1[msk], ix1[msk]].astype(np.float32)
            gx = fx[msk]
            gy = fy[msk]
            band[msk] = (tl * (1 - gx) + tr * gx) * (1 - gy) + (bl * (1 - gx) + br * gx) * gy

        out[y0:y1] = np.clip(band, 0, 255).astype(np.uint8)
        del band, x, y, z, face_idx, sc, tc, ma, px, py
        print("  行 %5d ~ %5d" % (y0, y1), end="\r", flush=True)

    print()
    return out


def seam_score(arr):
    """左右接缝处的水平梯度均值 / 全图平均水平梯度。1.0 附近说明缝合自然。"""
    a = arr.astype(np.float32)
    gap = np.abs(a[:, 0] - a[:, -1]).mean()
    inner = np.abs(a[:, 1:] - a[:, :-1]).mean()
    return gap, inner, gap / max(inner, 1e-6)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--tiles")
    ap.add_argument("--faces", help="整面图路径，按 f,l,r,b,u,d 顺序逗号分隔；给了就不拼切片")
    ap.add_argument("--face-size", type=int, default=2688)
    ap.add_argument("--out", required=True)
    ap.add_argument("--width", type=int, default=6144)
    ap.add_argument("--height", type=int, default=3072)
    ap.add_argument("--quality", type=int, default=90)
    ap.add_argument("--strip", type=int, default=256)
    ap.add_argument("--keep-faces", action="store_true")
    args = ap.parse_args()

    if args.faces:
        fl = [x.strip() for x in args.faces.split(",") if x.strip()]
        if len(fl) != 6:
            ap.error("--faces 需要正好 6 个路径")
        paths = dict(zip(FACES, fl))
        for k, v in paths.items():
            if not os.path.exists(v):
                ap.error("面图不存在：%s" % v)
    else:
        if not args.tiles:
            ap.error("--tiles 与 --faces 至少给一个")
        paths = assemble(args.tiles, args.face_size, args.out)
    print("生成等距柱状 %d×%d ..." % (args.width, args.height))
    eq = cube_to_equirect(paths, args.width, args.height, args.strip)

    gap, inner, ratio = seam_score(eq[:, ::4])
    print("接缝误差 %.2f  全图平均 %.2f  比值 %.3f" % (gap, inner, ratio))

    dst = os.path.join(args.out, "equirect_%dx%d.jpg" % (args.width, args.height))
    Image.fromarray(eq).save(dst, quality=args.quality, subsampling=0, optimize=True)
    print("输出 %s  (%.1f MB)" % (dst, os.path.getsize(dst) / 1048576.0))


if __name__ == "__main__":
    main()
