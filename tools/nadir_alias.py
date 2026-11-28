#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
用真实 16K 原图，离线仿真「看赤道 vs 看地面」两种视线下，
每个屏幕像素实际采到的纹理足迹，量化 aliasing（锯齿/闪烁）强度。

为什么要这个脚本：
  头显实测两组帧时间完全相同（都是 13.37ms / 0 帧超标），
  所以「顿挫」不可能是掉帧。只能是画面本身在抖 ——
  而无 mip 采样下，画面抖动唯一来源是**纹理足迹超过一个纹素**，
  即采样点在不同帧落到不同的纹素上（temporal aliasing）。
  这个量可以在 PC 上精确复算，不需要头显。

模型（和 Pano360.shader + Viewer.SphereMesh 一致）：
  1. 视线方向 pitch/yaw → 球面上的方向向量 d
  2. d → 等距柱状 uv：u = atan2(x,z)/2π + 0.5, v = asin(y)/π + 0.5
  3. 屏幕 1920×1920、fov 101° → 每像素一个方向
  4. 把 uv 邻域投到纹理空间，算 uv 在屏幕空间的最大变化率（texel/px）
  5. 用「点采样 vs 16×16 超采样」的差异衡量 aliasing 能量

现在把全部工作一次做完。
"""
import numpy as np
from PIL import Image

Image.MAX_IMAGE_PIXELS = None

TEXW, TEXH = 16384, 8192
EYE_W, EYE_H = 1920, 1920
FOV = 101.0


def screen_rays(pitch_deg, yaw_deg):
    """返回每个屏幕像素的方向向量 (H,W,3)，已归一化。"""
    tanv = np.tan(np.radians(FOV) / 2.0)
    aspect = EYE_W / EYE_H
    xs = (np.arange(EYE_W) + 0.5) / EYE_W * 2.0 - 1.0
    ys = (np.arange(EYE_H) + 0.5) / EYE_H * 2.0 - 1.0
    X, Y = np.meshgrid(xs * tanv * aspect, -ys * tanv)

    # 相机本地：+Z 前、+X 右、+Y 上
    d = np.stack([X, Y, np.ones_like(X)], axis=-1)

    # 先俯仰（绕 X），再偏航（绕 Y）
    p = np.radians(pitch_deg)
    cp, sp = np.cos(p), np.sin(p)
    y1 = d[..., 1] * cp - d[..., 2] * sp
    z1 = d[..., 1] * sp + d[..., 2] * cp
    d = np.stack([d[..., 0], y1, z1], axis=-1)

    yy = np.radians(yaw_deg)
    cy, sy = np.cos(yy), np.sin(yy)
    x2 = d[..., 0] * cy + d[..., 2] * sy
    z2 = -d[..., 0] * sy + d[..., 2] * cy
    d = np.stack([x2, d[..., 1], z2], axis=-1)

    d /= np.linalg.norm(d, axis=-1, keepdims=True)
    return d


def dir_to_uv(d):
    x, y, z = d[..., 0], d[..., 1], d[..., 2]
    u = np.arctan2(x, z) / (2 * np.pi) + 0.5
    v = np.arcsin(np.clip(y, -1, 1)) / np.pi + 0.5
    return u, v


def texel_per_px(u, v):
    """uv 在屏幕空间的最大变化率，换算成 texel/px。"""
    # 屏幕方向的一阶差分（像素步长）
    du_dx = np.gradient(u, axis=1)
    dv_dx = np.gradient(v, axis=1)
    du_dy = np.gradient(u, axis=0)
    dv_dy = np.gradient(v, axis=0)

    # ★ 经度环绕：u 从 1 跳回 0 处差分会得到一个巨大的假值，
    #   把跳变行/列置为邻行的中位数（接缝本身不在本次测量区域内）
    for arr in (du_dx, du_dy):
        bad = np.abs(arr) > 0.5
        if bad.any():
            arr[bad] = np.median(arr[~bad]) if (~bad).any() else 0.0

    # texel/px：u 方向 1.0 对应 TEXW 个纹素，v 方向 1.0 对应 TEXH 个
    th = np.sqrt((du_dx * TEXW) ** 2 + (dv_dx * TEXH) ** 2)
    tv = np.sqrt((du_dy * TEXW) ** 2 + (dv_dy * TEXH) ** 2)
    return np.maximum(th, tv)


def sample_bilinear(tex, u, v):
    """模拟无 mip、双线性采样（= FilterMode.Bilinear, mipmapCount=1）。"""
    h, w, _ = tex.shape
    x = np.clip(u, 0.0, 1.0) * (w - 1)
    y = np.clip(v, 0.0, 1.0) * (h - 1)
    x0 = np.floor(x).astype(np.int32)
    y0 = np.floor(y).astype(np.int32)
    x1 = np.minimum(x0 + 1, w - 1)
    y1 = np.minimum(y0 + 1, h - 1)
    fx = (x - x0)[..., None]
    fy = (y - y0)[..., None]
    c00 = tex[y0, x0]
    c10 = tex[y0, x1]
    c01 = tex[y1, x0]
    c11 = tex[y1, x1]
    top = c00 * (1 - fx) + c10 * fx
    bot = c01 * (1 - fx) + c11 * fx
    return top * (1 - fy) + bot * fy


def analyze(tex, pitch, yaw, label):
    d = screen_rays(pitch, yaw)
    u, v = dir_to_uv(d)

    tp = texel_per_px(u, v)
    # 只统计画面中心 60%，避开边缘的极端投影
    h, w = tp.shape
    cy0, cy1 = int(h * 0.2), int(h * 0.8)
    cx0, cx1 = int(w * 0.2), int(w * 0.8)
    c = tp[cy0:cy1, cx0:cx1]

    # 超采样参考：把 uv 在 ±0.5px 邻域抖动 4×4 取平均
    acc = None
    for oy in (-0.375, -0.125, 0.125, 0.375):
        for ox in (-0.375, -0.125, 0.125, 0.375):
            # 用有限差分把像素偏移换成 uv 偏移
            dux = np.gradient(u, axis=1) * ox
            dvy = np.gradient(v, axis=0) * oy
            s = sample_bilinear(tex, u + dux, v + dvy)
            acc = s if acc is None else acc + s
    ref = acc / 16.0
    point = sample_bilinear(tex, u, v)

    # aliasing 能量：点采样与超采样参考的均方差（0~255 尺度）
    err = np.abs(point - ref).mean(axis=-1)
    ec = err[cy0:cy1, cx0:cx1]

    print(f"=== {label}  (pitch={pitch}°, yaw={yaw}°) ===")
    print(f"  纹理足迹 texel/px : 中位 {np.median(c):6.2f}  P95 {np.percentile(c,95):6.2f}  最大 {c.max():7.2f}")
    print(f"  aliasing 误差     : 均值 {ec.mean():6.2f}  P95 {np.percentile(ec,95):6.2f}  最大 {ec.max():7.2f}  (/255)")
    print()
    return np.median(c), np.percentile(c, 95), ec.mean(), np.percentile(ec, 95)


def main():
    print("读取 16K 原图…")
    im = Image.open("yading_16k.jpg").convert("RGB")
    tex = np.asarray(im, dtype=np.float32)
    print(f"纹理 {tex.shape}\n")
    print(f"屏幕 {EYE_W}×{EYE_H} · fov {FOV}° · 无 mip · 双线性\n")

    cases = [
        ("地平线（赤道方向）", 0, 0),
        ("地平线下 30°", -30, 0),
        ("地平线下 60°", -60, 0),
        ("地平线下 75°", -75, 0),
        ("正看地面（天底）", -89, 0),
    ]
    out = []
    for label, p, y in cases:
        out.append(analyze(tex, p, y, label))

    print("=" * 62)
    print("汇总：")
    print(f"{'视线':<20}{'足迹中位':>10}{'足迹P95':>10}{'误差均值':>10}{'误差P95':>10}")
    for (label, p, y), r in zip(cases, out):
        print(f"{label:<20}{r[0]:>10.2f}{r[1]:>10.2f}{r[2]:>10.2f}{r[3]:>10.2f}")


if __name__ == "__main__":
    main()
