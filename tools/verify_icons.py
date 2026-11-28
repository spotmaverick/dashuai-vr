#!/usr/bin/env python3
"""UiIcon 形状离线复算 + 导出预览图。

目的：UiIcon.cs 里的形状判定是纯数学，可以在这里逐字重写一遍，
     用同样的 4×4 超采样光栅化，导出成 PNG 直接看形状对不对。
     真机上图标是一堆像素点，出了问题只能靠猜 —— 这张图是唯一的对照物。

用法：python3 tools/verify_icons.py
输出：/tmp/pano_icons_preview.png（圆点 / 垃圾桶 / 圆环 / 进度弧阶梯）
"""

import math
import os
import struct
import zlib

SIZE = 64
SS = 4            # 超采样数，与 UiIcon.SS 一致


# ---------------------------------------------------------------- 形状（与 C# 逐字对应）

def in_circle(u, v):
    dx, dy = u - 0.5, v - 0.5
    return dx * dx + dy * dy <= 0.47 ** 2


def in_ring(u, v):
    dx, dy = u - 0.5, v - 0.5
    d2 = dx * dx + dy * dy
    return d2 <= 0.47 ** 2 and d2 >= 0.34 ** 2


def in_trash(u, v):
    if 0.80 <= v <= 0.93 and 0.38 <= u <= 0.62:
        return True
    if 0.70 <= v < 0.80 and 0.14 <= u <= 0.86:
        return True
    if 0.09 <= v < 0.70:
        t = (0.70 - v) / 0.61
        half = 0.345 + (0.275 - 0.345) * t
        if u < 0.5 - half or u > 0.5 + half:
            return False
        for i in range(3):
            cx = 0.5 + (i - 1) * 0.145
            if abs(u - cx) < 0.026 and 0.19 < v < 0.62:
                return False
        return True
    return False


# ---------------------------------------------------------------- 光栅化

def raster(inside, pct=None):
    """返回 SIZE×SIZE 的 alpha 列表，0..255，行序从下往上（与 Unity 一致）。"""
    step = 1.0 / (SIZE * SS)
    sweep = None if pct is None else max(0.0, min(1.0, pct)) * math.pi * 2
    out = []
    for y in range(SIZE):
        row = []
        for x in range(SIZE):
            hit = 0
            for sy in range(SS):
                for sx in range(SS):
                    u = (x * SS + sx + 0.5) * step
                    v = (y * SS + sy + 0.5) * step
                    if not inside(u, v):
                        continue
                    if sweep is None:
                        hit += 1
                    else:
                        dx, dy = u - 0.5, v - 0.5
                        ang = math.atan2(dx, dy)
                        if ang < 0:
                            ang += math.pi * 2
                        if ang <= sweep:
                            hit += 1
            row.append(hit * 255 // (SS * SS))
        out.append(row)
    return out


# ---------------------------------------------------------------- PNG 写出（无第三方依赖）

def write_png(path, width, height, rgb_rows):
    raw = b"".join(b"\x00" + bytes(r) for r in rgb_rows)

    def chunk(tag, data):
        c = tag + data
        return struct.pack(">I", len(data)) + c + struct.pack(">I", zlib.crc32(c) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n"
    png += chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, 9))
    png += chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


