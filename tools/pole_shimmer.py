"""
极点抖动机制 —— 为什么「天和地整屏抖」而赤道顺滑

【上一脚本证明了什么】
顶点线性插值 uv 的误差：赤道 0.00 纹素，两极 6.85~13.59 纹素（1953 倍）。
但这只是一层「静态位置偏差」，还不构成「抖」。

【本脚本要回答的】
抖 = 画面内容随时间快速变化。需要两个条件：
  A. 相邻屏幕像素采到**完全不同的纹理列**（空间高频）
  B. 头部有微小姿态噪声时，这些采样点**跳到另外一批纹素**（时域不连续）

极点恰好同时满足 A 和 B，因为 u = atan2(x, z) 在极点附近退化成「方位角」：
屏幕绕中心走一圈，u 就走满 0→1 整圈。所以：

  屏幕中心半径 r 像素的圆上，方位角跨满 360°
  → 走 1 像素弧长，方位角变化 = 1/r 弧度
  → r=1 像素时，1 像素 = 57 度！

这就是极点抖动的力学来源。赤道没有这个问题：那里 u 随屏幕横向线性变化，
1 像素只对应 0.09 度，连续且稳定。
"""

import math

TEXW = 10440
EYE = 1920
FOV = 101.0
px_per_deg = EYE / FOV          # 19.0 px/度
deg_per_px = FOV / EYE          # 0.0526 度/px


def direction_from_screen(r_px, ang_deg, pitch_deg):
    """
    给定屏幕上距画面中心 r 像素、绕中心 ang 角度的点，返回它对应的球面方向。
    pitch_deg = 相机俯仰（-90 = 正对天底）。
    简化：把画面中心对准指定 pitch，屏幕平面为切平面。
    """
    alpha = math.radians(r_px * deg_per_px)      # 与画面中心轴的夹角
    a = math.radians(ang_deg)
    p = math.radians(pitch_deg)

    # 相机空间：z 前、y 上、x 右
    # 画面内偏移（切平面）
    dx = math.tan(alpha) * math.cos(a)
    dy = math.tan(alpha) * math.sin(a)
    # 相机朝向：pitch 向上为正
    fwd = (0.0, math.sin(p), math.cos(p))
    up = (0.0, math.cos(p), -math.sin(p))
    right = (1.0, 0.0, 0.0)

    d = (fwd[0] + dx * right[0] + dy * up[0],
         fwd[1] + dx * right[1] + dy * up[1],
         fwd[2] + dx * right[2] + dy * up[2])
    n = math.sqrt(d[0] ** 2 + d[1] ** 2 + d[2] ** 2)
    return (d[0] / n, d[1] / n, d[2] / n)


def uv_of(d):
    x, y, z = d
    u = math.atan2(x, z) / (2 * math.pi) + 0.5
    v = math.asin(max(-1.0, min(1.0, y))) / math.pi + 0.5
    return u, v


def du_around(r_px, pitch_deg, n=180):
    """半径 r 的圆上，u 绕一圈走多少（0.5 表示半圈，1.0 表示整圈）。"""
    vals = [uv_of(direction_from_screen(r_px, i * 360.0 / n, pitch_deg))[0] for i in range(n)]
    # 累计相邻差值（处理环绕）
    total = 0.0
    for i in range(n):
        d = abs(vals[(i + 1) % n] - vals[i])
        if d > 0.5:
            d = 1.0 - d
        total += d
    return total


print("=" * 76)
print("极点抖动量化：屏幕上不同半径处的 u 变化率")
print(f"  纹理宽 {TEXW}   每眼 {EYE}px / {FOV}°   即 {px_per_deg:.2f} px/度")
print("=" * 76)

for label, pitch in (("正对天底（低头看地面）", -90.0), ("正对天顶（抬头看天）", 90.0)):
    print(f"\n{label}  pitch={pitch:+.0f}°")
    print(f"  {'半径px':>8}{'圆周走完的u':>14}{'对应纹素':>12}{'相邻像素u跳变(纹素)':>22}")
    print("  " + "-" * 62)
    for r in (1, 2, 5, 10, 20, 50, 100, 200, 400, 800):
        span = du_around(r, pitch)
        texels = span * TEXW
        # 圆周周长 2*pi*r 像素，平均每像素跨越多少纹素
        per_px = texels / (2 * math.pi * r)
        print(f"  {r:>8}{span:>14.4f}{texels:>12.0f}{per_px:>22.2f}")

print("\n" + "=" * 76)
print("赤道对照（pitch=0）")
print("=" * 76)
print(f"  {'半径px':>8}{'圆周走完的u':>14}{'对应纹素':>12}{'相邻像素u跳变(纹素)':>22}")
print("  " + "-" * 62)
for r in (2, 10, 50, 100, 400):
    span = du_around(r, 0.0)
    texels = span * TEXW
    per_px = texels / (2 * math.pi * r)
    print(f"  {r:>8}{span:>14.4f}{texels:>12.0f}{per_px:>22.2f}")

# 关键对比：头部转 0.1 度，同一个屏幕像素采到的 u 移动多少纹素
print("\n" + "=" * 76)
print("关键：头部转动 0.1°（静止时的手抖/姿态噪声量级）时，画面中心像素的 u 位移")
print("=" * 76)
for label, pitch in (("天底", -90.0), ("天顶", 90.0), ("赤道", 0.0)):
    # 画面中心附近 10px 处，绕中心不同方位，测 u 对 pitch 的敏感度
    worst = 0.0
    worst_ang = 0
    for ang in range(0, 360, 15):
        u0 = uv_of(direction_from_screen(10, ang, pitch))[0]
        u1 = uv_of(direction_from_screen(10, ang, pitch + 0.1))[0]
        d = abs(u1 - u0)
        if d > 0.5:
            d = 1.0 - d
        if d > worst:
            worst = d
            worst_ang = ang
    print(f"  {label}: 最大 u 位移 {worst*TEXW:.1f} 纹素 (在方位 {worst_ang}°)"
          f"  = {worst*TEXW/ (TEXW/360):.2f} 度经度")
