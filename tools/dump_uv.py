"""把「按公式应该在屏幕上看到什么」直接渲成图，和实拍图并排看。

比相关性数字直观：一眼能看出是上下翻、左右翻、还是整体转了 180°。
用法：dump_uv.py <pano.jpg> <out.png> [vfov] [shaderRot] [cameraYaw] [umode]
"""
import sys
import numpy as np
from PIL import Image

src, out = sys.argv[1], sys.argv[2]
VFOV = float(sys.argv[3]) if len(sys.argv) > 3 else 70.0
ROT = float(sys.argv[4]) if len(sys.argv) > 4 else 0.0
YAW = float(sys.argv[5]) if len(sys.argv) > 5 else 0.0
UMODE = sys.argv[6] if len(sys.argv) > 6 else "atan2xz"

W, H = 1600, 1000
equi = np.asarray(Image.open(src).convert("RGB").resize((2048, 1024), Image.BILINEAR), dtype=np.float32)
EH, EW, _ = equi.shape
aspect = W / float(H)

yy, xx = np.mgrid[0:H, 0:W]
ndc_x = ((xx + 0.5) / W * 2.0 - 1.0) * np.tan(np.radians(VFOV) / 2.0) * aspect
ndc_y = -((yy + 0.5) / H * 2.0 - 1.0) * np.tan(np.radians(VFOV) / 2.0)
d = np.stack([ndc_x, ndc_y, np.ones_like(ndc_x)], axis=-1)

cy = np.radians(YAW)
d = np.stack([d[..., 0] * np.cos(cy) + d[..., 2] * np.sin(cy), d[..., 1],
              -d[..., 0] * np.sin(cy) + d[..., 2] * np.cos(cy)], axis=-1)
d /= np.linalg.norm(d, axis=-1, keepdims=True)

phi = np.radians(ROT)
c, s = np.cos(phi), np.sin(phi)
rx = d[..., 0] * c - d[..., 2] * s
rz = d[..., 0] * s + d[..., 2] * c
u = (np.arctan2(rz, rx) / (2 * np.pi) + 0.5) if UMODE == "atan2zx" \
    else (np.arctan2(rx, rz) / (2 * np.pi) + 0.5)
v = np.arcsin(np.clip(d[..., 1], -1, 1)) / np.pi + 0.5

col = np.clip((u % 1.0 * EW).astype(int), 0, EW - 1)
row = np.clip(((1.0 - v) * EH).astype(int), 0, EH - 1)
Image.fromarray(equi[row, col].astype(np.uint8)).save(out)
print("wrote", out)
