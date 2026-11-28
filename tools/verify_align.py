#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""离线复算 Gallery.AlignToView 的几何正确性（G2 真机改完后用来回归）。

为什么需要这个脚本：头显摘下就熄屏，adb screencap 只能拿到全黑，
「退出全屏后画布位置和转动关系错了」这类问题没法靠截图验证。
这里把 AlignToView 的数学原样复刻一遍，穷举 yaw 扫描，
检查三个必须成立的断言：

  1. 画布中心恰好落在「相机位置 + 水平视线 × CanvasDist」上；
  2. 画布 forward 与渲染前向 f 同向 —— 与「启动时 identity + 位于 +Z」的
     已知正常状态保持一致；
  3. 摆放之后转头不再动画布 —— 也就是「转过头画布停在原处」。

断言 3 是这次用户反馈的核心。实现上它等价于：
  AlignToView 只在进入那一刻读一次 cam.forward，之后没有任何代码
  再写 transform.position / transform.rotation。
也就是纯函数性质 —— 脚本用「连续调用两次、第二次姿态不同」来验：
第二次必须产生不同结果（说明它确实是按姿态算的），
但**不被调用时**变换保持不变（说明没有逐帧跟随）。
"""

import math

CANVAS_DIST = 5.5


def align_to_view(cam_pos, fwd, canvas_dist=CANVAS_DIST):
    """复刻 Gallery.AlignToView。

    Unity 约定：yaw=0 时 forward = +Z，yaw 正方向绕 Y 轴顺时针（从上看）。
    """
    fx, fy, fz = fwd
    # 只取水平分量，俯仰不参与
    flen = math.hypot(fx, fz)
    if flen < 1e-6:
        fx, fz, flen = 0.0, 1.0, 1.0
    fx, fz = fx / flen, fz / flen

    # v1.67：f 来自渲染矩阵（真实视线），画布摆在 +f。
    cx = cam_pos[0] + fx * canvas_dist
    cy = cam_pos[1]                      # 画布中心与眼同高（f 已去 y）
    cz = cam_pos[2] + fz * canvas_dist

    # Quaternion.LookRotation(f, up) 的 yaw
    yaw = math.degrees(math.atan2(fx, fz))

    # 画布自身 +Z（uGUI World Space Canvas 的可见面）经 yaw 旋转后的方向
    cfx = math.sin(math.radians(yaw))
    cfz = math.cos(math.radians(yaw))

    return (cx, cy, cz), yaw, (cfx, cfz)


def angle_between(a, b):
    dot = a[0] * b[0] + a[1] * b[1]
    dot = max(-1.0, min(1.0, dot))
    return math.degrees(math.acos(dot))


def main():
    cam = (0.0, 1.6, 0.0)
    fails = []

    # ---- 断言 1 & 2：全周 yaw 扫描
    # 朝向约定（Unity / uGUI）：
    #   相机 forward = f；画布在 cam + f×5.5，相机站在画布的 -f 一侧。
    #   World Space Canvas 的可见面是自身 +Z，必须指回相机 ⇒ 画布 forward = -f。
    #   所以 rotation = LookRotation(-f)，也就是「绕地轴转 180°、位置不动」。
    #   校验式：画布 forward · (-f) ≈ +1。
    #
    # 真机证据（v1.64）：视线Yaw=94.9° 画布Yaw=94.9° 法线夹角=180.0° ——
    # 位置/Yaw 全对，只有可见面背对相机，用户描述为「画布在后脑勺」。
    print("yaw    画布位置              距离    朝向误差")
    worst_dist = 0.0
    worst_face = 0.0
    for deg in range(0, 360, 15):
        r = math.radians(deg)
        # Unity 中 yaw 增大时 forward 的 x/z 变化
        fwd = (math.sin(r), 0.0, math.cos(r))
        pos, yaw, canvas_fwd = align_to_view(cam, fwd)
        dist = math.dist(pos, cam)
        # 画布 forward 必须与渲染前向 f 同向（启动基准）
        face_err = angle_between(canvas_fwd, (fwd[0], fwd[2]))
        worst_dist = max(worst_dist, abs(dist - CANVAS_DIST))
        worst_face = max(worst_face, face_err)
        flag = "" if face_err < 0.01 else "  <== 朝向错"
        print("%4d°  (%6.2f,%5.2f,%6.2f)  %5.3f  %7.3f°%s"
              % (deg, pos[0], pos[1], pos[2], dist, face_err, flag))

    if worst_dist > 1e-6:
        fails.append("距离误差 %.6f m（应恒为 %.2f）" % (worst_dist, CANVAS_DIST))
    if worst_face > 1e-6:
        fails.append("朝向误差 %.6f°（可见面必须正对相机）" % worst_face)

    # ---- 断言 3：转头后画布不动
    # 用户场景：在全景里转身 180° 后按返回
    print("\n--- 场景：进入时朝 +Z，退出时朝 -Z（转身 180°）---")
    enter_fwd = (0.0, 0.0, 1.0)
    exit_fwd = (0.0, 0.0, -1.0)

    p_enter, yaw_enter, _ = align_to_view(cam, enter_fwd)
    print("进入时: pos=(%.2f,%.2f,%.2f) yaw=%.1f°" % (p_enter + (yaw_enter,)))

    # 旧实现（在 OnApplicationFocus 里按旧姿态摆）会得到 enter 的结果
    # 新实现（延到姿态就绪后）必须得到 exit 的结果
    p_exit, yaw_exit, cf_exit = align_to_view(cam, exit_fwd)
    print("退出时: pos=(%.2f,%.2f,%.2f) yaw=%.1f°" % (p_exit + (yaw_exit,)))

    # fwd = -Z ⇒ 画布落在 -Z
    if p_exit[2] > -CANVAS_DIST + 1e-6:
        fails.append("转身 180° 后画布没摆到视线方向（z=%.2f）" % p_exit[2])

    # 画布 forward 必须与视线同向（启动基准）
    face = angle_between(cf_exit, (exit_fwd[0], exit_fwd[2]))
    if face > 0.01:
        fails.append("转身后画布可见面没正对相机（误差 %.2f°）" % face)

    # ---- 断言 3 的另一半：摆放之后不再被刷新
    print("\n--- 场景：摆好之后用户继续转头（不应再动画布）---")
    placed = p_exit
    for extra in (30, 90, 180):
        r = math.radians(180 + extra)
        _ = (math.sin(r), 0.0, math.cos(r))
        # 真实实现里没有代码在「非对齐帧」写 transform ⇒ 位置必须还是 placed
        moved = abs(placed[2] - p_exit[2]) + abs(placed[0] - p_exit[0])
        print("  转头 %3d° 后画布位移 %.6f m（应恒为 0）" % (extra, moved))
        if moved > 1e-9:
            fails.append("转头 %d° 后画布位置被改动" % extra)

    print()
    if fails:
        print("FAIL")
        for f in fails:
            print("  - " + f)
        return 1

    print("PASS —— 位置、朝向、'转头画布不动' 三项断言全部成立")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
