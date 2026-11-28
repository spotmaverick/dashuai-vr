#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""批量解析 720yun 链接，列出每个作品的全部场景与最高层级。

/t/{tid}  页面内嵌 <krpano> XML，场景与 level 宽度都写在里面。
/vr/{tid} 是作品集页，只有 window.json 指向场景索引；
          JSON 里给的是 materialId 与 cdnDomain，层级得靠探测。

输出一份 JSON 清单供后续下载使用。
"""

import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

UA = ("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) "
      "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/150.0.0.0 Safari/537.36")
REFERER = "https://www.720yun.com/"

# ---------------------------------------------------------------- 用户配置
#
# 【这里刻意不放任何具体作品链接】作品有作者与版权，链接清单不该固化在
# 公开仓库。改由用户自己的 panos.config.json 的 batch_links 字段提供。
CONFIG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "panos.config.json")


def load_links():
    if not os.path.exists(CONFIG):
        raise SystemExit(
            "缺少 %s\n"
            "  先复制模板：cp tools/720yun/panos.config.example.json tools/720yun/panos.config.json\n"
            "  在 batch_links 里填入你要抓的作品链接。" % CONFIG)
    with open(CONFIG, encoding="utf-8") as f:
        cfg = json.load(f)
    links = [x for x in (cfg.get("batch_links") or []) if isinstance(x, str) and x.strip()]
    if not links:
        raise SystemExit("%s 里 batch_links 为空。" % CONFIG)
    return links


def get(url, timeout=30, retries=3):
    last = None
    for i in range(retries):
        try:
            req = urllib.request.Request(url, headers={
                "User-Agent": UA,
                "Referer": REFERER,
                "Accept": "text/html,application/json,*/*;q=0.8",
                "Accept-Language": "zh-CN,zh;q=0.9",
            })
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return r.read().decode("utf-8", "replace")
        except urllib.error.HTTPError as e:
            last = "HTTP %s" % e.code
        except Exception as e:            # noqa: BLE001
            last = str(e)
        time.sleep(1.2 * (i + 1))
    raise RuntimeError("抓取失败 %s (%s)" % (url, last))


def tidy_title(s):
    s = re.sub(r"\s+", " ", s or "").strip()
    return s[:60]


def parse_t(html, tid):
    m = re.search(r"<krpano[^>]*>(.*?)</krpano>", html, re.S)
    if not m:
        raise RuntimeError("页面里没有 krpano 块")
    body = m.group(1)
    t = re.search(r"<title>(.*?)</title>", html, re.S)
    tour_title = tidy_title(t.group(1)) if t else tid
    out = []
    for blk in re.split(r"(?=<scene\b)", body):
        h = re.match(r"<scene\b([^>]*)>", blk)
        if not h:
            continue
        attrs = dict(re.findall(r'(\w+)="([^"]*)"', h.group(1)))
        levels = []
        for mm in re.finditer(r'<level tiledimagewidth="(\d+)"[^>]*>\s*<cube url="([^"]+)"', blk):
            levels.append({"w": int(mm.group(1)), "tmpl": mm.group(2)})
        if not levels:
            continue
        levels.sort(key=lambda x: -x["w"])
        cdn = re.search(r"cdnDomain(\d+)", levels[0]["tmpl"])
        # 把 %$cdnDomainN% 换成真实域名，其余占位符原样保留
        tmpl = re.sub(r"%\$cdnDomain\d+%", "https://ssl-panoimg%s.720static.com" % (cdn.group(1) if cdn else "1"),
                      levels[0]["tmpl"])
        out.append({
            "tour": tid,
            "tour_title": tour_title,
            "scene_id": attrs.get("scene_id") or attrs.get("name", "").replace("s_", ""),
            "pano_id": attrs.get("pano_id"),
            "cdn": int(cdn.group(1)) if cdn else None,
            "levels": [x["w"] for x in levels],
            "tmpl": tmpl,
            "src": "/t/",
        })
    return out


def parse_vr(html, tid):
    t = re.search(r"<title>(.*?)</title>", html, re.S)
    tour_title = tidy_title(t.group(1)) if t else tid
    m = re.search(r'window\.json\s*=\s*"([^"]+)"', html)
    if not m:
        raise RuntimeError("没找到 window.json")
    jurl = "https://player-t.720static.com/" + m.group(1).lstrip("/")
    data = json.loads(get(jurl))
    name = data.get("name") or tour_title
    out = []
    for s in data.get("scenes", []):
        path = (s.get("path") or "").rstrip("/")
        if not path:
            continue
        out.append({
            "tour": tid,
            "tour_title": tidy_title(name),
            "scene_id": str(s.get("id")),
            "pano_id": path.split("/")[-1],
            "scene_name": tidy_title(s.get("name")),
            "cdn": s.get("cdnDomain"),
            "levels": [],                 # 待探测
            "base": "https://ssl-panoimg%s.720static.com%s/imgs" % (s.get("cdnDomain"), path),
            "src": "/vr/",
        })
    return out


def main():
    links = load_links()
    scenes = []
    for link in links:
        kind = "/vr/" if "/vr/" in link else "/t/"
        tid = link.rstrip("/").split("/")[-1].split("?")[0]
        try:
            html = get(link)
            got = parse_vr(html, tid) if kind == "/vr/" else parse_t(html, tid)
        except Exception as e:            # noqa: BLE001
            print("!! %-46s %s" % (link, e))
            continue
        print("%-46s %-22s %d 场景  %s" % (
            link, "[" + kind + "]", len(got),
            " / ".join("%s:%s" % (g.get("scene_name") or g["scene_id"], g["levels"] or "?") for g in got[:4])))
        scenes.extend(got)
        time.sleep(1.0)

    os.makedirs("/tmp/batch", exist_ok=True)
    with open("/tmp/batch/plan.json", "w", encoding="utf-8") as f:
        json.dump(scenes, f, ensure_ascii=False, indent=1)
    print("\n合计 %d 个场景 → /tmp/batch/plan.json" % len(scenes))
    print("其中 /t/ %d 个（层级已知）、/vr/ %d 个（层级待探测）" % (
        sum(1 for s in scenes if s["src"] == "/t/"),
        sum(1 for s in scenes if s["src"] == "/vr/")))


if __name__ == "__main__":
    main()
