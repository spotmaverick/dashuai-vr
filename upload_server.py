#!/usr/bin/env python3
"""
设备文件上传站 —— 让 PICO G2 / 手机 / 电脑把文件（如 crash.txt）传到开发机。

独立监听 8001 端口，不动现有的 8000/8443 发布服务。
Python 3.13 移除了 cgi 模块，这里用标准库 email 解析 multipart/form-data，零第三方依赖。

用法：
  python3 upload_server.py               # 前台
  python3 upload_server.py --stop        # 停止
文件落在 ./uploads/，可用 Read 工具直接读取。
"""
import argparse
import json
import os
import re
import signal
import socket
import sys
import time
from email.parser import BytesParser
from email.policy import default as email_policy
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import quote, unquote, urlparse

ROOT = os.path.dirname(os.path.abspath(__file__))
UPLOAD_DIR = os.path.join(ROOT, "uploads")
PAGE = os.path.join(ROOT, "upload.html")
QUEUE_FILE = os.path.join(UPLOAD_DIR, "yun720_queue.json")
PORT = 8001
PID_FILE = os.path.join(ROOT, ".upload.pid")
MAX_BYTES = 512 * 1024 * 1024   # 单请求上限 512 MB


def load_queue():
    try:
        with open(QUEUE_FILE, encoding="utf-8") as f:
            q = json.load(f)
        return q if isinstance(q, list) else []
    except (FileNotFoundError, ValueError):
        return []


def save_queue(q):
    os.makedirs(UPLOAD_DIR, exist_ok=True)
    tmp = QUEUE_FILE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(q, f, ensure_ascii=False, indent=1)
    os.replace(tmp, QUEUE_FILE)


