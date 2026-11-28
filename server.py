#!/usr/bin/env python3
"""
Panos 发布服务 —— 静态站与 APK 分发

同时监听：
  http://0.0.0.0:8000   局域网直接打开（桌面 / 手机浏览器）
  https://0.0.0.0:8443  安全上下文，供 VR（WebXR）/ 陀螺仪使用

用法：
  python3 server.py          # 前台运行
  python3 server.py --stop   # 停止后台实例（记录在 .server.pid）
"""
import argparse
import gzip
import io
import os
import signal
import socket
import ssl
import sys
import threading
import time
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "app")
PORT_HTTP = 8000
PORT_HTTPS = 8443
CERT_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "certs")
PID_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), ".server.pid")

COMPRESSIBLE = {".glb", ".bin", ".js", ".json", ".html", ".css", ".md", ".svg"}
_cache = {}


class Handler(SimpleHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "PanoServer/1.0"

    def end_headers(self):
        # 模型 / 贴图 / 安装包随时可能被重新生成，必须每次回源验证：
        # 之前用 max-age=3600，改完模型用户刷新拿到的还是旧 GLB，白排查一轮。
        # 页面和脚本同理 —— 只在页面里改一行、JS 还挂在缓存上，
        # 会让人以为改动没生效（这次就撞过：按钮还显示旧档位）。
        p = self.path.split("?")[0]
        ext = os.path.splitext(p)[1].lower()
        if ext in (".html", ".htm", ".js", ".css") or p.endswith("/"):
            self.send_header("Cache-Control", "no-cache, must-revalidate")
        elif self.path.startswith(("/data/", "/apk/")):
            self.send_header("Cache-Control", "no-cache")
        else:
            self.send_header("Cache-Control", "public, max-age=3600")
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        super().end_headers()

    def do_GET(self):
        path = self.translate_path(self.path)
        if not os.path.isfile(path):
            return super().do_GET()
        ext = os.path.splitext(path)[1].lower()
        accepts_gzip = "gzip" in self.headers.get("Accept-Encoding", "")

        if accepts_gzip and ext in COMPRESSIBLE:
            key = (path, os.path.getmtime(path))
            body = _cache.get(key)
            if body is None:
                with open(path, "rb") as f:
                    raw = f.read()
                body = gzip.compress(raw, 5)
                if len(_cache) > 12:
                    _cache.clear()
                _cache[key] = body
            self.send_response(200)
            self.send_header("Content-Type", self.guess_type(path))
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Content-Encoding", "gzip")
            self.send_header("Vary", "Accept-Encoding")
            self.end_headers()
            self.wfile.write(body)
            return

        super().do_GET()

    def log_message(self, fmt, *args):
        # 只记录错误，避免刷屏
        if str(args[1] if len(args) > 1 else "").startswith(("4", "5")):
            sys.stderr.write("[%s] %s\n" % (time.strftime("%H:%M:%S"), fmt % args))


def local_ips():
    ips = set()
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("8.8.8.8", 80))
        ips.add(s.getsockname()[0])
        s.close()
    except OSError:
        pass
    return ", ".join(sorted(ips)) or "127.0.0.1"


def make_https_server():
    if not (os.path.exists(os.path.join(CERT_DIR, "cert.pem")) and os.path.exists(os.path.join(CERT_DIR, "key.pem"))):
        return None
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(os.path.join(CERT_DIR, "cert.pem"), os.path.join(CERT_DIR, "key.pem"))
    srv = ThreadingHTTPServer(("0.0.0.0", PORT_HTTPS), partial(Handler, directory=ROOT))
    srv.socket = ctx.wrap_socket(srv.socket, server_side=True)
    return srv


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--stop", action="store_true")
    args = ap.parse_args()

    if args.stop:
        if os.path.exists(PID_FILE):
            pid = int(open(PID_FILE).read().strip())
            try:
                os.kill(pid, signal.SIGTERM)
                print(f"已停止服务 (pid {pid})")
            except ProcessLookupError:
                print("服务未在运行")
            os.remove(PID_FILE)
        return

    if not os.path.isdir(ROOT):
        sys.exit(f"找不到站点目录：{ROOT}")

    httpd = ThreadingHTTPServer(("0.0.0.0", PORT_HTTP), partial(Handler, directory=ROOT))
    threading.Thread(target=httpd.serve_forever, daemon=True).start()

    httpsd = make_https_server()
    if httpsd:
        threading.Thread(target=httpsd.serve_forever, daemon=True).start()

    with open(PID_FILE, "w") as f:
        f.write(str(os.getpid()))

    print("=" * 58)
    print("  Panos 已发布")
    print("=" * 58)
    print(f"  本机     http://127.0.0.1:{PORT_HTTP}")
    print(f"  局域网   http://{local_ips()}:{PORT_HTTP}")
    if httpsd:
        print(f"  VR/陀螺仪 https://{local_ips()}:{PORT_HTTPS}   (自签名证书)")
    print("  Ctrl+C 停止")
    print("=" * 58, flush=True)

    try:
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        print("\n正在停止…")
        httpd.shutdown()
        if httpsd:
            httpsd.shutdown()
        if os.path.exists(PID_FILE):
            os.remove(PID_FILE)


if __name__ == "__main__":
    main()
