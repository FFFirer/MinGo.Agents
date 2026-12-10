"""Offline production API/SSE checks and optional browser fixture for tool reconciliation."""
import argparse
import copy
import html
import json
import mimetypes
from pathlib import Path
import socket
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

sys.dont_write_bytecode = True
import smoke

ROOT = Path(__file__).resolve().parents[2]


def terminal(base, session_id, execution_id):
    with urllib.request.urlopen(f"{base}/api/sessions/{session_id}/executions/{execution_id}/events?offset=0", timeout=20) as response:
        return [json.loads(line[5:]) for line in response.read().decode().splitlines() if line.startswith("data:")]


def call(base, path, body=None, method=None):
    try:
        return smoke.request(base, path, body, method)
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read() or b"{}")


class Fixture:
    def __init__(self, root, endpoint):
        self.root, self.endpoint = root, endpoint
        self.process = self.log = None
        self.start()

    def start(self):
        self.process, self.log, self.base = smoke.launch(self.root, self.endpoint, False)

    def stop(self):
        if self.process is not None:
            smoke.stop(self.process, self.log)
            self.process = None

    def create(self, title, unknown=True):
        status, session = call(self.base, "/api/sessions", dict(modelId="smoke/model", harnessId="general", title=title))
        assert status == 201
        if not unknown:
            return dict(id=session["id"], runId=None)
        execution = str(uuid.uuid4())
        assert call(self.base, f'/api/sessions/{session["id"]}/turns', dict(text="Use the clock", executionId=execution))[0] == 202
        assert terminal(self.base, session["id"], execution)[-1]["type"] == "done"
        return dict(id=session["id"], runId=call(self.base, f'/api/sessions/{session["id"]}')[1]["runs"][0]["id"])

    def seed_unknown(self, target):
        path = self.root / "sessions" / f'{target["id"]}.json'
        saved = json.loads(path.read_text(encoding="utf-8-sig"))
        run = saved["Runs"][0]
        tool = run["Tools"][0]
        tool.update(Status="running", Result=None, OriginalResult=None, ProjectionInput=None, EndedAt=None)
        run.update(Status="running", Revision=0, ApprovalId=None, Output=None, EndedAt=None, Tools=[tool],
                   ModelCalls=run["ModelCalls"][:1], Reconciliations=[], Decisions=[], ToolRoundBudget=3,
                   Continuation=dict(Round=0, OriginalMessageCount=1,
                       Context=[dict(Role="user", Text="Use the clock"), dict(Role="assistant", Text="", Calls=[tool["Call"]])], Pending=[tool]))
        saved["Messages"] = []
        path.write_text(json.dumps(saved), encoding="utf-8")