def safe_name(name):
    """只保留文件名本身，去掉路径、控制字符，防目录穿越；中文名保留。"""
    name = os.path.basename(name.replace("\\", "/"))
    name = re.sub(r"[\x00-\x1f]", "_", name)
    name = name.strip().lstrip(".") or "file"
    return name[:180]


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "UploadStation/1.0"

    # ---------- 响应辅助 ----------
    def _send(self, code, body, ctype, extra=None):
        if isinstance(body, str):
            body = body.encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def _json(self, obj, code=200):
        self._send(code, json.dumps(obj, ensure_ascii=False), "application/json; charset=utf-8")

    # ---------- 已上传文件列表 ----------
    @staticmethod
    def file_list():
        out = []
        try:
            names = os.listdir(UPLOAD_DIR)
        except FileNotFoundError:
            return out
        for n in sorted(names):
            p = os.path.join(UPLOAD_DIR, n)
            if not os.path.isfile(p):
                continue
            st = os.stat(p)
            out.append({
                "name": n,
                "size": st.st_size,
                "mtime": time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(st.st_mtime)),
            })
        out.sort(key=lambda x: x["mtime"], reverse=True)
        return out

    # ---------- GET ----------
    def do_GET(self):
        path = urlparse(self.path).path
        if path in ("/", "/index.html"):
            try:
                with open(PAGE, "rb") as f:
                    body = f.read()
            except FileNotFoundError:
                body = "<h1>缺少 upload.html</h1>".encode()
            return self._send(200, body, "text/html; charset=utf-8")

        if path == "/api/files":
            return self._json({"files": self.file_list()})

        if path == "/api/log":
            fp = os.path.join(UPLOAD_DIR, "device.log")
            try:
                with open(fp, "r", encoding="utf-8") as f:
                    lines = f.readlines()
            except FileNotFoundError:
                lines = []
            return self._json({"lines": lines[-200:]})

        if path == "/api/logcat":
            fp = os.path.join(UPLOAD_DIR, "logcat.txt")
            try:
                with open(fp, "r", encoding="utf-8", errors="replace") as f:
                    text = f.read()
            except FileNotFoundError:
                text = ""
            return self._send(200, text, "text/plain; charset=utf-8")

        # 720yun 链接队列：头显来取一条（取走即消失）
        if path == "/yun720/next":
            q = load_queue()
            if not q:
                return self._json({"url": ""})
            item = q.pop(0)
            save_queue(q)
            return self._json({"url": item.get("url", "")})

        if path == "/yun720/queue":
            return self._json({"queue": load_queue()})

        if path.startswith("/download/"):
            name = safe_name(unquote(path[len("/download/"):]))
            fp = os.path.join(UPLOAD_DIR, name)
            if not os.path.isfile(fp):
                return self._json({"error": "not found"}, 404)
            with open(fp, "rb") as f:
                body = f.read()
            # HTTP 头只能放 latin-1；中文名必须 percent-encode 后放进 filename*
            disp = "attachment; filename*=UTF-8''" + quote(name)
            return self._send(200, body, "application/octet-stream",
                              {"Content-Disposition": disp})

        if path == "/health":
            return self._json({"ok": True, "dir": UPLOAD_DIR})

        return self._json({"error": "not found"}, 404)

    # ---------- POST ----------
    def do_POST(self):
        path = urlparse(self.path).path

        # 设备回传 logcat（含 native 崩溃栈）：覆盖写，每次启动传的是上一次的缓冲
        if path == "/logcat":
            try:
                length = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                return self._json({"error": "bad length"}, 400)
            body = self._read_exact(min(length, 8 << 20))
            if body is None:
                return self._json({"error": "incomplete"}, 400)
            os.makedirs(UPLOAD_DIR, exist_ok=True)
            with open(os.path.join(UPLOAD_DIR, "logcat.txt"), "wb") as f:
                f.write(body)
            return self._json({"ok": True, "bytes": len(body)})

        # 设备端上报启动进度：追加写 device.log，native 崩溃前的最后一条即断点
        if path == "/log":
            try:
                length = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                return self._json({"error": "bad length"}, 400)
            body = self._read_exact(min(length, 1 << 20))
            if body is None:
                return self._json({"error": "incomplete"}, 400)
            os.makedirs(UPLOAD_DIR, exist_ok=True)
            line = time.strftime("%H:%M:%S") + "  " + \
                   body.decode("utf-8", "replace").replace("\r", " ").replace("\n", " | ")
            with open(os.path.join(UPLOAD_DIR, "device.log"), "a", encoding="utf-8") as f:
                f.write(line + "\n")
            return self._json({"ok": True})

        if path != "/upload" and path != "/yun720":
            return self._json({"error": "not found"}, 404)

        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            return self._json({"error": "bad Content-Length"}, 400)
        if length <= 0 or length > MAX_BYTES:
            return self._json({"error": "empty or too large"}, 413)

        # ---- 720yun 链接提交：body 就是一条链接，纯文本
        if path == "/yun720":
            ctype = self.headers.get("Content-Type", "")
            body = self._read_exact(min(length, 64 << 10))
            if body is None:
                return self._json({"error": "incomplete body"}, 400)
            url = body.decode("utf-8", "replace").strip()
            if url.startswith("{"):          # 也接受 application/json
                try:
                    url = (json.loads(url) or {}).get("url", "").strip()
                except ValueError:
                    pass
            if "720yun.com" not in url:
                return self._json({"error": "不是 720yun 链接"}, 400)
            q = load_queue()
            q.append({"url": url, "at": time.strftime("%Y-%m-%d %H:%M:%S")})
            save_queue(q)
            print("收到 720yun 链接：%s" % url, flush=True)
            return self._json({"ok": True, "queued": len(q)})

        ctype = self.headers.get("Content-Type", "")
        body = self._read_exact(length)
        if body is None:
            return self._json({"error": "incomplete body"}, 400)

        saved = []
        try:
            if "multipart/form-data" in ctype:
                saved = self._save_multipart(ctype, body)
            elif "application/octet-stream" in ctype:
                # 原始二进制上传：文件名从 query 或 header 取
                raw_name = unquote(urlparse(self.path).query) or \
                           self.headers.get("X-File-Name", "upload.bin")
                saved = [self._write_one(safe_name(raw_name), body)]
            else:
                return self._json({"error": "unsupported Content-Type: " + ctype}, 415)
        except Exception as e:
            return self._json({"error": "save failed: %s" % e}, 500)

        return self._json({"ok": True, "saved": saved})

    def _read_exact(self, n):
        chunks = []
        left = n
        while left > 0:
            b = self.rfile.read(min(left, 1 << 20))
            if not b:
                return None
            chunks.append(b)
            left -= len(b)
        return b"".join(chunks)

    def _save_multipart(self, ctype, body):
        # 用 email 模块解析 multipart：补上 Content-Type / MIME-Version 头
        raw = b"Content-Type: " + ctype.encode("latin-1") + \
              b"\r\nMIME-Version: 1.0\r\n\r\n" + body
        msg = BytesParser(policy=email_policy).parsebytes(raw)
        saved = []
        for part in msg.iter_parts():
            disp = part.get("Content-Disposition", "")
            if "form-data" not in disp.lower():
                continue
            payload = part.get_payload(decode=True)
            if payload is None:
                continue
            filename = part.get_filename()
            field = part.get_param("name", header="content-disposition")

            if filename:
                saved.append(self._write_one(safe_name(filename), payload))
            elif field in ("text", "content", "paste"):
                # 粘贴的文本框：存成 .txt
                name = "paste_%s.txt" % time.strftime("%Y%m%d_%H%M%S")
                saved.append(self._write_one(name, payload))
        return saved

    @staticmethod
    def _write_one(name, data):
        os.makedirs(UPLOAD_DIR, exist_ok=True)
        fp = os.path.join(UPLOAD_DIR, name)
        # 同名不覆盖：追加序号，保留原始文件名前缀
        if os.path.exists(fp):
            stem, ext = os.path.splitext(name)
            i = 2
            while os.path.exists(os.path.join(UPLOAD_DIR, "%s_%d%s" % (stem, i, ext))):
                i += 1
            name = "%s_%d%s" % (stem, i, ext)
            fp = os.path.join(UPLOAD_DIR, name)
        with open(fp, "wb") as f:
            f.write(data)
        return {"name": name, "bytes": len(data)}

    def log_message(self, fmt, *args):
        # 只记非 2xx，避免刷屏
        code = str(args[1] if len(args) > 1 else "")
        if not code.startswith("2"):
            sys.stderr.write("[%s] %s\n" % (time.strftime("%H:%M:%S"), fmt % args))


