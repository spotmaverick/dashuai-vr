#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
终极验证：模拟头部「微小抖动」时，画面在两个相邻帧之间变得有多不一样。

为什么这才是对的测法：
  上一版我测「点采样 vs 超采样参考」的差值，那是**空间**混叠，
  它回答不了「为什么帧率满 75 却感觉顿」。

  用户的真实体验是：帧没掉，但画面在**抖**。
  VR 里转头时，每秒 75 帧里每帧的视线都略有不同（3DoF 有细微预测误差 + 手抖）。
  如果某个区域相邻帧的画面差异特别大，大脑读到的就是「画面在爬/在抖」，
  主观上就是顿挫 —— 而帧时间完全正常。

  这个量叫 temporal instability。可以直接算：
    取视线 (pitch, yaw) 和 (pitch+δ, yaw) 两个相邻姿态，
    分别用无 mip 双线性采样得到两幅图，
    算两幅图逐像素差值的分布。

  δ 取 1 个像素对应的角度（约 0.05°），模拟最小可感知的转头抖动。

  关键：如果天底区域的 temporal instability 显著高于地平线，
  那就精确定位了「低头看地面顿挫」的物理原因。
"""
import numpy as np
from PIL import Image

Image.MAX_IMAGE_PIXELS = None

TEXW, TEXH = 16384, 8192
EYE_W, EYE_H = 1920, 1920
FOV = 101.0

# 每像素的角度（度）
DEG_PER_PX = FOV / EYE_W


def screen_rays(pitch_deg, yaw_deg):
    tanv = np.tan(np.radians(FOV) / 2.0)
    aspect = EYE_W / EYE_H
    xs = (np.arange(EYE_W) + 0.5) / EYE_W * 2.0 - 1.0
    ys = (np.arange(EYE_H) + 0.5) / EYE_H * 2.0 - 1.0
    X, Y = np.meshgrid(xs * tanv * aspect, -ys * tanv)
    d = np.stack([X, Y, np.ones_like(X)], axis=-1)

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


def sample(tex, u, v):
    h, w, _ = tex.shape
    x = np.clip(u, 0.0, 1.0) * (w - 1)
    y = np.clip(v, 0.0, 1.0) * (h - 1)
    x0 = np.floor(x).astype(np.int32); x1 = np.minimum(x0 + 1, w - 1)
    y0 = np.floor(y).astype(np.int32); y1 = np.minimum(y0 + 1, h - 1)
    fx = (x - x0)[..., None]; fy = (y - y0)[..., None]
    return ((tex[y0, x0] * (1 - fx) + tex[y0, x1] * fx) * (1 - fy)
            + (tex[y1, x0] * (1 - fx) + tex[y1, x1] * fx) * fy)


def temporal(pitch, yaw, tex, delta_px=1.0):
    """视线偏移 delta_px 个像素后，画面变化量。"""
    dA = screen_rays(pitch, yaw)
    uA, vA = dir_to_uv(dA)
    A = sample(tex, uA, vA)

    # 沿屏幕水平方向偏移 1 像素 ≈ 转 DEG_PER_PX 度
    dB = screen_rays(pitch, yaw + DEG_PER_PX * delta_px)
    uB, vB = dir_to_uv(dB)
    B = sample(tex, uB, vB)

    diff = np.abs(A - B).mean(axis=-1)  # 0~255

    # 只看中央 60%，避开画面边缘的强投影畸变
    h, w = diff.shape
    c = diff[int(h*0.2):int(h*0.8), int(w*0.2):int(w*0.8)]
    return c.mean(), np.percentile(c, 95), np.percentile(c, 99), c.max()


def main():
    print("读取 16K 原图…")
    tex = np.asarray(Image.open("yading_16k.jpg").convert("RGB"), dtype=np.float32)
    print(f"纹理 {tex.shape} · 屏幕 {EYE_W}×{EYE_H} · fov {FOV}°")
    print(f"单像素对应 {DEG_PER_PX:.4f}°\n")

    print("相邻帧画面变化量（= 转头时你看到的『抖动/爬行』强度）")
    print("单位：0~255 灰度差，越大越抖\n")
    print(f"{'视线':<18}{'均值':>8}{'P95':>8}{'P99':>8}{'最大':>9}{'vs地平线':>11}")
    print("-" * 64)

    base = None
    for label, p in [("地平线 0°", 0), ("下 20°", -20), ("下 40°", -40),
                     ("下 60°", -60), ("下 75°", -75), ("正看地面 89°", -89)]:
        m, p95, p99, mx = temporal(p, 0, tex)
        if base is None:
            base = m
            rel = "基准"
        else:
            rel = f"{m/base:.2f}×"
        print(f"{label:<18}{m:>8.2f}{p95:>8.2f}{p99:>8.2f}{mx:>9.2f}{rel:>11}")

    print()


if __name__ == "__main__":
    main()
