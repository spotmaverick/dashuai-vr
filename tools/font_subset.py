"""
扩充 PANO_VR 用��中文字体子集：把界面新用到的符号加进去。

【为什么需要这个】
PanoCJK.ttf 是从系统 Arial Unicode MS 子集出来的（6890 个码位）。
新界面用到的一些符号不在当时的子集里：

    ＋ U+FF0B   ＋ 加号
    ⇩ U+21E9   ⇩ 下载
    ↻ U+21BB   ↻ 刷新
    ✓ U+2713   ✓ 对勾
    ⌫ U+232B   ⌫ 退格
    ‹ U+2039   ‹ 返回
    █ U+2588   █ 输入光标

Unity 的动态字体按 cmap 取字形，码位不在子集里就是**空白** ——
不会报错，也不会显示成方框，就是什么都没有，最难查。
所以每次加新符号，都必须重新生成子集。

【做法】
不重新发明子集规则：直接取现有子集的码位集合，再并上新符号，
从源字体 Arial Unicode MS 重新子集化。
这样保证已有的 6890 个码位一个不少，只是多了这 7 个。

用法：python3 tools/font_subset.py [--check]
"""
import io
import os
import sys

from fontTools import subset
from fontTools.ttLib import TTFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CUR = os.path.join(ROOT, 'PANO_VR/Assets/Resources/Fonts/PanoCJK.ttf')
SRC = '/System/Library/Fonts/Supplemental/Arial Unicode.ttf'
OUT = CUR + '.new'

# 界面里新用到的符号
EXTRA = {
    0xFF0B: '＋ 加号',
    0x21E9: '⇩ 下载',
    0x21BB: '↻ 刷新',
    0x2713: '✓ 对勾',
    0x232B: '⌫ 退格',
    0x2039: '‹ 返回',
    0x2588: '█ 输入光标',
    # ASCII 标点：原来的子集把 " $ ' ^ _ ` | ~ 全丢了。
    # 手动输入的符号集里有 _ 和 |，敲出来是空白 —— 必须补。
    0x22: '" 双引号',
    0x24: '$ 美元',
    0x27: "' 单引号",
    0x5E: '^ 脱字符',
    0x5F: '_ 下划线',
    0x60: '` 反引号',
    0x7C: '| 竖线',
    0x7E: '~ 波浪号',
    # 全角标点：中文排版里偶尔会用
    0xFF0F: '／ 全角斜杠',
    0xFF5C: '｜ 全角竖线',
    0xFF3F: '＿ 全角下划线',
}


def build(unicodes, out_path):
    opts = subset.Options()
    opts.hinting = True          # 保留 hinting —— 现有子集里 glyf 是带指令的
    opts.legacy_kern = True
    opts.name_IDs = ['*']
    opts.name_legacy = True
    opts.name_languages = ['*']
    opts.notdef_outline = True
    opts.recalc_bounds = True
    opts.recalc_timestamp = False
    opts.layout_features = ['*']
    opts.drop_tables = ['DSIG', 'LTSH']   # 现有子集里也没有这两张表
    opts.glyph_names = True

    font = subset.load_font(SRC, opts)
    s = subset.Subsetter(options=opts)
    s.populate(unicodes=unicodes)
    s.subset(font)
    subset.save_font(font, out_path, opts)
    font.close()


def report(path, label):
    f = TTFont(path)
    cm = f.getBestCmap()
    tables = sorted(f.keys())
    print('%-10s 码位 %5d  字形 %5d  %5.1f MB  表 %d 张  ascent %d descent %d'
          % (label, len(cm), len(f.getGlyphOrder()),
             os.path.getsize(path) / 1048576.0, len(tables),
             f['hhea'].ascent, f['hhea'].descent))
    return cm, tables


def main():
    cur_font = TTFont(CUR)
    base = set(cur_font.getBestCmap().keys())
    cur_font.close()
    print('现有子集码位：', len(base))

    if '--check' in sys.argv:
        for cp, name in sorted(EXTRA.items()):
            print('  %-14s U+%04X  %s' % (name, cp, '已在子集里' if cp in base else '缺'))
        return

    keep = base | set(EXTRA.keys())
    build(keep, OUT)

    cm, tables = report(OUT, '新子集')
    report(CUR, '旧子集')

    bad = [n for n in ('GSUB', 'GPOS', 'glyf', 'hmtx', 'cmap', 'head', 'hhea', 'OS/2', 'post', 'name')
           if n not in tables]
    if bad:
        print('缺表：', bad)
        sys.exit(1)

    for cp, name in sorted(EXTRA.items()):
        if cp not in cm:
            print('新增码位没进去：', name)
            sys.exit(1)

    # 旧码位一个都不能少
    lost = base - set(cm.keys())
    if lost:
        print('丢了 %d 个旧码位，放弃' % len(lost))
        sys.exit(1)

    os.replace(OUT, CUR)
    print('\n已写入：', CUR)
    print('新码位 %d 个 → %s' % (len(EXTRA), '、'.join(n for _, n in sorted(EXTRA.items()))))


if __name__ == '__main__':
    main()