def verify_api(fixture, target, applied):
    base = fixture.base
    session_id, run_id = target["id"], target["runId"]
    path = f"/api/sessions/{session_id}/runs/{run_id}"
    info = call(base, path + "/recovery")[1]
    assert info["status"] == "needs_reconciliation" and info["canReconcile"] and not info["canContinue"], info
    tool = info["unknownOperations"][0]["tool"]
    decision = dict(id=str(uuid.uuid4()), revision=info["revision"], operationId=tool["operationId"],
                    argumentsHash=tool["argumentsHash"], applied=applied, evidence="已查验外部记录，核对编号 API-17。",
                    result="已核对的操作结果" if applied else None)
    before = len(smoke.Model.requests)
    revision = call(base, f"/api/sessions/{session_id}")[1]["revision"]
    for body in [dict(decision, operationId="wrong"), dict(decision, argumentsHash="wrong"), dict(decision, revision=info["revision"] + 1)]:
        assert call(base, path + "/reconcile", body)[0] == 409
    assert call(base, path + "/reconcile", dict(decision, evidence=" "))[0] == 400
    assert call(base, f"/api/sessions/{session_id}")[1]["revision"] == revision
    assert call(base, f"/api/sessions/{session_id}/turns", dict(text="must be blocked", executionId=str(uuid.uuid4())))[0] == 409
    assert call(base, path + "/continue", dict(revision=info["revision"], executionId=str(uuid.uuid4())))[0] == 409
    assert call(base, f"/api/sessions/{session_id}/model", dict(modelId="smoke/model"), "PATCH")[0] == 409
    assert call(base, f"/api/sessions/{session_id}/configuration", dict(contextTokens=2048), "PATCH")[0] == 409
    assert call(base, f"/api/sessions/{session_id}/context/policy", dict(autoCompress=False), "PATCH")[0] == 409
    assert call(base, f"/api/sessions/{uuid.uuid4()}/runs/{run_id}/recovery")[0] == 404
    assert len(smoke.Model.requests) == before
    status, saved = call(base, path + "/reconcile", decision)
    assert status == 200 and saved["runs"][0]["id"] == run_id
    record = saved["runs"][0]["reconciliations"][0]
    assert record["original"]["status"] == "unknown" and record["decision"]["evidence"] == decision["evidence"]
    assert record["decision"].get("result") is None
    assert call(base, path + "/reconcile", decision)[1]["revision"] == saved["revision"]
    assert call(base, path + "/reconcile", dict(decision, evidence="conflict"))[0] == 409
    assert call(base, path + "/reconcile", dict(decision, id=str(uuid.uuid4())))[0] == 409
    fixture.stop()
    fixture.start()
    base = fixture.base
    assert call(base, path + "/reconcile", decision)[1]["revision"] == saved["revision"]
    restored = call(base, path + "/recovery")[1]
    assert restored["canContinue"] and not restored["canReconcile"]
    execution = str(uuid.uuid4())
    assert call(base, path + "/continue", dict(revision=restored["revision"], executionId=execution))[0] == 202
    stream = terminal(base, session_id, execution)
    assert stream[-1]["type"] == "done" and not any(item["type"] == "tool_start" for item in stream), stream
    completed = call(base, f"/api/sessions/{session_id}")[1]["runs"][0]
    assert completed["id"] == run_id and completed["status"] == "completed" and len(completed["reconciliations"]) == 1
    assert len(smoke.Model.requests) == before + 1
    assert call(base, path + "/reconcile", decision)[0] == 200
    print(f"Reconciliation HTTP ({'applied' if applied else 'not applied'}): unknown gates, no-mutation conflicts, evidence, restart, idempotency and same-Run SSE without tool replay passed", flush=True)


