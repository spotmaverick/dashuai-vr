"""
检查界面文案里的字符是不是都在字体子集里。

【为什么需要这个】
Unity 的动态字体是按 cmap 取字形的：码位不在字体里，那一个字就**什么都不显示**。
不报错、不显示方框、不打日志 —— 屏幕上就是缺一个字，
上一版就因为这样让「⇩」「↻」变成空白，看半天看不出是字体的问题。

所以每次改界面文案，都跑一遍这个脚本。

用法：python3 tools/check_ui_glyphs.py
"""
import io
import os
import re
import sys

from fontTools.ttLib import TTFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FONT = os.path.join(ROOT, 'PANO_VR/Assets/Resources/Fonts/PanoCJK.ttf')
SRC_DIRS = [os.path.join(ROOT, 'PANO_VR/Assets/Scripts'),
            os.path.join(ROOT, 'PANO_VR/Assets/Editor')]

# C# 里的字符串字面量（含转义）
RE_LITERAL = re.compile(r'"((?:[^"\\\n]|\\.)*)"')
# 注释行不参与检查（注释里的符号无所谓）
RE_COMMENT = re.compile(r'^\s*(//|/\*|\*)')


def collect_strings():
    out = []
    for d in SRC_DIRS:
        if not os.path.isdir(d):
            continue
        for fn in sorted(os.listdir(d)):
            if not fn.endswith('.cs'):
                continue
            path = os.path.join(d, fn)
            with io.open(path, encoding='utf-8-sig') as f:
                for lineno, line in enumerate(f, 1):
                    if RE_COMMENT.match(line):
                        continue
                    for m in RE_LITERAL.finditer(line):
                        text = m.group(1)
                        if not text:
                            continue
                        # 只关心可能出现在界面上的：有中文或者有符号的
                        if not re.search(r'[\u4e00-\u9fff\u3000-\u303f\uff00-\uffef]', text):
                            continue
                        out.append((fn, lineno, text))
    return out


def main():
    font = TTFont(FONT)
    cmap = font.getBestCmap()

    hits = collect_strings()
    problems = []
    for fn, lineno, text in hits:
        for ch in text:
            if ch in ('\\', '"', 'n', 't', 'r'):
                continue
            cp = ord(ch)
            if cp < 0x20:
                continue
            if cp not in cmap:
                problems.append((fn, lineno, ch, cp, text))

    print('检查了 %d 条界面文案' % len(hits))
    if not problems:
        print('全部字符都在字体子集里 ✓')
        return 0

    print('\n缺 %d 个字形（这些字在头显上会是空白）：' % len(problems))
    seen = set()
    for fn, lineno, ch, cp, text in problems:
        key = (fn, lineno, cp)
        if key in seen:
            continue
        seen.add(key)
        print('  %s:%d  %r U+%04X   ← %s' % (fn, lineno, ch, cp, text[:60]))
    print('\n把缺字形补进子集：python3 tools/font_subset.py')
    return 1


if __name__ == '__main__':
    sys.exit(main())
