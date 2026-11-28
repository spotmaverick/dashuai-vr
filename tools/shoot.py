#!/usr/bin/env python3
"""本地验收工具：用 Chrome DevTools Protocol 打开页面、注入脚本、截图并收集控制台日志。

用法:
  python3 tools/shoot.py --url http://127.0.0.1:8000/?auto=1 --out /tmp/shot.png \
      [--wait 6] [--js "location.href='...'"] [--w 1440] [--h 900]
"""
import argparse
import json
import os
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request

import websocket

CHROME = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
PORT = 9333


def cdp_http(path):
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}{path}", timeout=10) as r:
        return json.loads(r.read().decode())


def wait_port(timeout=40):
    t0 = time.time()
    while time.time() - t0 < timeout:
        try:
            cdp_http("/json/version")
            return True
        except Exception:
            time.sleep(0.4)
    return False


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--wait", type=float, default=6.0)
    ap.add_argument("--js", default="")
    ap.add_argument("--w", type=int, default=1440)
    ap.add_argument("--h", type=int, default=900)
    ap.add_argument("--mobile", action="store_true")
    args = ap.parse_args()

    subprocess.run(["pkill", "-9", "-f", "chrome-cdp-"], capture_output=True)
    time.sleep(0.8)
    prof = tempfile.mkdtemp(prefix="chrome-cdp-")
    proc = subprocess.Popen([
        CHROME, "--headless", f"--remote-debugging-port={PORT}",
        f"--user-data-dir={prof}", "--no-first-run", "--no-default-browser-check",
        "--no-sandbox", "--disable-breakpad", "--disable-crash-reporter",
        "--enable-unsafe-swiftshader", "--remote-allow-origins=*",
        # 别再加 --use-gl=angle / --use-angle=swiftshader：Chrome 150 上这套组合
        # 会让渲染进程直接崩掉（CDP 报 Connection to remote host was lost）。
        # 现在默认就是 SwiftShader 软渲染，WebGL 照样可用。
        "--hide-scrollbars", f"--window-size={args.w},{args.h}",
        "about:blank",
    ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    logs = []
    try:
        if not wait_port():
            raise SystemExit("Chrome DevTools 未就绪")
        # 新建标签页（新版必须用 PUT）
        req = urllib.request.Request(f"http://127.0.0.1:{PORT}/json/new?{urllib.parse.quote(args.url, safe='')}", method="PUT")
        tab = json.loads(urllib.request.urlopen(req, timeout=10).read().decode())

        ws = websocket.create_connection(tab["webSocketDebuggerUrl"], timeout=60, suppress_origin=True)
        mid = [0]

        def send(method, params=None):
            mid[0] += 1
            ws.send(json.dumps({"id": mid[0], "method": method, "params": params or {}}))
            while True:
                msg = json.loads(ws.recv())
                if msg.get("method") == "Runtime.consoleAPICalled":
                    parts = [str(a.get("value", a.get("description", ""))) for a in msg["params"]["args"]]
                    logs.append(" ".join(parts))
                elif msg.get("method") == "Runtime.exceptionThrown":
                    d = msg["params"]["exceptionDetails"]
                    logs.append("EXCEPTION: " + d.get("text", "") + " " + str(d.get("exception", {}).get("description", ""))[:400])
                elif msg.get("method") == "Log.entryAdded":
                    e = msg["params"]["entry"]
                    if e.get("level") in ("error", "warning"):
                        logs.append(f"LOG[{e['level']}]: {e.get('text','')[:300]}")
                elif msg.get("id") == mid[0]:
                    return msg

        send("Page.enable")
        send("Runtime.enable")
        send("Log.enable")
        send("Emulation.setDeviceMetricsOverride", {"width": args.w, "height": args.h, "deviceScaleFactor": 1, "mobile": args.mobile})
        send("Page.navigate", {"url": args.url})
        time.sleep(args.wait)
        if args.js:
            r = send("Runtime.evaluate", {"expression": args.js, "awaitPromise": True, "returnByValue": True})
            print("eval:", json.dumps(r.get("result", {}).get("result", {}), ensure_ascii=False)[:400])
            time.sleep(2.5)
        shot = send("Page.captureScreenshot", {"format": "png", "captureBeyondViewport": False})
        if "result" not in shot:
            print("capture failed:", json.dumps(shot, ensure_ascii=False)[:500])
            return
        import base64
        with open(args.out, "wb") as f:
            f.write(base64.b64decode(shot["result"]["data"]))
        print("saved", args.out, os.path.getsize(args.out), "bytes")
    finally:
        try:
            proc.terminate()
        except Exception:
            pass
        if logs:
            print("--- console ---")
            for l in logs[:25]:
                print(l[:300])


if __name__ == "__main__":
    main()
