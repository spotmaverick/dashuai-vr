#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 app/pano/assets 整理成唯一的全景图仓库。

一条原则：**同一份文件同时服务两个使用方**
  * Web 播放器 pano.js —— 按 <slug>_<tag>.jpg 取贴图
  * 眼镜系统图库       —— 靠内嵌 GPano 元数据自动进 VR

所以每个档位都必须是 baseline JPEG + GPano XMP。之前 assets/ 里给播放器用的是
progressive、无元数据，vr360/ 里才是图库能认的，同一张图存两份，容易搞混。
现在统一：只留 assets/，文件名 <slug>_<8k|4k|1k>.jpg，母版进 assets/master/。

用法：
  python3 sync_assets.py             # 补齐缺失档位 + 重建索引
  python3 sync_assets.py --index     # 只重建索引，不生成图片
"""

import argparse
import html
import json
import os
import re
import struct
import subprocess
import sys

from PIL import Image

Image.MAX_IMAGE_PIXELS = None

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
ASSETS = os.path.join(ROOT, "app/pano/assets")
MASTER = os.path.join(ASSETS, "master")
MANIFEST = os.path.join(ASSETS, "manifest.json")
VIRTUAL360 = os.path.join(ROOT, "app/pano/vr360")

XMP_SIG = b"http://ns.adobe.com/xap/1.0/\x00"

# ---------------------------------------------------------------- 用户配置
#
# 【这里刻意不放任何具体场景名】
# 全景素材可能涉及拍摄者与作品的版权，场景清单不该固化在公开仓库里。
# 场景列表改为从用户自己的 panos.config.json 读（.gitignore 已排除），
# 仓库只附带 panos.config.example.json 模板。
CONFIG = os.path.join(HERE, "panos.config.json")


def load_config():
    """读用户自己的素材清单。

    缺配置就明确报错并给出复制命令，不静默兜底成空列表 ——
    静默兜底会让人误以为脚本坏了。
    """
    if not os.path.exists(CONFIG):
        raise SystemExit(
            "缺少 %s\n"
            "  先复制模板，再填入你自己的场景：\n"
            "    cp tools/720yun/panos.config.example.json tools/720yun/panos.config.json\n"
            "  该配置文件已被 .gitignore 排除，不会入库。"
            % os.path.relpath(CONFIG, ROOT))
    with open(CONFIG, encoding="utf-8") as f:
        cfg = json.load(f)
    if not (cfg.get("scenes") or []):
        raise SystemExit("%s 里 scenes 为空，没有可同步的场景。"
                         % os.path.relpath(CONFIG, ROOT))
    return cfg


# ---- 三项均由配置注入，模块级先留空，main() 里填
SCENES = []        # 有母版的场景，tiers 是对外提供的宽度档位（降序）
MASTER_SRC = {}    # 一次性搬进 assets/master/ 的母版来源（可选）
SEED = {}          # vr360/ 里已带 GPano 的成品，直接搬过来不重压（可选）


def tag(w):
    return "%dk" % int(round(w / 1024.0))


def inspect(path):
    """返回 (宽, 高, baseline?, 有GPano?, cropped 是否等于真实尺寸)"""
    with open(path, "rb") as f:
        data = f.read()
    i, n = 2, len(data)
    sof = None
    while i < n - 1 and data[i] == 0xFF:
        m = data[i + 1]
        if m == 0xDA:
            break
        if m in (0xD8, 0xD9, 0x01) or 0xD0 <= m <= 0xD7:
            i += 2
            continue
        seglen = (data[i + 2] << 8) | data[i + 3]
        if m == 0xC0:
            sof = "baseline"
        if m == 0xC2:
            sof = "progressive"
        i += 2 + seglen
    im = Image.open(path)
    w, h = im.size
    im.close()
    gpano = False
    k = data.find(b"GPano:UsePanoramaViewer")
    if k > 0:
        seg = data[max(0, k - 400):k + 1400].decode("utf-8", "replace")
        if 'UsePanoramaViewer="True"' in seg and 'ProjectionType="equirectangular"' in seg:
            mw = re.search(r'CroppedAreaImageWidthPixels="(\d+)"', seg)
            mh = re.search(r'CroppedAreaImageHeightPixels="(\d+)"', seg)
            gpano = bool(mw and mh and int(mw.group(1)) == w and int(mh.group(1)) == h)
    return w, h, sof, gpano


def good(path, width):
    if not os.path.exists(path) or os.path.getsize(path) == 0:
        return False
    try:
        w, h, sof, gpano = inspect(path)
    except Exception:                                        # noqa: BLE001
        return False
    return gpano and sof == "baseline" and w == width and abs(w / float(h) - 2.0) < 0.005


def ensure_masters():
    """把配置里声明的母版来源搬进 assets/master/。

    原先这里写死了几个具体景点的归档逻辑（某个 17K/25K 大图要挪进 master/），
    那是特定素材的一次性历史遗留。现在统一交给配置的 master_src 字段，
    脚本本身不认识任何景点。
    """
    os.makedirs(MASTER, exist_ok=True)
    for dst, src in MASTER_SRC.items():
        d = os.path.join(ASSETS, dst)
        if not os.path.exists(d) and os.path.exists(src):
            import shutil
            shutil.copy2(src, d)
            print("  母版  %s (%.1f MB)" % (dst, os.path.getsize(d) / 1048576.0))


def seed_from_vr360():
    if not os.path.isdir(VIRTUAL360):
        return
    for src, dst in SEED.items():
        s = os.path.join(VIRTUAL360, src)
        d = os.path.join(ASSETS, dst)
        if not os.path.exists(s):
            continue
        if os.path.exists(d) and os.path.getsize(d) == os.path.getsize(s):
            continue
        import shutil
        shutil.copy2(s, d)
        print("  接入  %-34s ← %s" % (dst, src))


def gen(scene, width):
    dst = os.path.join(ASSETS, "%s_%s.jpg" % (scene["slug"], tag(width)))
    master = os.path.join(ASSETS, scene["master"])
    quality = 90 if width > 4096 else 92
    cmd = [sys.executable, os.path.join(HERE, "make_vr360.py"),
           "--src", master, "--out", dst, "--width", str(width),
           "--title", scene["title"] + " 360 全景", "--quality", str(quality)]
    if width <= 4096:
        cmd += ["--subsampling", "0"]
    subprocess.run(cmd, check=True, capture_output=True)
    return dst


def build():
    print("[1/4] 母版")
    ensure_masters()
    print("[2/4] 接入已有成品")
    seed_from_vr360()

    print("[3/4] 补齐档位")
    for sc in SCENES:
        if not sc.get("master"):
            # 批量抓回来的场景只有成品档位，没有母版可补
            print("  %-8s 跳过（无母版）" % sc["slug"])
            continue
        master = os.path.join(ASSETS, sc["master"])
        if not os.path.exists(master):
            print("  %-8s 跳过（缺母版 %s）" % (sc["slug"], sc["master"]))
            continue
        mw = Image.open(master).size[0]
        for w in sc["tiers"]:
            if w > mw:
                print("  %-8s %-5s 超过母版 %d，跳过" % (sc["slug"], tag(w), mw))
                continue
            p = os.path.join(ASSETS, "%s_%s.jpg" % (sc["slug"], tag(w)))
            if good(p, w):
                print("  %-8s %-5s 已就绪 %.1f MB" % (sc["slug"], tag(w), os.path.getsize(p) / 1048576.0))
                continue
            gen(sc, w)
            print("  %-8s %-5s 生成   %.1f MB" % (sc["slug"], tag(w), os.path.getsize(p) / 1048576.0))

    print("[4/4] 索引")
    write_manifest()
    write_index()


def write_manifest():
    prev = {}
    if os.path.exists(MANIFEST):
        try:
            with open(MANIFEST, encoding="utf-8") as f:
                prev = {x["slug"]: x for x in json.load(f).get("scenes", [])}
        except Exception:                                    # noqa: BLE001
            prev = {}
    curated = {sc["slug"] for sc in SCENES}
    out = []
    for sc in SCENES:
        tiers = []
        for w in sc["tiers"]:
            p = os.path.join(ASSETS, "%s_%s.jpg" % (sc["slug"], tag(w)))
            if not os.path.exists(p):
                continue
            if not good(p, w):
                continue
            tiers.append({"tag": tag(w).upper(), "w": w, "h": w // 2,
                          "file": os.path.basename(p),
                          "bytes": os.path.getsize(p)})
        if not tiers:
            continue
        out.append({"slug": sc["slug"], "title": sc["title"], "note": sc.get("note", ""),
                    "group": sc.get("group", "精选"),
                    "thumb": "%s_1k.jpg" % sc["slug"], "tiers": tiers})
    # 批量抓回来的场景由 batch_720yun.py 登记，这里原样保留
    for slug, e in prev.items():
        if slug not in curated:
            out.append(e)

    # 720yun 的作品名里混着 HTML 实体（"The Taaras Beach &amp;Spa Resort"），
    # 直接写进页面会原样显示成 &amp;。每次重建都统一洗一遍，幂等。
    for sc in out:
        sc["title"] = html.unescape(sc.get("title") or "")
        sc["note"] = html.unescape(sc.get("note") or "")
        sc["group"] = html.unescape(sc.get("group") or "精选")

    tmp = MANIFEST + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump({"scenes": out}, f, ensure_ascii=False, indent=1)
    os.replace(tmp, MANIFEST)
    return out


PAGE = """<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, user-scalable=no">
<meta name="theme-color" content="#080b09">
<title>360\u00b0 全景图 \u00b7 下载</title>
<link rel="icon" href="data:,">
<link rel="stylesheet" href="play.css">
<style>
  * {{ margin: 0; padding: 0; box-sizing: border-box; }}
  body {{
    background: #080b09; color: #e9eee7;
    font-family: "PingFang SC", "Microsoft YaHei", system-ui, sans-serif;
    -webkit-font-smoothing: antialiased;
    padding: 24px 20px 48px;
  }}
  .wrap {{ max-width: 920px; margin: 0 auto; }}
  h1 {{ font-size: 25px; letter-spacing: .05em; font-weight: 600; }}
  h1 i {{ font-style: normal; color: #c9a96a; }}
  .sub {{ color: #8f9a8d; font-size: 15px; margin-top: 7px; line-height: 1.65; }}
  .tip {{
    margin: 18px 0 24px; padding: 15px 17px;
    background: #101511; border-left: 3px solid #c9a96a;
    font-size: 15px; line-height: 1.9; color: #b3bdb0;
  }}
  .tip b {{ color: #e9eee7; font-weight: 600; }}
  .tip .k {{ color: #c9a96a; }}
  .card {{
    display: flex; align-items: center;
    background: #0e1310; border: 1px solid #1c241d;
    margin-bottom: 12px; padding: 12px;
  }}
  .thumb {{
    width: 200px; height: 100px; flex: 0 0 200px;
    display: block; background: #050706; border: 1px solid #1a211a;
    position: relative;
  }}
  .thumb img {{ width: 100%; height: 100%; display: block; }}
  .thumb::after {{
    content: "\\25b6"; position: absolute; right: 7px; bottom: 6px;
    padding: 3px 8px; background: rgba(6,9,7,.72);
    border: 1px solid rgba(201,169,106,.55);
    color: #f0dfbc; font-size: 12px; line-height: 1.4; letter-spacing: .06em;
  }}
  .thumb:hover::after {{ background: #c9a96a; color: #10140f; border-color: #c9a96a; }}
  .info {{ margin-left: 16px; flex: 1; min-width: 0; }}
  .name {{ font-size: 19px; font-weight: 600; letter-spacing: .03em; }}
  .meta {{ font-size: 13.5px; color: #7f8a7c; margin-top: 5px; letter-spacing: .02em; }}
  .btns {{ margin-top: 11px; }}
  .btn {{
    display: inline-block; padding: 13px 22px; margin-right: 10px; margin-bottom: 4px;
    background: #182117; color: #d8e2d2; text-decoration: none;
    border: 1px solid #2c3a2a; font-size: 16px; letter-spacing: .03em;
    font-family: inherit; line-height: 1.25; cursor: pointer;
  }}
  .btn.hi {{ background: #c9a96a; color: #10140f; border-color: #c9a96a; font-weight: 600; }}
  .btn.play {{
    background: #1b2418; color: #ecd9ae; border-color: #6d5b32; font-weight: 600;
  }}
  .btn.play:hover {{ background: #24301f; border-color: #c9a96a; color: #fff4dc; }}
  .btn:active {{ opacity: .6; }}
  .grp {{
    margin: 26px 0 12px; padding-bottom: 9px; border-bottom: 1px solid #202a1f;
    font-size: 15px; color: #c9a96a; letter-spacing: .08em;
  }}
  .grp i {{ font-style: normal; color: #6f7a68; margin-left: 8px; font-size: 13px; letter-spacing: .02em; }}
  .all {{
    margin: 26px 0 0; padding: 16px 18px; background: #0d120e;
    border: 1px dashed #2a3528; font-size: 14px; color: #9aa596; line-height: 1.9;
  }}
  .all a {{
    display: inline-block; margin-top: 8px; padding: 11px 20px;
    background: #1c261a; color: #dfe8d9; text-decoration: none;
    border: 1px solid #35452f; font-size: 14px;
  }}
  .foot {{ margin-top: 24px; color: #6f7a68; font-size: 13px; line-height: 1.95; }}
  .foot code {{ color: #8d9a87; font-family: ui-monospace, Menlo, monospace; }}
  @media (max-width: 640px) {{
    body {{ padding: 16px 12px 36px; }}
    .card {{ display: block; }}
    .thumb {{ width: 100%; height: auto; flex: none; }}
    .thumb img {{ height: auto; }}
    .info {{ margin: 12px 0 0; }}
    .btn {{ padding: 12px 16px; }}
  }}
</style>
</head>
<body>
<div class="wrap">

  <h1>360\u00b0 全景图 <i>\u00b7</i> 下载</h1>
  <p class="sub">下载到眼镜里，用系统自带的「文件管理 \u2192 图片」打开，会自动进入 VR 模式。</p>

  <div class="tip">
    <b>先看再下</b>：点任意一张卡片上的 <span class="k">\u25b6 在网页里看</span>（或直接点缩略图），
    不下载也能在浏览器里环视、切档位、进 VR 分屏；卡上写着每档的真实像素和体积，挑好了再下。<br>
    <b>放进去的三步</b><br>
    \u2460 在这台设备的浏览器里点下面的 <span class="k">下载</span> 按钮，文件会存到 <code>Download</code> 文件夹；<br>
    \u2461 打开「文件管理 \u2192 图片」（或「下载」），找到刚下的文件点开；<br>
    \u2462 系统认出是全景图后自动切成沉浸球面，转头即可环视，不用装任何播放器。<br>
    <b>选哪一档</b>：PICO 4 / Neo3 选 <span class="k">8K</span>；PICO G2 这类老机器先试 <span class="k">4K</span>。
    <span class="k">16K</span> 是 GPU 贴图上限（16384），比它更大的图一律打不开，只有新机器可能吃下。
  </div>

{cards}

  <div class="all">
    想先在网页里挨个看一遍：<a href="play.html">打开播放列表</a>
    <br>
    想在电脑上一次拷进去：把 8K 全部打成压缩包，解压后整个文件夹拖到眼镜的 <code>Pictures</code> 或 <code>Download</code> 即可。
    <br><a href="all_360_8k.zip" download>打包下载 8K</a>
  </div>

  <div class="foot">
    全部文件都在本目录（<code>/pano/assets/</code>），每张都内嵌 GPano 元数据
    （<code>ProjectionType=equirectangular</code>），2:1 等距柱状、baseline 编码，未经过任何裁剪。<br>
    文件名里的 <code>16k/12k/8k/4k</code> 是宽度档位；<code>master/</code> 子目录放的是超限母版，不要直接下载。<br>
    如果某张打开后仍是平面长图，说明该固件的图库不看元数据，只能装第三方全景浏览器打开。
  </div>

</div>
<script>window.PANO_DATA={pano_data};</script>
<script src="play.js"></script>
</body>
</html>
"""

CARD = """  <div class="card">
    <a class="thumb" href="?pv={slug}" data-pv="{slug}"><img src="{thumb}" alt=""></a>
    <div class="info">
      <div class="name">{title}</div>
      <div class="meta">{meta}</div>
      <div class="btns">
{btns}
      </div>
    </div>
  </div>"""


def mb(n):
    return "%.1f MB" % (n / 1048576.0)


def pano_data_json(data):
    """把场景表塞进 HTML。

    播放器原来 fetch('manifest.json')，在一体机浏览器 / 直接用 file:// 打开时会被拦，
    表现就是「点了没反应」。内联之后播放器只依赖这份内存数据，网络只用来取图。
    `</` 必须转义，否则场景名里一旦出现 </script> 就把页面截断了。"""
    scenes = []
    for sc in data["scenes"]:
        scenes.append({
            "slug": sc["slug"],
            "title": sc["title"],
            "group": sc.get("group") or "精选",
            "thumb": sc["thumb"],
            "tiers": [{"tag": t["tag"], "w": t["w"], "h": t["h"],
                       "file": t["file"], "bytes": t["bytes"]} for t in sc["tiers"]],
        })
    s = json.dumps({"scenes": scenes}, ensure_ascii=False, separators=(",", ":"))
    return s.replace("</", "<\\/")


def write_index():
    with open(MANIFEST, encoding="utf-8") as f:
        data = json.load(f)

    # 按 group 聚合，保持首次出现的顺序；精选永远排最前
    groups = {}
    for sc in data["scenes"]:
        groups.setdefault(sc.get("group") or "精选", []).append(sc)
    ordered = []
    if "精选" in groups:
        ordered.append("精选")
    ordered += [g for g in groups if g != "精选"]

    blocks = []
    total = 0
    for g in ordered:
        items = groups[g]
        total += len(items)
        head = '  <div class="grp">%s<i>%d 个场景</i></div>' % (g, len(items)) if len(ordered) > 1 else ""
        body = []
        for sc in items:
            body.append(card_html(sc))
        blocks.append((head + "\n" if head else "") + "\n".join(body))

    html = PAGE.format(cards="\n\n".join(blocks), pano_data=pano_data_json(data))
    p = os.path.join(ASSETS, "index.html")
    with open(p, "w", encoding="utf-8") as f:
        f.write(html)
    print("  写入 %s（%d 组 / %d 个场景）" % (os.path.relpath(p, ROOT), len(ordered), total))


def card_html(sc):
    if True:
        tiers = sc["tiers"]
        meta = "　／　".join("%s %d×%d · %s" % (t["tag"], t["w"], t["h"], mb(t["bytes"]))
                            for t in tiers)
        btns = ['        <button type="button" class="btn play" data-pv="%s">&#9654; 在网页里看</button>'
                % sc["slug"]]
        for i, t in enumerate(tiers):
            cls = ' class="btn hi"' if i == 0 else ' class="btn"'
            btns.append('        <a%s href="%s" download>下载 %s</a>' % (cls, t["file"], t["tag"]))
        return CARD.format(slug=sc["slug"], thumb=sc["thumb"],
                           title=sc["title"], meta=meta, btns="\n".join(btns))


def apply_config(cfg):
    """把用户配置灌进模块级变量。

    用 global 而不是全场传参，是为了让 build()/write_manifest() 这些既有函数
    签名保持不变 —— 少改一处就少一处出错的机会。
    """
    global SCENES, MASTER_SRC, SEED
    SCENES = cfg.get("scenes") or []
    MASTER_SRC = cfg.get("master_src") or {}
    SEED = cfg.get("seed") or {}
    for i, sc in enumerate(SCENES):
        # master 允许为空：批量抓回来的场景只有成品档位，没有母版，靠补档时跳过
        need = [k for k in ("slug", "title", "tiers") if not sc.get(k)]
        if need:
            raise SystemExit("scenes[%d] 缺少字段：%s" % (i, ", ".join(need)))
        master = sc.get("master")
        if master and not str(master).startswith("master/"):
            raise SystemExit("scenes[%d].master 必须放在 master/ 下（现在是 %r）"
                             % (i, master))
    print("  配置  %d 个场景（%s）"
          % (len(SCENES), os.path.relpath(CONFIG, ROOT)))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--index", action="store_true", help="只重建 manifest 与下载页")
    a = ap.parse_args()
    apply_config(load_config())
    if a.index:
        write_manifest()
        write_index()
    else:
        build()


if __name__ == "__main__":
    main()