def local_ip():
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("8.8.8.8", 80))
        ip = s.getsockname()[0]
        s.close()
        return ip
    except OSError:
        return "127.0.0.1"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--stop", action="store_true")
    args = ap.parse_args()

    if args.stop:
        if os.path.exists(PID_FILE):
            try:
                os.kill(int(open(PID_FILE).read().strip()), signal.SIGTERM)
                print("上传服务已停止")
            except (ProcessLookupError, ValueError):
                print("服务未在运行")
            os.remove(PID_FILE)
        return

    os.makedirs(UPLOAD_DIR, exist_ok=True)
    with open(PID_FILE, "w") as f:
        f.write(str(os.getpid()))

    srv = ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
    print("=" * 58, flush=True)
    print("  设备文件上传站 已启动", flush=True)
    print("=" * 58, flush=True)
    print("  设备访问   http://%s:%d/" % (local_ip(), PORT), flush=True)
    print("  本机       http://127.0.0.1:%d/" % PORT, flush=True)
    print("  文件目录   %s" % UPLOAD_DIR, flush=True)
    print("  Ctrl+C 或 python3 upload_server.py --stop 停止", flush=True)
    print("=" * 58, flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\n正在停止…")
        srv.shutdown()
        if os.path.exists(PID_FILE):
            os.remove(PID_FILE)


if __name__ == "__main__":
    main()
