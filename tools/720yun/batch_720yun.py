#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 720yun 上整批作品的全部场景抓成 16K 以内的全景图，落进 app/pano/assets/。

和单张流程的区别：
  * 一次跑几十个场景，必须能断点续跑 —— 每步状态写进 .cache/batch_state.json
  * 命名 <作品别名>_<两位序号>_<档位>.jpg，例 redang_07_16k.jpg
  * 每完成一个场景就刷新 manifest.json 与下载页，中途停了页面也是可用的

用法：
  python3 batch_720yun.py              # 跑完计划里的全部场景
  python3 batch_720yun.py --only redang
  python3 batch_720yun.py --limit 2    # 只跑前两个（试跑用）
"""

import argparse
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor

from PIL import Image

Image.MAX_IMAGE_PIXELS = None

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
ASSETS = os.path.join(ROOT, "app/pano/assets")
WORK = "/tmp/batchout"
CACHE = os.path.join(ROOT, ".cache")
STATE = os.path.join(CACHE, "batch_state.json")
PLAN = os.path.join(HERE, "plan_720yun.json")

UA = ("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 "
      "(KHTML, like Gecko) Chrome/150.0.0.0 Safari/537.36")
REF = "https://www.720yun.com/"
FACES = ("f", "l", "r", "b", "u", "d")
TILE = 512
MAX_SIDE = 16384

# ---------------------------------------------------------------- 用户配置
#
# 【这里刻意不放任何具体作品名】
# 720yun 作品有明确的作者与版权，把「作品 ID → 名称」的对照表固化在
# 公开仓库里等于公开一份作品清单。改由用户自己的 panos.config.json 提供。
CONFIG = os.path.join(HERE, "panos.config.json")
ALIAS = {}          # 作品 ID → (文件前缀, 显示名)，由 apply_config() 注入


def apply_config():
    if not os.path.exists(CONFIG):
        raise SystemExit(
            "缺少 %s\n"
            "  先复制模板：cp tools/720yun/panos.config.example.json tools/720yun/panos.config.json\n"
            "  在 batch_links 填作品链接、aliases 填「作品 ID → [前缀, 显示名]」。"
            % os.path.relpath(CONFIG, ROOT))
    with open(CONFIG, encoding="utf-8") as f:
        cfg = json.load(f)
    aliases = cfg.get("aliases") or {}
    for k, v in aliases.items():
        if k.startswith("_"):
            continue
        if not (isinstance(v, (list, tuple)) and len(v) == 2):
            raise SystemExit("aliases[%r] 必须是 [文件前缀, 显示名]" % k)
    global ALIAS
    ALIAS = {k: tuple(v) for k, v in aliases.items() if not k.startswith("_")}
    ALIAS.setdefault("__mobile__", ("mobile", "单层六面"))
    print("  配置  别名 %d 条（%s）" % (len(ALIAS), os.path.relpath(CONFIG, ROOT)))


def log(*a):
    print(*a, flush=True)


# ------------------------------------------------------------------ 网络

def _get(url, timeout=25, retries=3):
    last = None
    for i in range(retries):
        try:
            req = urllib.request.Request(url, headers={
                "User-Agent": UA, "Referer": REF,
                "Accept": "image/jpeg,image/*,*/*;q=0.8"})
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return r.read()
        except urllib.error.HTTPError as e:
            if e.code == 404:
                return None
            last = e.code
        except Exception as e:                               # noqa: BLE001
            last = str(e)
        time.sleep(0.5 * (i + 1))
    raise RuntimeError("GET 失败 %s (%s)" % (url, last))


def tile_url(base, level, face, row, col, pad):
    if pad:
        return "%s/%s/%s/%02d/%s_%s_%02d_%02d.jpg" % (base, face, level, row, level, face, row, col)
    return "%s/%s/%s/%d/%s_%s_%d_%d.jpg" % (base, face, level, row, level, face, row, col)


def _jpeg(b):
    """越界的切片偶尔不是 404，而是 200 的 HTML 错误页，必须看文件头。"""
    return bool(b) and b[:2] == b"\xff\xd8" and b[-2:] == b"\xff\xd9"


def probe(base, face_hint=None):
    """返回 (level, pad, face)。补零规则只能实测 —— 同一站点两套命名并存。"""
    pad = None
    for p in (True, False):
        if _jpeg(_get(tile_url(base, "l1", "f", 1, 1, p))):
            pad = p
            break
    if pad is None:
        raise RuntimeError("l1 取不到，两种命名都试过了")

    level = None
    for k in (6, 5, 4, 3, 2, 1):
        lv = "l%d" % k
        if _jpeg(_get(tile_url(base, lv, "f", 1, 1, pad))):
            level = lv
            break
    if level is None:
        raise RuntimeError("找不到可用层级")

    if face_hint:
        n = int(face_hint) // TILE + (1 if int(face_hint) % TILE else 0)
        if _jpeg(_get(tile_url(base, level, "f", 1, n, pad))):
            return level, pad, int(face_hint)

    for m in range(14, 1, -1):
        d = _get(tile_url(base, level, "f", 1, m, pad))
        if _jpeg(d):
            with open("/tmp/_probe.jpg", "wb") as f:
                f.write(d)
            wl = Image.open("/tmp/_probe.jpg").size[0]
            return level, pad, (m - 1) * TILE + wl
    raise RuntimeError("网格探测失败（%s 层级上找不到有效末列）" % level)


def dl(url, dst):
    if os.path.exists(dst) and os.path.getsize(dst) > 0:
        return True
    tmp = dst + ".part"
    for _ in range(3):
        r = subprocess.run(["curl", "-sS", "-A", UA, "-H", "Referer: " + REF,
                            "--max-time", "30", "-o", tmp, "-w", "%{http_code}", url],
                           capture_output=True, text=True)
        if r.stdout.strip() == "200" and os.path.exists(tmp) and os.path.getsize(tmp) > 0:
            os.replace(tmp, dst)
            return True
        if os.path.exists(tmp):
            os.remove(tmp)
        time.sleep(0.7)
    return False


def grab_tiles(base, level, face, pad, dest):
    os.makedirs(dest, exist_ok=True)
    n = face // TILE + (1 if face % TILE else 0)
    jobs = [(tile_url(base, level, f, v, h, pad), os.path.join(dest, "%s_%02d_%02d.jpg" % (f, v, h)))
            for f in FACES for v in range(1, n + 1) for h in range(1, n + 1)]
    with ThreadPoolExecutor(8) as ex:
        res = list(ex.map(lambda a: dl(*a), jobs))
    miss = res.count(False)
    if miss:
        raise RuntimeError("切片缺 %d/%d" % (miss, len(jobs)))
    return len(jobs)


def grab_faces(base, dest):
    os.makedirs(dest, exist_ok=True)
    paths = {}
    for f in FACES:
        p = os.path.join(dest, "face_%s.jpg" % f)
        if not dl("%s/mobile_%s.jpg" % (base, f), p):
            raise RuntimeError("面图下载失败 " + f)
        paths[f] = p
    return paths


# ------------------------------------------------------------------ 转换

def convert(tiles_or_faces, face, width, outdir, mobile=False):
    w, h = width, width // 2
    cmd = [sys.executable, os.path.join(HERE, "cube2equirect.py")]
    if mobile:
        cmd += ["--faces", ",".join(tiles_or_faces[f] for f in FACES)]
    else:
        cmd += ["--tiles", tiles_or_faces]
    cmd += ["--face-size", str(face), "--out", outdir,
            "--width", str(w), "--height", str(h), "--quality", "92", "--strip", "128"]
    subprocess.run(cmd, check=True, capture_output=True)
    p = os.path.join(outdir, "equirect_%dx%d.jpg" % (w, h))
    if not os.path.exists(p):
        raise RuntimeError("转换产物缺失")
    return p


def emit(src, out, width, title):
    q = 90 if width > 4096 else 92
    cmd = [sys.executable, os.path.join(HERE, "make_vr360.py"),
           "--src", src, "--out", out, "--width", str(width),
           "--title", title, "--quality", str(q)]
    if width <= 4096:
        cmd += ["--subsampling", "0"]
    subprocess.run(cmd, check=True, capture_output=True)


# ------------------------------------------------------------------ 状态

def load_json(p, default):
    if os.path.exists(p):
        with open(p, encoding="utf-8") as f:
            return json.load(f)
    return default


def save_json(p, obj):
    os.makedirs(os.path.dirname(p), exist_ok=True)
    tmp = p + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=1)
    os.replace(tmp, p)


def tag(w):
    return "%dk" % int(round(w / 1024.0))


def tiers_for(width):
    out = [width]
    for w in (8192, 4096, 1024):
        if w < width:
            out.append(w)
    return out


# ------------------------------------------------------------------ 单场景

def build(sc, st):
    key = sc["key"]
    full = sc["group_title"] + " · " + sc["name"] if sc["name"] else sc["group_title"]
    workdir = os.path.join(WORK, key)
    os.makedirs(workdir, exist_ok=True)
    info = st.setdefault(key, {})
    log("\n[%s] %s" % (key, full))

    if info.get("done"):
        log("    已完成，跳过")
        return

    t0 = time.time()
    mobile = sc["src"] == "mobile"
    face = info.get("face")
    # 判断顺序有讲究：必须**先探切片**，探不到才退回整面。
    # 多层级作品同样带着一套 mobile_*.jpg（预览用），拿它当判据会把好端端的
    # 16K 场景降成 2500px 的整面图 —— 一批多层级的作品就差点栽在这上面。
    if not mobile and not (face and info.get("level")):
        try:
            level, pad, face = probe(sc["base"], face)
            info.update({"level": level, "pad": pad, "face": face})
            save_json(STATE, st)
            log("    探测 %s pad=%s 面=%d" % (level, pad, face))
        except RuntimeError:
            if not _jpeg(_get(sc["base"] + "/mobile_f.jpg")):
                raise
            mobile = True
            log("    无切片层级，退回单层六面图")
    if mobile:
        faces = grab_faces(sc["base"], os.path.join(workdir, "faces"))
        face = Image.open(faces["f"]).size[0]
        info["face"] = face
        log("    面图 %dpx" % face)
    else:
        tiles = os.path.join(workdir, "tiles")
        n = grab_tiles(sc["base"], info["level"], face, info["pad"], tiles)
        log("    切片 %d 片" % n)

    width = min(face * 4, MAX_SIDE)
    width -= width % 2
    eq = convert(faces if mobile else tiles, face, width, workdir, mobile=mobile)
    log("    等距柱状 %d×%d" % (width, width // 2))

    made = []
    for w in tiers_for(width):
        out = os.path.join(ASSETS, "%s_%s.jpg" % (key, tag(w)))
        if not (os.path.exists(out) and os.path.getsize(out) > 0):
            emit(eq, out, w, full + " 360 全景")
        made.append((w, out))
        log("    %-4s %.1f MB" % (tag(w).upper(), os.path.getsize(out) / 1048576.0))

    # 登记进 manifest（先读现网，再插自己，避免覆盖别的场景）
    with open(os.path.join(ASSETS, "manifest.json"), encoding="utf-8") as f:
        mf = json.load(f)
    entry = {
        "slug": key, "title": re.sub(r"\\+", " · ", sc["name"] or sc["group_title"]),
        "note": sc["group_title"], "group": sc["group_title"],
        "thumb": "%s_1k.jpg" % key,
        "tiers": [{"tag": tag(w).upper(), "w": w, "h": w // 2,
                   "file": os.path.basename(p), "bytes": os.path.getsize(p)}
                  for w, p in sorted(made, reverse=True)],
    }
    scenes = [s for s in mf["scenes"] if s["slug"] != key]
    scenes.append(entry)
    mf["scenes"] = scenes
    save_json(os.path.join(ASSETS, "manifest.json"), mf)

    info["done"] = True
    info["w"] = width
    info["secs"] = round(time.time() - t0)
    save_json(STATE, st)
    log("    完成 %ds" % info["secs"])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--only", help="只跑某个作品别名")
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--index-only", action="store_true")
    a = ap.parse_args()

    if a.index_only:
        sys.path.insert(0, HERE)
        import sync_assets
        sync_assets.apply_config(sync_assets.load_config())
        sync_assets.write_manifest()
        sync_assets.write_index()
        return

    apply_config()
    plan = load_json(PLAN, None)
    if plan is None:
        raise SystemExit("缺少 %s" % PLAN)

    groups = {}
    for item in plan["items"]:
        alias, gtitle = ALIAS.get(item["tour"], (item["tour"], item.get("tour_title", "")))
        item["group"] = alias
        item["group_title"] = gtitle
        item["key"] = "%s_%02d" % (alias, item["idx"])
        groups.setdefault(alias, []).append(item)

    items = plan["items"]
    if a.only:
        items = [i for i in items if i["group"] == a.only]
    if a.limit:
        items = items[:a.limit]

    st = load_json(STATE, {})
    log("计划 %d 个场景，其中已完成 %d 个" % (len(items), sum(1 for i in items if st.get(i["key"], {}).get("done"))))

    fail = []
    for i, sc in enumerate(items, 1):
        log("\n=== %d/%d ===" % (i, len(items)))
        try:
            build(sc, st)
        except Exception as e:                               # noqa: BLE001
            log("    失败：%s" % e)
            fail.append((sc["key"], str(e)[:120]))
            st.setdefault(sc["key"], {})["error"] = str(e)[:300]
            save_json(STATE, st)
        # 每个场景之后刷新页面，中途看也是完整的
        try:
            sys.path.insert(0, HERE)
            import sync_assets
            sync_assets.write_index()
        except Exception as e:                               # noqa: BLE001
            log("    索引刷新失败 %s" % e)

    log("\n全部结束：成功 %d，失败 %d" % (len(items) - len(fail), len(fail)))
    for k, v in fail:
        log("  失败 %s  %s" % (k, v))


if __name__ == "__main__":
    main()