def main():
    print("光栅化图标（%dx%d，%dx%d 超采样）…" % (SIZE, SIZE, SS, SS))

    dot = raster(in_circle)
    trash = raster(in_trash)
    ring = raster(in_ring)
    arcs = [raster(in_ring, i / 8.0) for i in range(0, 9)]   # 0%,12.5%,…,100%

    # ---- 断言
    fails = []

    def coverage(mask):
        return sum(mask[y][x] for y in range(SIZE) for x in range(SIZE)) / (SIZE * SIZE * 255.0)

    c_dot = coverage(dot)
    theory = math.pi * 0.47 ** 2
    print("圆点覆盖度 %.4f（理论 π·0.47² = %.4f）" % (c_dot, theory))
    if abs(c_dot - theory) > 0.02:
        fails.append("圆点覆盖度偏离理论值")

    c_ring = coverage(ring)
    theory_ring = math.pi * (0.47 ** 2 - 0.34 ** 2)
    print("圆环覆盖度 %.4f（理论 %.4f）" % (c_ring, theory_ring))
    if abs(c_ring - theory_ring) > 0.02:
        fails.append("圆环覆盖度偏离理论值")

    c_trash = coverage(trash)
    print("垃圾桶覆盖度 %.4f" % c_trash)
    if not (0.25 < c_trash < 0.50):
        fails.append("垃圾桶覆盖度异常（%.3f），形状可能画错了" % c_trash)

    # 进度弧必须单调递增，且 0% 为空、100% 等于整环
    covs = [coverage(a) for a in arcs]
    print("进度弧覆盖度：", " ".join("%.3f" % c for c in covs))
    if covs[0] > 0.001:
        fails.append("0%% 弧不为空")
    if abs(covs[-1] - c_ring) > 0.01:
        fails.append("100%% 弧与整环不等")
    for i in range(1, len(covs)):
        if covs[i] < covs[i - 1] - 1e-6:
            fails.append("弧覆盖度非单调（i=%d）" % i)
            break

    # 垃圾桶的提手与桶身必须连通（不能断成两块）—— 用简单洪水填充数连通块
    def components(mask, thr=128):
        seen = [[False] * SIZE for _ in range(SIZE)]
        n = 0
        for y0 in range(SIZE):
            for x0 in range(SIZE):
                if mask[y0][x0] < thr or seen[y0][x0]:
                    continue
                n += 1
                stack = [(x0, y0)]
                seen[y0][x0] = True
                while stack:
                    x, y = stack.pop()
                    for dx, dy in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                        nx, ny = x + dx, y + dy
                        if 0 <= nx < SIZE and 0 <= ny < SIZE and not seen[ny][nx] and mask[ny][nx] >= thr:
                            seen[ny][nx] = True
                            stack.append((nx, ny))
        return n

    n_comp = components(trash)
    print("垃圾桶连通块数 = %d（应为 1：提手与桶身相连）" % n_comp)
    if n_comp != 1:
        fails.append("垃圾桶断成 %d 块" % n_comp)

    # ---- 导出预览：一排图，白底、深色图标
    tiles = [("点", dot), ("桶", trash), ("环", ring)] + \
            [("%d%%" % round(i / 8.0 * 100), arcs[i]) for i in range(0, 9)]
    gap = 8
    W = len(tiles) * (SIZE + gap) + gap
    H = SIZE + gap * 2
    rows = []
    for y in range(H - 1, -1, -1):          # PNG 从上往下写，先翻回 Unity 行序
        row = []
        for _ in range(W):
            row.extend((24, 26, 24))        # 底色：深绿黑，与 App 的 Ui.Ink 接近
        for ti, (_, mask) in enumerate(tiles):
            ty = y - gap
            if 0 <= ty < SIZE:
                for x in range(SIZE):
                    a = mask[ty][x] / 255.0
                    px = gap + ti * (SIZE + gap) + x
                    # 图标用亮纸白，底色是深绿黑 —— 对比明显，形状一眼可辨
                    base = (24 + int((216 - 24) * a),
                            26 + int((226 - 26) * a),
                            24 + int((210 - 24) * a))
                    row[px * 3:px * 3 + 3] = base
        rows.append(row)

    out = "/tmp/pano_icons_preview.png"
    write_png(out, W, H, rows)
    print("\n预览图 → %s（%dx%d）" % (out, W, H))

    if fails:
        print("\n失败 %d 项：" % len(fails))
        for f in fails:
            print("  ✗", f)
        return 1
    print("\n全部通过。")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
