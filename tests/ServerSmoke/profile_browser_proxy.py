"""Browser-driven transport faults for isolated profile/workspace fixtures only."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import html
import re
import threading
import time
import urllib.error
import urllib.request


class Proxy(ThreadingHTTPServer):
    daemon_threads = True
    def __init__(self, upstream):
        self.upstream, self.mode = upstream, ""
        self.release = threading.Event()
        self.traffic = []
        self.workspace_fixture = None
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
        if self.path == "/fixture-traffic":
            page = '<meta charset="utf-8"><pre>' + html.escape(json.dumps(dict(mode=self.server.mode, traffic=self.server.traffic), ensure_ascii=False, indent=2)) + '</pre>'
            self.respond(200, page.encode(), "text/html; charset=utf-8"); return
        if self.path.startswith("/fixture-control"):
            if self.command == "POST":
                self.server.mode = self.path.split("?")[-1]
                if self.server.mode == "workspace-hold": self.server.release.clear()
                if self.server.mode == "release": self.server.release.set(); self.server.mode = ""
                self.send_response(303); self.send_header("Location", "/fixture-traffic" if self.server.workspace_fixture else "/fixture-control"); self.end_headers(); return
            page = f'''<meta charset="utf-8"><h1>Profile 浏览器验收</h1><p>模式：{self.server.mode}</p>
              <form method="post" action="/fixture-control?fail"><button>下一次创建失败</button></form>
              <form method="post" action="/fixture-control?delay"><button>下一次读取延迟</button></form>'''
            page += '''<form method="post" action="/fixture-control?workspace-fail"><button>下一次工作区保存失败</button></form>
              <form method="post" action="/fixture-control?workspace-delay"><button>下一次工作区响应延迟</button></form>'''
            page += '''<form method="post" action="/fixture-control?workspace-conflict"><button>下一次工作区真实修订冲突</button></form>
              <form method="post" action="/fixture-control?workspace-hold"><button>挂起下一次工作区响应</button></form>
              <form method="post" action="/fixture-control?release"><button>释放挂起响应</button></form>'''
            page += '<pre>' + html.escape(json.dumps(self.server.traffic, ensure_ascii=False, indent=2)) + '</pre>'
            if self.server.workspace_fixture:
                sid = self.server.workspace_fixture
                page = page.replace('<form ', '<form target="fixture-result" ')
                page += '<a href="/fixture-traffic" target="fixture-result">查看请求记录</a><iframe name="fixture-result" title="故障控制结果" style="width:100%;height:180px;border:0"></iframe>'
                page += f'<a href="/sessions/{sid}" target="workspace-app">打开验收会话</a><iframe name="workspace-app" title="工作区验收应用" src="/sessions/{sid}" style="width:100%;height:750px;border:0"></iframe>'
            self.respond(200, page.encode(), "text/html; charset=utf-8"); return
        data = self.rfile.read(int(self.headers.get("Content-Length", 0))) or None
        mode = self.server.mode
        workspace = self.command == "PATCH" and re.fullmatch(r"/api/sessions/[0-9a-f-]+/workspace", self.path)
        if mode == "workspace-conflict" and workspace:
            self.server.mode = ""
            session_path = self.path.removesuffix("/workspace")
            with urllib.request.urlopen(self.server.upstream + session_path) as response: current = json.load(response)
            # Commit a genuine competing clear/selection before forwarding the stale request.
            selected = json.loads(data)["workspaceId"]
            competing = None if current["workspaceId"] else selected
            body = json.dumps(dict(workspaceId=competing, revision=current["revision"])).encode()
            with urllib.request.urlopen(urllib.request.Request(self.server.upstream + self.path, data=body, method="PATCH", headers={"Content-Type":"application/json"})): pass
        if mode == "workspace-fail" and workspace:
            self.server.mode = ""
            self.server.traffic.append(dict(path=self.path, request=json.loads(data), status=503))
            self.respond(503, json.dumps(dict(message="工作区保存暂时失败，请重试。"), ensure_ascii=False).encode()); return
        if mode == "fail" and self.command == "POST" and self.path == "/api/sessions":
            self.server.mode = ""
            self.respond(503, json.dumps(dict(message="创建暂时失败，填写内容已保留。"), ensure_ascii=False).encode()); return
        delay = (mode == "delay" and self.command == "GET" and re.fullmatch(r"/api/sessions/[0-9a-f-]+", self.path)) or (mode == "workspace-delay" and workspace)
        if delay: self.server.mode = ""
        hold = mode == "workspace-hold" and workspace
        if hold: self.server.mode = ""
        headers = {key: value for key, value in self.headers.items() if key.lower() not in ("host", "connection", "content-length", "origin")}
        request = urllib.request.Request(self.server.upstream + self.path, data=data, method=self.command, headers=headers)
        try:
            try: response = urllib.request.urlopen(request, timeout=30)
            except urllib.error.HTTPError as error: response = error
            with response:
                body, status, kind = response.read(), response.status, response.headers.get("Content-Type", "application/octet-stream")
            if workspace: self.server.traffic.append(dict(path=self.path, request=json.loads(data), status=status))
            if delay: time.sleep(8)
            if hold: self.server.release.wait(120)
            self.respond(status, body, kind)
        except (ConnectionError, urllib.error.URLError):
            self.respond(502, b'{"message":"fixture unavailable"}')
