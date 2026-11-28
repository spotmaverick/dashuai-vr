#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
离线复核「按下触摸板才导航」这套状态机。

对应用户的原始抱怨：手指在触摸板上滑过就触发导航，容易误操作。
这里把 PanoApp.Nav() 的逻辑 1:1 复刻成 Python，按 60 fps 逐帧推进，
喂各种输入序列，看它到底会不会乱动。

  Nav 状态字段：_navDir / _navLastDir / _navNext / _navDirSince
"""

FPS = 60.0
DT = 1.0 / FPS

# 方向编码，与 C# 一致
RIGHT, LEFT, UP, DOWN = 1, -1, 2, -2


class Nav:
    def __init__(self):
        self.dir = 0            # _navDir：本次按住锁定的方向
        self.last_dir = 0       # _navLastDir：按下前手指最后停的方向
        self.next_at = 0.0      # _navNext
        self.at = 0.0           # _navAt
        self.dir_since = 0.0    # _navDirSince

    @staticmethod
    def dir_of(sx, sy):
        if abs(sx) >= abs(sy):
            return RIGHT if sx > 0 else LEFT
        return UP if sy > 0 else DOWN

    def step(self, t, stick, pad_down, pad_held, repeat=True):
        """返回 (moved, dx, dy)。moved=False 表示这一帧不动。"""
        dx = dy = 0
        sx, sy = stick
        mag = (sx * sx + sy * sy) ** 0.5

        # ---- 1) 跟踪手指停在哪
        if mag > 0.40:
            self.last_dir = self.dir_of(sx, sy)
        elif mag < 0.15:
            self.last_dir = 0

        # ---- 2) 按下的那一帧
        if pad_down:
            self.dir = self.last_dir
            self.next_at = t + 0.40
            self.dir_since = t
            if self.dir == 0:
                return (False, 0, 0)
            self.at = t
            dx, dy = self.emit(self.dir)
            return (True, dx, dy)

        # ---- 3) 松手
        if not pad_held:
            self.dir = 0
            return (False, 0, 0)

        # ---- 4) 按住连发
        if self.dir == 0 or not repeat:
            return (False, 0, 0)
        if t - self.dir_since > 2.5:      # 防设备卡住
            return (False, 0, 0)
        if t < self.next_at:
            return (False, 0, 0)
        self.next_at = t + 0.15
        self.at = t
        dx, dy = self.emit(self.dir)
        return (True, dx, dy)

    @staticmethod
    def emit(d):
        if d == RIGHT:  return (1, 0)
        if d == LEFT:   return (-1, 0)
        if d == UP:     return (0, -1)
        if d == DOWN:   return (0, 1)
        return (0, 0)


def run(name, frames, expect):
    """
    frames: [(stick_x, stick_y, pad_held)] 每帧的状态
    expect: ('moves', n) 或 ('short_press', bool)
    """
    nav = Nav()
    prev = False
    moves = []
    short_press = False
    t = 0.0

    for (sx, sy, held) in frames:
        down = held and not prev
        moved, dx, dy = nav.step(t, (sx, sy), down, held)
        if moved:
            moves.append((round(t, 3), dx, dy))
        # PadGesture 的判据：本次按下被导航接管（dir != 0）就不算短按
        if down and nav.dir == 0:
            short_press = True
        prev = held
        t += DT

    ok = True
    detail = ""
    if expect[0] == "moves":
        # 只看首格的次数（连发另算）
        first = len(moves)
        ok = (first == expect[1])
        detail = "移动 %d 次 %s" % (first, moves[:6])
    elif expect[0] == "short_press":
        ok = (short_press == expect[1])
        detail = "短按判定 = %s" % short_press

    print("  %-46s %s  %s" % (name, "✓" if ok else "✗ 不符", detail))
    return ok


def hold(sec, sx, sy):
    """按住 sec 秒，手指停在 (sx, sy)"""
    return [(sx, sy, True)] * max(1, int(sec * FPS))


def glide(sec, points):
    """按住 sec 秒期间手指从 points[0] 滑到 points[-1]，不按下去"""
    n = max(2, int(sec * FPS))
    out = []
    for i in range(n):
        k = i / (n - 1)
        x = points[0][0] + (points[-1][0] - points[0][0]) * k
        y = points[0][1] + (points[-1][1] - points[0][1]) * k
        out.append((x, y, False))
    return out


print("=" * 96)
print("触摸板导航状态机 · 逐帧复核（60 fps）")
print("=" * 96)
print()

allok = True

print("【核心诉求】只滑动、不按下 —— 界面必须一动不动")
allok &= run("手指从中心滑到右边缘（0.8s，不按）",
             glide(0.8, [(0.0, 0.0), (0.9, 0.0)]), ("moves", 0))
allok &= run("手指快速划过整块板（0.5s，不按）",
             glide(0.5, [(-0.9, 0.0), (0.9, 0.0)]), ("moves", 0))
allok &= run("斜着滑（右上 → 左下，1s，不按）",
             glide(1.0, [(0.7, 0.7), (-0.7, -0.7)]), ("moves", 0))
print()

print("【方向键手感】停在某个方向再按下去 —— 按一下走一格")
allok &= run("停在右边，按一下（0.1s）",  hold(0.1, 0.85, 0.0),  ("moves", 1))
allok &= run("停在上边，按一下（0.1s）",  hold(0.1, 0.0, 0.85),  ("moves", 1))
allok &= run("停在左边，按一下（0.1s）",  hold(0.1, -0.85, 0.0), ("moves", 1))
allok &= run("停在下边，按一下（0.1s）",  hold(0.1, 0.0, -0.85), ("moves", 1))
print()

print("【不许误判】中心按下 = 短按（开面板/切轴），不是方向")
allok &= run("手指在正中心按下（0.1s）", hold(0.1, 0.0, 0.0), ("moves", 0))
allok &= run("手指在正中心按下 → 短按",   hold(0.1, 0.0, 0.0), ("short_press", True))
allok &= run("停在右边按下 → 不算短按",   hold(0.1, 0.85, 0.0), ("short_press", False))
print()

print("【回中即清缓存】推过右边、回中心再按 —— 不能还往右走")
seq = [(0.85, 0.0, False)] * 20 + [(0.0, 0.0, False)] * 20 + hold(0.1, 0.0, 0.0)
allok &= run("推右 → 回中 → 中心按下", seq, ("moves", 0))
print()

print("【按住连发】0.4s 后每 0.15s 一格，2.5s 后保险丝熔断")
moves = []
nav = Nav()
prev = False
t = 0.0
for _ in range(int(3.0 * FPS)):
    down = True and not prev
    moved, dx, dy = nav.step(t, (0.85, 0.0), down, True)
    if moved:
        moves.append(round(t, 2))
    prev = True
    t += DT
first = moves[0] if moves else None
gaps = [round(moves[i + 1] - moves[i], 2) for i in range(len(moves) - 1)]
stopped = (moves[-1] <= 2.55) if moves else True
print("  按住 3 秒不放：共 %d 格，首次 %.2fs，间隔 %s"
      % (len(moves), first or 0, sorted(set(gaps))))
# 间隔只能落在帧边界上（1/60 ≈ 0.0167），所以 0.15 会被量化成 0.15~0.183。
# 首格到第二格要多等 0.40 的连发延迟，约 0.40~0.45。
first_gap = gaps[0] if gaps else 0.0
steady = gaps[1:] if len(gaps) > 1 else []
ok = (first is not None
      and abs(first) < 0.03
      and 0.38 <= first_gap <= 0.46
      and all(0.14 <= g <= 0.19 for g in steady)
      and stopped)
print("  %-46s %s" % ("首格立即 + 0.15s 等距 + 2.5s 熔断", "✓" if ok else "✗ 不符"))
allok &= ok
print()

print("【方向锁死】按下之后手指乱滑，方向不能被带着跑")
nav = Nav()
prev = False
t = 0.0
dirs = []
pattern = [(0.85, 0.0)] * 10 + [(-0.9, 0.9)] * 10 + [(0.9, -0.9)] * 10
for i, (sx, sy) in enumerate(pattern):
    down = (i == 0)
    moved, dx, dy = nav.step(t, (sx, sy), down, True)
    if moved:
        dirs.append((dx, dy))
    t += DT
ok = (len(set(dirs)) == 1 and dirs[0] == (1, 0))
print("  先停在右按下，再滑到左上、右下：方向集合 %s  %s"
      % (sorted(set(dirs)), "✓ 全程向右" if ok else "✗ 方向被带跑"))
allok &= ok

print()
print("=" * 96)
print("结论：" + ("全部通过 —— 滑动不再产生任何导航，只有按下才算一次方向键。"
                 if allok else "有未通过项，需修正。"))
print("=" * 96)
