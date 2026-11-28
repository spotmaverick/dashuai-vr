#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
离线复核画廊的距离/占比/像素密度，以及指针射线的几何一致性。

为什么要这个脚本：头显摘下后 PICO 会强制熄屏，adb 截不到画面。
但 FitToView、UI 像素密度和 Pointer.Ray 都是纯解析几何，可以在 PC 上按同样的
公式复算，得到比截图更硬的数字。

对照的源码：
  Gallery.cs  FitToView()      — 视野占比
  Gallery.cs  DesignW/DesignH  — 设计分辨率
  Pointer.cs  Ray              — 手部起点 + 平面交汇
  PanoApp.cs  ApplyEyeResolution() — 眼缓冲尺寸 × 采样倍率
"""
import math

# ---------- 设备参数（来自头显诊断日志 GAL-VIEW） ----------
EYE_W, EYE_H = 1920, 1920          # 每眼渲染尺寸（= 双眼 3840×1920，用户指定）
FOV_MEASURED = 101.0               # 实测 Camera.fieldOfView（被 PICO SDK 改写）
ASPECT = EYE_W / EYE_H             # 0.90

# ---------- Gallery 设计参数 ----------
DESIGN_W, DESIGN_H = 1960.0, 2100.0   # 画布设计空间（1 单位 = 1 mm）
PX = 0.001                            # 画布 localScale 的基准
VIEW_ZOOM = 0.48
CANVAS_DIST = 4.5
EYE_SCALE = 1.00                      # PanoApp.EyeScale（原始分辨率，不超采样）

# ---------- 对比用的上一版 ----------
PREV = dict(zoom=0.58, dist=3.5, scale=1.0, eye_w=1440, tag="上一版 3.5m/0.58/1440×1600")
ORIG = dict(zoom=0.90, dist=2.3, scale=1.0, eye_w=1440, tag="最早   2.3m/0.90/1440×1600")

# ---------- Pointer 手部偏移 ----------
HAND_RIGHT, HAND_DOWN, HAND_FWD = 0.20, 0.34, 0.10


def fit_scale(dist, fov_deg, zoom):
    """复刻 FitToView：按 min(横向, 纵向) 等比缩放后乘系数。"""
    half_v = math.tan(math.radians(fov_deg) * 0.5)
    vis_h = 2.0 * dist * half_v
    vis_w = vis_h * ASPECT
    s = min(vis_w / (DESIGN_W * PX), vis_h / (DESIGN_H * PX)) * 0.98 * zoom
    return max(0.30, min(s, 2.6))


def geometry(dist, fov, zoom):
    s = fit_scale(dist, fov, zoom)
    w_m = DESIGN_W * PX * s
    h_m = DESIGN_H * PX * s
    ang_w = 2 * math.degrees(math.atan((w_m / 2) / dist))
    ang_h = 2 * math.degrees(math.atan((h_m / 2) / dist))
    vis_w_ang = 2 * math.degrees(math.atan(math.tan(math.radians(fov) / 2) * ASPECT))
    return dict(s=s, w_m=w_m, h_m=h_m, ang_w=ang_w, ang_h=ang_h,
                ratio_w=ang_w / vis_w_ang, ratio_h=ang_h / fov)


def report(name, dist, fov, zoom, scale, eye_w=None):
    g = geometry(dist, fov, zoom)
    px_w = (eye_w or EYE_W) * scale            # 每眼实际渲染像素宽
    canvas_px = px_w * g["ratio_w"]            # 画布在屏幕上占多少像素
    per_design = canvas_px / DESIGN_W          # 每个设计像素对应几个屏幕像素
    print("  %-26s 画布 %.2fm×%.2fm @ %.1fm  占视野 水平 %4.1f%% / 竖直 %4.1f%%  "
          "画布 %4.0fpx  每设计像素 %.3f 屏px"
          % (name, g["w_m"], g["h_m"], dist,
             g["ratio_w"] * 100, g["ratio_h"] * 100, canvas_px, per_design))
    return canvas_px


print("=" * 122)
print("一、画廊在视野里的占比 + UI 像素密度（实测 FOV = %.0f°）" % FOV_MEASURED)
print("=" * 122)
print("  注：最后一列 < 1 表示 UI 被下采样（字会发虚），>= 1 表示接近或达到像素级清晰。\n")
report(ORIG["tag"], ORIG["dist"], FOV_MEASURED, ORIG["zoom"], ORIG["scale"], ORIG["eye_w"])
report(PREV["tag"], PREV["dist"], FOV_MEASURED, PREV["zoom"], PREV["scale"], PREV["eye_w"])
report("本版   4.5m/0.48/1920×1920", CANVAS_DIST, FOV_MEASURED, VIEW_ZOOM, EYE_SCALE)
report("备选   4.5m/0.48/1920×2160", CANVAS_DIST, FOV_MEASURED, VIEW_ZOOM, 1.0, 1920)

g_prev = geometry(PREV["dist"], FOV_MEASURED, PREV["zoom"])
g_new = geometry(CANVAS_DIST, FOV_MEASURED, VIEW_ZOOM)
print("\n  视野占比：%.1f%% → %.1f%%（缩小 %.0f%%，观感上「更远」）"
      % (g_prev["ratio_w"] * 100, g_new["ratio_w"] * 100,
         (1 - g_new["ratio_w"] / g_prev["ratio_w"]) * 100))
print("  物理距离：%.1f m → %.1f m（辐辏更放松）" % (PREV["dist"], CANVAS_DIST))
px_prev = PREV["eye_w"] * PREV["scale"] * g_prev["ratio_w"]
px_new = EYE_W * EYE_SCALE * g_new["ratio_w"]
print("  画布像素：%.0f → %.0f px（%+.0f%%）—— 画布虽然退远 14%%，但每眼像素"
      % (px_prev, px_new, (px_new / px_prev - 1) * 100))
print("            从 2.30M 提到 3.69M（GPU 填充率 %.2f×），净结果 UI 反而更清晰。"
      % (EYE_W * EYE_H / (1440 * 1600)))

print("\n" + "=" * 122)
print("二、指针：右手起点 + 平面交汇")
print("=" * 122)

PLANE_Z = CANVAS_DIST


def hit_plane(origin, direction):
    """射线与 z = PLANE_Z 平面的交点（返回 x,y，None=平行/背离）。"""
    ox, oy, oz = origin
    dx, dy, dz = direction
    if abs(dz) < 1e-9:
        return None
    t = (PLANE_Z - oz) / dz
    if t <= 0:
        return None
    return (ox + dx * t, oy + dy * t)


def ptr_ray(head_yaw_deg, pitch_deg, dir_world):
    """
    复刻 Pointer.Ray：
      相机在原点，按 yaw/pitch 旋转；手 = 右×0.20 - 上×0.34 + 前×0.10
      aim = 眼线与画布平面的交点；返回 (hand, 单位方向, aim)
    """
    cy, sy = math.cos(math.radians(head_yaw_deg)), math.sin(math.radians(head_yaw_deg))
    cp, sp = math.cos(math.radians(pitch_deg)), math.sin(math.radians(pitch_deg))
    fwd = (sy * cp, sp, cy * cp)
    right = (cy, 0.0, -sy)
    up = (-sy * sp, cp, -cy * sp)

    hand = tuple(right[i] * HAND_RIGHT - up[i] * HAND_DOWN + fwd[i] * HAND_FWD
                 for i in range(3))

    eye = (0.0, 0.0, 0.0)
    aim = hit_plane(eye, dir_world)
    if aim is None:
        aim3 = tuple(eye[i] + dir_world[i] * CANVAS_DIST for i in range(3))
    else:
        aim3 = (aim[0], aim[1], PLANE_Z)

    v = tuple(aim3[i] - hand[i] for i in range(3))
    n = math.sqrt(sum(c * c for c in v))
    d = tuple(c / n for c in v)
    return hand, d, aim3


print("\n【A】光标的落点是否与「眼线落点」完全一致")
print("    取画布上 5 个目标点，比较 aim 与新射线的实际交点：\n")
s = fit_scale(CANVAS_DIST, FOV_MEASURED, VIEW_ZOOM)
hw = DESIGN_W * PX * s / 2
hh = DESIGN_H * PX * s / 2
targets = [("正中心", 0.0, 0.0),
           ("左上角", -hw * 0.92, hh * 0.92),
           ("右下角", hw * 0.92, -hh * 0.92),
           ("画布左边缘", -hw, 0.0),
           ("画布右边缘", hw, 0.0)]
print("   [画布半宽 %.2fm 半高 %.2fm]" % (hw, hh))
worst = 0.0
for name, tx, ty in targets:
    d = (tx, ty, PLANE_Z)
    n = math.sqrt(sum(c * c for c in d))
    dir_world = tuple(c / n for c in d)
    hand, dirn, aim = ptr_ray(0.0, 0.0, dir_world)
    got = hit_plane(hand, dirn)
    err = math.hypot(got[0] - aim[0], got[1] - aim[1]) * 1000
    worst = max(worst, err)
    print("     %-12s 目标(%+.2f, %+.2f)  实际(%+.2f, %+.2f)  误差 %.4f mm"
          % (name, tx, ty, got[0], got[1], err))

print("\n【B】转头时落点是否仍然锁在画布上（旧近似式的失效点）")
print("    手柄朝正前方不动，只转头；看光标还落不落在画布中心：\n")
print("     %-8s %-24s %-24s" % ("头转", "精确解(Plane 求交)", "旧近似式(dot 前向)"))
for yaw in (0, 20, 40, 60):
    dir_world = (0.0, 0.0, 1.0)
    hand, dirn, aim = ptr_ray(float(yaw), 0.0, dir_world)
    got = hit_plane(hand, dirn)
    err_new = math.hypot(got[0] - aim[0], got[1] - aim[1]) * 1000

    cy, sy = math.cos(math.radians(yaw)), math.sin(math.radians(yaw))
    cam_fwd = (sy, 0.0, cy)
    dot = sum(dir_world[i] * cam_fwd[i] for i in range(3))
    approx_dist = CANVAS_DIST / max(0.3, dot)
    approx_aim = tuple(dir_world[i] * approx_dist for i in range(3))
    v = tuple(approx_aim[i] - hand[i] for i in range(3))
    n = math.sqrt(sum(c * c for c in v))
    got2 = hit_plane(hand, tuple(c / n for c in v))
    err_old = (math.hypot(got2[0] - aim[0], got2[1] - aim[1]) * 1000
               if got2 else float("nan"))

    print("     %-8s 误差 %6.3f mm%s       误差 %7.1f mm"
          % ("%d°" % yaw, err_new, "  ✓" if err_new < 1 else "  ✗", err_old))

print("\n【C】手的位置（相对两眼中心）")
print("     相机在原点 → 手在 右 %.2f m / 下 %.2f m / 前 %.2f m"
      % (HAND_RIGHT, HAND_DOWN, HAND_FWD))
print("     视角偏移：右 %.1f°  下 %.1f°（画布在 %.1f m 处）"
      % (math.degrees(math.atan(HAND_RIGHT / CANVAS_DIST)),
         math.degrees(math.atan(HAND_DOWN / CANVAS_DIST)), CANVAS_DIST))

print("\n【D】光标尺寸是否按距离补偿（角直径恒定）")
for dist, r in ((2.3, 0.020), (3.5, 0.028), (CANVAS_DIST, 0.036)):
    print("     距离 %.1f m  半径 %.3f m  角直径 %.2f°（每眼 %.1f px）"
          % (dist, r, 2 * math.degrees(math.atan(r / dist)),
             2 * math.atan(r / dist) * EYE_W / (2 * math.atan(math.tan(math.radians(FOV_MEASURED) / 2) * ASPECT))))
print()
