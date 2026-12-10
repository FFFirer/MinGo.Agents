"""Browser-driven transport faults for the offline profile fixture only."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import re
import threading
import time
import urllib.error
import urllib.request


class Proxy(ThreadingHTTPServer):
    daemon_threads = True
    def __init__(self, upstream):
        self.upstream, self.mode = upstream, ""
        super().__init__(("127.0.0.1", 0), Handler)
        self.worker = threading.Thread(target=self.serve_forever, daemon=True)
        self.worker.start()


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_): pass
    def do_GET(self): self.forward()
    def do_POST(self): self.forward()
    def do_PATCH(self): self.forward()
    def do_DELETE(self): self.forward()
    def do_PUT(self): self.forward()
    def respond(self, status, body, kind="application/json"):
        self.send_response(status); self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body))); self.end_headers()
        try: self.wfile.write(body)
        except (ConnectionError, BrokenPipeError): pass
    def forward(self):
        if self.path.startswith("/fixture-control"):
            if self.command == "POST":
                self.server.mode = self.path.split("?")[-1]
                self.send_response(303); self.send_header("Location", "/fixture-control"); self.end_headers(); return
            page = f'''<meta charset="utf-8"><h1>Profile 浏览器验收</h1><p>模式：{self.server.mode}</p>
              <form method="post" action="/fixture-control?fail"><button>下一次创建失败</button></form>
              <form method="post" action="/fixture-control?delay"><button>下一次读取延迟</button></form>'''
            self.respond(200, page.encode(), "text/html; charset=utf-8"); return
        data = self.rfile.read(int(self.headers.get("Content-Length", 0))) or None
        mode = self.server.mode
        if mode == "fail" and self.command == "POST" and self.path == "/api/sessions":
            self.server.mode = ""
            self.respond(503, json.dumps(dict(message="创建暂时失败，填写内容已保留。"), ensure_ascii=False).encode()); return
        delay = mode == "delay" and self.command == "GET" and re.fullmatch(r"/api/sessions/[0-9a-f-]+", self.path)
        if delay: self.server.mode = ""
        headers = {key: value for key, value in self.headers.items() if key.lower() not in ("host", "connection", "content-length", "origin")}
        request = urllib.request.Request(self.server.upstream + self.path, data=data, method=self.command, headers=headers)
        try:
            try: response = urllib.request.urlopen(request, timeout=30)
            except urllib.error.HTTPError as error: response = error
            with response:
                body, status, kind = response.read(), response.status, response.headers.get("Content-Type", "application/octet-stream")
            if delay: time.sleep(8)
            self.respond(status, body, kind)
        except (ConnectionError, urllib.error.URLError):
            self.respond(502, b'{"message":"fixture unavailable"}')
