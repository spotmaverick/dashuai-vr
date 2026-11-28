#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把等距柱状全景母版做成「VR 眼镜系统图库能自动认」的图片。

为什么需要这一步：
  PICO / Quest 自带的「文件管理 → 图片」不会把任意 2:1 长图当全景，
  它读的是 Google Photo Sphere 那套 GPano XMP 标记：
      GPano:UsePanoramaViewer="True"
      GPano:ProjectionType="equirectangular"
  缺这段，图库只给你看一张拉扁的平面图；有了就直接进沉浸模式。

另外两个刻意的选择：
  * baseline JPEG，不用 progressive —— 一体机的系统解码器对大尺寸
    渐进式 JPEG 支持不稳，8K 渐进图在部分固件上会只解出半张。
  * 严格 2:1，宽高都取偶数 —— 差一个像素都可能被判定成普通照片。

用法：
  python3 make_vr360.py --src a.jpg --out b.jpg --width 8192 --title "我的场景"
"""

import argparse
import os
import struct
import sys

from PIL import Image

Image.MAX_IMAGE_PIXELS = None

XMP_SIG = b"http://ns.adobe.com/xap/1.0/\x00"

XMP_TMPL = """<?xpacket begin="\ufeff" id="W5M0MpCehiHzreSzNTczkc9d"?>
<x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="make_vr360">
 <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
  <rdf:Description rdf:about=""
    xmlns:GPano="http://ns.google.com/photos/1.0/panorama/"
    xmlns:dc="http://purl.org/dc/elements/1.1/"
    GPano:UsePanoramaViewer="True"
    GPano:ProjectionType="equirectangular"
    GPano:CroppedAreaImageWidthPixels="{w}"
    GPano:CroppedAreaImageHeightPixels="{h}"
    GPano:FullPanoWidthPixels="{w}"
    GPano:FullPanoHeightPixels="{h}"
    GPano:CroppedAreaLeftPixels="0"
    GPano:CroppedAreaTopPixels="0"
    GPano:InitialViewHeadingDegrees="0"
    GPano:InitialViewPitchDegrees="0"
    GPano:InitialViewRollDegrees="0"
    GPano:InitialHorizontalFOVDegrees="75"
    GPano:StitchingSoftware="make_vr360"
    GPano:PoseHeadingDegrees="0">
   <dc:title><rdf:Alt><rdf:li xml:lang="x-default">{title}</rdf:li></rdf:Alt></dc:title>
  </rdf:Description>
 </rdf:RDF>
</x:xmpmeta>
<?xpacket end="w"?>"""


def _esc(s):
    return (s.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;"))


def strip_xmp(data):
    """去掉已有的 XMP APP1 段，避免重复注入后文件里躺两份。"""
    if data[:2] != b"\xff\xd8":
        raise ValueError("不是 JPEG")
    out = bytearray(data[:2])
    i, n = 2, len(data)
    while i < n - 1:
        if data[i] != 0xFF:
            out += data[i:]
            break
        marker = data[i + 1]
        if marker == 0xDA:          # SOS 之后全是熵编码数据，原样带走
            out += data[i:]
            break
        if marker in (0xD8, 0xD9, 0x01) or 0xD0 <= marker <= 0xD7:
            out += data[i:i + 2]
            i += 2
            continue
        if i + 4 > n:
            out += data[i:]
            break
        seglen = (data[i + 2] << 8) | data[i + 3]
        seg_end = i + 2 + seglen
        seg = data[i:seg_end]
        if marker == 0xE1 and seg[4:4 + len(XMP_SIG)] == XMP_SIG:
            i = seg_end
            continue
        out += seg
        i = seg_end
    return bytes(out)


def _app_end(data):
    """返回第一个非 APPn 段的偏移。

    JFIF 要求 APP0 紧跟 SOI，XMP 规范要求 XMP 落在所有 APPn 之后、
    DQT/SOF 之前；两边都照顾到，插在这个位置最不容易被老解析器忽略。
    """
    i, n = 2, len(data)
    while i < n - 1 and data[i] == 0xFF:
        m = data[i + 1]
        if m == 0xDA:
            break
        if m in (0xD8, 0xD9, 0x01) or 0xD0 <= m <= 0xD7:
            i += 2
            continue
        if not (0xE0 <= m <= 0xEF):
            break
        if i + 4 > n:
            break
        i += 2 + ((data[i + 2] << 8) | data[i + 3])
    return i


def inject_xmp(path, width, height, title, out_path=None):
    with open(path, "rb") as f:
        data = f.read()
    data = strip_xmp(data)
    xmp = XMP_TMPL.format(w=width, h=height, title=_esc(title)).encode("utf-8")
    payload = XMP_SIG + xmp
    if len(payload) + 2 > 0xFFFF:
        raise ValueError("XMP 段过长")
    seg = b"\xff\xe1" + struct.pack(">H", len(payload) + 2) + payload
    at = _app_end(data)
    out = data[:at] + seg + data[at:]
    with open(out_path or path, "wb") as f:
        f.write(out)
    return len(out)


def build(src, dst, width, title, quality, subsampling):
    im = Image.open(src)
    im = im.convert("RGB")
    sw, sh = im.size
    if abs(sw / sh - 2.0) > 0.01:
        raise ValueError("源不是 2:1（%dx%d），先检查投影" % (sw, sh))

    h = width // 2
    if (sw, sh) == (width, h):
        out = im                      # 尺寸正好，别做无谓重采样
    else:
        out = im.resize((width, h), Image.LANCZOS)

    tmp = dst + ".tmp"
    out.save(tmp, format="JPEG", quality=quality, subsampling=subsampling,
             optimize=True, progressive=False)
    if out is not im:
        out.close()
    im.close()

    inject_xmp(tmp, width, h, title, tmp)
    os.replace(tmp, dst)
    return width, h, os.path.getsize(dst)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--width", type=int, required=True)
    ap.add_argument("--title", default="360 panorama")
    ap.add_argument("--quality", type=int, default=90)
    ap.add_argument("--subsampling", type=int, default=2,
                    help="0=4:4:4 1=4:2:2 2=4:2:0")
    a = ap.parse_args()
    w, h, size = build(a.src, a.out, a.width, a.title, a.quality, a.subsampling)
    print("%-46s %5d×%-5d %7.2f MB" % (os.path.basename(a.out), w, h, size / 1048576))


if __name__ == "__main__":
    main()
