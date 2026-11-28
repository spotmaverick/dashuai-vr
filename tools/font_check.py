from fontTools.ttLib import TTFont

CUR = 'PANO_VR/Assets/Resources/Fonts/PanoCJK.ttf'
SRC = '/System/Library/Fonts/Supplemental/Arial Unicode.ttf'

cur = TTFont(CUR)
src = TTFont(SRC)
cc = cur.getBestCmap()
sc = src.getBestCmap()
print('当前子集 codepoints', len(cc), ' 源', len(sc))
missing = [c for c in cc if c not in sc]
print('子集里有、源里没有的:', len(missing), missing[:10])

print('unitsPerEm', cur['head'].unitsPerEm, src['head'].unitsPerEm)
print('子集 ascent/descent', cur['hhea'].ascent, cur['hhea'].descent)
print('源   ascent/descent', src['hhea'].ascent, src['hhea'].descent)
print('子集 tables', sorted(cur.keys()))
print('源   tables', sorted(src.keys()))
print('子集 glyf 有 hinting:', cur['glyf']['A'.encode().decode()].program is not None if 'A' in cur.getBestCmap() else '?')
try:
    print('源 glyf 有 hinting:', src['glyf']['A'].program is not None)
except Exception as e:
    print('src hint check', e)
