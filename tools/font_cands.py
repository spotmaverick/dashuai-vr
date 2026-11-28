from fontTools.ttLib import TTFont

SRC = '/System/Library/Fonts/Supplemental/Arial Unicode.ttf'
src = TTFont(SRC)
sc = src.getBestCmap()

cands = {
    '＋ FF0B': 0xFF0B, '＋ 002B': 0x2B, '✓ 2713': 0x2713, '✔ 2714': 0x2714,
    '⌫ 232B': 0x232B, '⌦ 2326': 0x2326, '‹ 2039': 0x2039, '› 203A': 0x203A,
    '█ 2588': 0x2588, '▌ 258C': 0x258C, '▎ 258E': 0x258E, '▏ 258F': 0x258F,
    '▮ 25AE': 0x25AE, '■ 25A0': 0x25A0, '□ 25A1': 0x25A1,
    '↓ 2193': 0x2193, '⇩ 21E9': 0x21E9, '↧ 21A7': 0x21A7,
    '↻ 21BB': 0x21BB, '↺ 21BA': 0x21BA, '⟳ 27F3': 0x27F3, '⟲ 27F2': 0x27F2,
    '⥀ 2940': 0x2940, '⭯ 2B6F': 0x2B6F, '↻ 21BB ': 0x21BB,
    '⭮ 2B6E': 0x2B6E, '⎋ 238B': 0x238B, '⟲ 27F2 ': 0x27F2,
    '＋FF0B ': 0xFF0B, '◀ 25C0': 0x25C0, '▶ 25B6': 0x25B6, '◁ 25C1': 0x25C1,
    '▷ 25B7': 0x25B7, '△ 25B3': 0x25B3, '▽ 25BD': 0x25BD,
    '｜FF5C': 0xFF5C, '｜7C': 0x7C, '_ 5F': 0x5F, '- 2D': 0x2D,
    '　3000': 0x3000, '· 00B7': 0xB7, '× 00D7': 0xD7, '★ 2605': 0x2605,
    '☆ 2606': 0x2606, '⊙ 2299': 0x2299, '○ 25CB': 0x25CB, '● 25CF': 0x25CF,
    '◎ 25CE': 0x25CE, '◇ 25C7': 0x25C7, '◆ 25C6': 0x25C6,
}
for name, cp in cands.items():
    print(f'{name:12s} U+{cp:04X}  {"有" if cp in sc else "缺"}')
