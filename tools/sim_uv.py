"""用几何模拟反推：当前着色器画出来的是球的近表面还是远表面，
渲染中心对应等距柱状图的哪个经度，顺便验证「向右转 = 看到图右侧」这个手性。

Unity 相机：+Z 前、+X 右、+Y 上，fieldOfView 是垂直角度。
用法：sim_uv.py <pano.jpg> <render.png> [vfov] [shaderRotation] [cameraYaw]
"""
import sys
import numpy as np
from PIL import Image

src_path, render_path = sys.argv[1], sys.argv[2]
VFOV = float(sys.argv[3]) if len(sys.argv) > 3 else 70.0
ROT = float(sys.argv[4]) if len(sys.argv) > 4 else 0.0
YAW = float(sys.argv[5]) if len(sys.argv) > 5 else 0.0

equi = np.asarray(Image.open(src_path).convert("RGB").resize((2048, 1024), Image.BILINEAR),
                  dtype=np.float32)
EH, EW, _ = equi.shape
render = np.asarray(Image.open(render_path).convert("RGB"), dtype=np.float32)
H, W, _ = render.shape
aspect = W / float(H)

yy, xx = np.mgrid[0:H, 0:W]
ndc_x = ((xx + 0.5) / W * 2.0 - 1.0) * np.tan(np.radians(VFOV) / 2.0) * aspect
ndc_y = -((yy + 0.5) / H * 2.0 - 1.0) * np.tan(np.radians(VFOV) / 2.0)
d = np.stack([ndc_x, ndc_y, np.ones_like(ndc_x)], axis=-1)

# 相机偏航：Unity 左手系里 yaw 增大 = 向右转，forward = (sin, 0, cos)
cy = np.radians(YAW)
d = np.stack([d[..., 0] * np.cos(cy) + d[..., 2] * np.sin(cy),
              d[..., 1],
              -d[..., 0] * np.sin(cy) + d[..., 2] * np.cos(cy)], axis=-1)
d /= np.linalg.norm(d, axis=-1, keepdims=True)

phi = np.radians(ROT)
c, s = np.cos(phi), np.sin(phi)


def uv_of(direction, u_mode):
    # 着色器里是 R(-_Rotation)：x' = x*cos - z*sin, z' = x*sin + z*cos
    rx = direction[..., 0] * c - direction[..., 2] * s
    rz = direction[..., 0] * s + direction[..., 2] * c
    if u_mode == "atan2zx":
        u = np.arctan2(rz, rx) / (2 * np.pi) + 0.5
    else:  # atan2xz（左手系正确写法）
        u = np.arctan2(rx, rz) / (2 * np.pi) + 0.5
    v = np.arcsin(np.clip(direction[..., 1], -1, 1)) / np.pi + 0.5
    return u % 1.0, v


def sample(u, v):
    col = np.clip((u * EW).astype(int), 0, EW - 1)
    row = np.clip(((1.0 - v) * EH).astype(int), 0, EH - 1)
    return equi[row, col]


def compare(img):
    a = img[int(H * 0.10):int(H * 0.62), int(W * 0.18):int(W * 0.82)].mean(axis=2)
    b = render[int(H * 0.10):int(H * 0.62), int(W * 0.18):int(W * 0.82)].mean(axis=2)
    a = (a - a.mean()) / (a.std() + 1e-6)
    b = (b - b.mean()) / (b.std() + 1e-6)
    return float((a * b).mean())


for mode, label in (("near", "近表面（不取反）"), ("far", "远表面（取反）")):
    dd = d if mode == "near" else -d
    for umode in ("atan2zx", "atan2xz"):
        u, v = uv_of(dd, umode)
        uu, _ = uv_of(d, umode)
        print("%s · u=%s -> 相关 %.3f   (画面中心 u=%.3f)"
              % (label, umode, compare(sample(u, v)), uu[H // 2, W // 2]))