class BrowserProxy(smoke.BaseHTTPRequestHandler):
    fixture = None
    root = None
    targets = None
    lock = threading.Lock()
    mode = ""
    traffic = []

    def log_message(self, *_): pass

    def do_GET(self):
        if self.path.startswith("/api/"): self.forward(); return
        if self.path.startswith("/fixture-control"):
            links = " ".join(f'<a href="/sessions/{value["id"]}">{html.escape(key)}</a>' for key, value in self.targets.items())
            controls = "".join(f'<form method="post" action="/fixture-control?mode={mode}"><button>{name}</button></form>'
                               for mode, name in [("fail", "下一次提交失败"), ("drop", "下一次响应丢失"),
                                                  ("conflict", "下一次返回冲突"), ("delay", "下一次响应延迟"), ("clear", "清空请求记录")])
            with self.lock: traffic = html.escape(json.dumps(self.traffic, ensure_ascii=False, indent=2)); mode = self.mode
            self.respond(200, f'<!doctype html><meta charset="utf-8"><h1>核对验收控制台</h1><p>模式：{mode}</p>{links}{controls}<pre>{traffic}</pre>'.encode(), "text/html; charset=utf-8")
            return
        path = urllib.parse.unquote(urllib.parse.urlsplit(self.path).path)
        output = (ROOT / "src/Application/Web/dist").resolve()
        file = (output / path.lstrip("/")).resolve()
        if not file.is_relative_to(output): self.respond(404, b"", "text/plain"); return
        if not file.is_file(): file = output / "index.html"
        self.respond(200, file.read_bytes(), mimetypes.guess_type(file.name)[0] or "application/octet-stream")

    def do_POST(self):
        if self.path.startswith("/fixture-control"):
            mode = urllib.parse.parse_qs(urllib.parse.urlsplit(self.path).query).get("mode", [""])[0]
            with self.lock:
                if mode == "clear": type(self).traffic = []
                else: type(self).mode = mode
            self.send_response(303); self.send_header("Location", "/fixture-control"); self.end_headers(); return
        self.forward()

    def do_PATCH(self): self.forward()
    def do_PUT(self): self.forward()
    def do_DELETE(self): self.forward()

    def respond(self, status, payload, media):
        self.send_response(status); self.send_header("Content-Type", media)
        self.send_header("Content-Length", str(len(payload))); self.send_header("Cache-Control", "no-store"); self.end_headers()
        self.wfile.write(payload)

    def forward(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0))) or None
        is_reconcile = self.command == "POST" and self.path.endswith("/reconcile")
        mode = ""
        if is_reconcile:
            with self.lock:
                mode = type(self).mode; type(self).mode = ""
                type(self).traffic.append(dict(path=self.path, body=json.loads(body), mode=mode))
        if mode in ("fail", "conflict"):
            self.respond(503 if mode == "fail" else 409, json.dumps(dict(message="核对保存暂时失败，请保留输入后重试。" if mode == "fail" else "运行版本已变化，请刷新后重新确认。")).encode(), "application/json")
            return
        request = urllib.request.Request(self.fixture.base + self.path, data=body, method=self.command,
                                         headers={"Content-Type": self.headers.get("Content-Type", "application/json")})
        try:
            with urllib.request.urlopen(request, timeout=25) as response:
                status, media, payload = response.status, response.headers.get("Content-Type", "application/json"), response.read()
        except urllib.error.HTTPError as error:
            status, media, payload = error.code, "application/json", error.read()
        if mode == "drop": self.connection.shutdown(socket.SHUT_RDWR); self.connection.close(); return
        if mode == "delay": time.sleep(8)
        try: self.respond(status, payload, media)
        except (BrokenPipeError, ConnectionResetError): pass


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--hold", action="store_true")
    args = parser.parse_args()
    smoke.SERVER = args.server.resolve()
    root = ROOT / ".artifacts-agent" / ("reconciliation-http-" + uuid.uuid4().hex)
    root.mkdir(parents=True)
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), smoke.Model) as upstream:
        thread = threading.Thread(target=upstream.serve_forever, daemon=True); thread.start()
        fixture = Fixture(root, f"http://127.0.0.1:{upstream.server_port}/chat/completions")
        try:
            targets = {key: fixture.create(title, unknown) for key, title, unknown in [
                ("api_applied", "API 已生效", True), ("api_not_applied", "API 未生效", True),
                ("applied", "核对已生效", True), ("retry", "核对失败与重试", True),
                ("conflict", "核对冲突", True), ("race", "核对迟到响应", True), ("other", "其他会话", False)]}
            fixture.stop()
            for key, value in targets.items():
                if key != "other": fixture.seed_unknown(value)
            fixture.start()
            verify_api(fixture, targets["api_applied"], True)
            verify_api(fixture, targets["api_not_applied"], False)
            if args.hold:
                BrowserProxy.fixture, BrowserProxy.root, BrowserProxy.targets = fixture, root, targets
                with smoke.ThreadingHTTPServer(("127.0.0.1", 0), BrowserProxy) as proxy:
                    proxy_thread = threading.Thread(target=proxy.serve_forever, daemon=True); proxy_thread.start()
                    info = dict(base=f"http://127.0.0.1:{proxy.server_port}", root=str(root), targets=targets)
                    (root / "browser.json").write_text(json.dumps(info), encoding="utf-8")
                    print(str(root / "browser.json"), flush=True)
                    while not (root / "stop").exists(): time.sleep(.2)
                    proxy.shutdown(); proxy_thread.join(timeout=5)
        finally:
            fixture.stop(); upstream.shutdown(); thread.join(timeout=5)


if __name__ == "__main__": main()
