"""
球体顶点 UV 线性插值误差 —— 验证「赤道顺滑、天和地抖」的几何根因

【为什么算这个】
Pano360.shader 把 atan2/asin 从片元挪到了顶点，靠「球体网格的 uv 本来就是经纬度」
这一性质，让 GPU 在三角形内部对 uv 做线性插值。

关键漏洞：**线性插值 ≠ 球面真实的经纬度**。
等距柱状映射在球面上的 u = 经度/360 是角度量，而顶点之间插值的是位置（笛卡尔）。
两者在三角形内部只在顶点处相等，中间必然有偏差。偏差随三角形角尺寸的平方增长，
所以：

  赤道   —— 三角形是「方块」，曲率小 → 偏差小 → 顺滑
  两极   —— 经线全部收敛到一点，三角形被压成「尖楔」→ 偏差爆掉 → 抖

本脚本量化这个偏差，并换算成「纹素错位」和「屏幕像素错位」。
"""

import math

TEXW = 10440          # 当前实际用的纹理宽度（MaxTex=10440）
TEXH = 5220
EYE = 1920            # 每眼像素
FOV = 101.0           # 水平视野（度）

LON = 192             # Viewer.LonSeg
LAT = 96              # Viewer.LatSeg


def vertex(y, x):
    """SphereMesh 的顶点：返回单位球上的方向向量与对应的精确 uv。"""
    v = y / LAT
    u = x / LON
    phi = (v - 0.5) * math.pi            # -pi/2 .. +pi/2
    theta = u * math.pi * 2.0
    cy = math.sin(phi)
    cr = math.cos(phi)
    p = (cr * math.sin(theta), cy, cr * math.cos(theta))
    return p, (u, v)


def truth_uv(p):
    """真实 uv：由方向反算 atan2/asin —— 这是 shader 原本在片元里做的计算。"""
    x, y, z = p
    n = math.sqrt(x * x + y * y + z * z)
    x, y, z = x / n, y / n, z / n
    u = math.atan2(x, z) / (2 * math.pi) + 0.5
    v = math.asin(max(-1.0, min(1.0, y))) / math.pi + 0.5
    return u, v


def normalize(p):
    n = math.sqrt(p[0] ** 2 + p[1] ** 2 + p[2] ** 2)
    if n < 1e-12:
        return (0.0, 0.0, 1.0)
    return (p[0] / n, p[1] / n, p[2] / n)


def analyze(lat_band, label):
    """分析指定纬度带里每个三角形的 uv 插值误差。"""
    print(f"\n{'='*74}")
    print(f"{label}   (纬度带 y={lat_band}/{LAT})")
    print(f"{'='*74}")

    v0 = lat_band / LAT
    v1 = (lat_band + 1) / LAT
    print(f"  纬度范围: {v0*180-90:+.3f}° ~ {v1*180-90:+.3f}°")

    worst = 0.0
    worst_u = None
    errs = []

    for x in range(LON):
        # 三角形 a=(y,x) b=(y,x+1) c=(y+1,x) d=(y+1,x+1)
        pa, uva = vertex(lat_band, x)
        pb, uvb = vertex(lat_band, x + 1)
        pc, uvc = vertex(lat_band + 1, x)
        pd, uvd = vertex(lat_band + 1, x + 1)

        for tri in (((pa, uva), (pc, uvc), (pb, uvb)),
                    ((pb, uvb), (pc, uvc), (pd, uvd))):
            (p0, t0), (p1, t1), (p2, t2) = tri

            # 三角形重心（在笛卡尔空间取平均，再归一化到球面）
            cx = (p0[0] + p1[0] + p2[0]) / 3.0
            cy = (p0[1] + p1[1] + p2[1]) / 3.0
            cz = (p0[2] + p1[2] + p2[2]) / 3.0
            pc_dir = normalize((cx, cy, cz))

            # 线性插值 uv（GPU 实际做的）
            # 【+0.5 必须算进去】shader 里是 o.uv = v.uv0.x + 0.5 - _Rotation/360，
            # 网格 u 从 theta/2π 起步，与 atan2 公式相差半个经度。漏掉 +0.5
            # 会让每个三角形都报 180° 误差（我第一版就是这么错的）。
            lu = (t0[0] + t1[0] + t2[0]) / 3.0 + 0.5
            lv = (t0[1] + t1[1] + t2[1]) / 3.0

            # 真实 uv
            tu, tv = truth_uv(pc_dir)

            # 经度方向要处理环绕：误差取最小环距
            du = abs(lu - tu)
            if du > 0.5:
                du = 1.0 - du
            dv = abs(lv - tv)

            # 换成纹素
            eu = du * TEXW
            ev = dv * TEXH
            e = max(eu, ev)
            errs.append((e, eu, ev, x))

            if e > worst:
                worst = e
                worst_u = (x, eu, ev, du, dv)

    errs.sort(reverse=True)
    n = len(errs)
    avg = sum(e[0] for e in errs) / n
    p50 = errs[n // 2][0]
    p95 = errs[int(n * 0.05)][0]

    # 换算到屏幕：19 px/度，1 纹素 = 360/TEXW 度
    deg_per_texel = 360.0 / TEXW
    px_per_deg = EYE / FOV

    print(f"  三角形数: {n}")
    print(f"  误差(纹素):  平均 {avg:.2f}  中位 {p50:.2f}  P95(最差5%) {p95:.2f}  最大 {worst:.2f}")
    print(f"  最大误差位置: x={worst_u[0]}  eu={worst_u[1]:.2f}tx  ev={worst_u[2]:.2f}tx"
          f"  (du={worst_u[3]*360:.4f}°  dv={worst_u[4]*180:.4f}°)")
    print(f"  换算屏幕位移: {worst * deg_per_texel * px_per_deg:.1f} px   平均 {avg * deg_per_texel * px_per_deg:.1f} px")
    return worst, avg, p95


print("=" * 74)
print("球体顶点 UV 线性插值误差分析")
print(f"  细分 {LON}x{LAT}   纹理 {TEXW}x{TEXH}   眼 {EYE}px / {FOV}°")
print("=" * 74)
print(f"  每三角形经度跨度: {360.0/LON:.4f}°")
print(f"  每三角形纬度跨度: {180.0/LAT:.4f}°")
print(f"  每纹素角度:       {360.0/TEXW:.5f}°")
print(f"  每屏幕像素角度:   {FOV/EYE:.5f}°")

results = {}
results['equator'] = analyze(LAT // 2 - 1, "赤道附近（用户说顺滑）")
results['nadir'] = analyze(0, "天底（低头看地面，用户说抖）")
results['zenith'] = analyze(LAT - 1, "天顶（抬头看天，用户说抖）")
results['mid'] = analyze(LAT // 4, "中纬度 ~45°")

print("\n" + "=" * 74)
print("结论")
print("=" * 74)
we = results['equator'][1]
wn = results['nadir'][1]
print(f"  赤道平均误差 {we:.2f} 纹素")
print(f"  天底平均误差 {wn:.2f} 纹素")
if we > 0:
    print(f"  两极 / 赤道 = {wn/we:.1f} 倍")
