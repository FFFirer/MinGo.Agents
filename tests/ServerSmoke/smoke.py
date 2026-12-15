"""Offline HTTP/SSE and Embedded smoke tests. Build the solution in Release first."""
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "src/Application/Server/bin/Release/net10.0/MinGo.Agents.Server.dll"
EMBEDDED = ROOT / "examples/Embedded/bin/Release/net10.0"


class Model(BaseHTTPRequestHandler):
    requests = []

    def log_message(self, *_):
        pass

    def transform(self, body, delta):
        return delta

    def do_POST(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            chunks = []
            while True:
                size = int(self.rfile.readline().split(b";", 1)[0], 16)
                if size == 0:
                    while self.rfile.readline().strip():
                        pass
                    break
                chunks.append(self.rfile.read(size))
                assert self.rfile.read(2) == b"\r\n"
            payload = b"".join(chunks)
        else:
            payload = self.rfile.read(int(self.headers["Content-Length"]))
        body = json.loads(payload)
        Model.requests.append(body)
        has_result = any(message["role"] == "tool" for message in body["messages"])
        if not has_result:
            assert any(tool["function"]["name"] == "utc_time" for tool in body["tools"])
            delta = {"tool_calls": [{"index": 0, "id": "clock", "type": "function",
                                      "function": {"name": "utc_time", "arguments": "{}"}}]}
            reason = "tool_calls"
        else:
            delta, reason = {"content": "offline-ok"}, "stop"
        delta = self.transform(body, delta)
        frame = {"id": "offline", "model": "model", "choices": [{"delta": delta, "finish_reason": reason}],
                 "usage": {"prompt_tokens": 10, "completion_tokens": 3}}
        payload = ("data: " + json.dumps(frame) + "\n\ndata: [DONE]\n\n").encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


def free_port():
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


def request(base, path, body=None, method=None):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(base + path, data=data, method=method,
                                 headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=15) as response:
        raw = response.read().decode()
        return response.status, json.loads(raw) if raw else None


def launch(directory, endpoint, sqlite, provider_settings=None):
    env = os.environ.copy()
    env.update({"Agent__ProviderSettingsPath": str(directory / "providers.json"),
                "Agent__SessionDirectory": str(directory / "sessions"),
                "Agent__SessionDatabase": str(directory / "sessions.db") if sqlite else "",
                "Agent__WorkflowDirectory": str(directory / "workflows"),
                "Logging__EventLog__LogLevel__Default": "None"})
    (directory / "providers.json").write_text(json.dumps(provider_settings if provider_settings is not None else [{
        "id": "smoke", "kind": "compatible", "endpoint": endpoint,
        "models": [{"id": "model", "protocol": "chat"}], "discoverModels": False,
        "enableTools": True, "authentication": "none"
    }]))
    base = f"http://127.0.0.1:{free_port()}"
    (directory / "wwwroot").mkdir(exist_ok=True)
    log = (directory / "server.log").open("a", encoding="utf-8")
    process = subprocess.Popen(["dotnet", str(SERVER), "--urls", base, "--contentRoot", str(directory)],
                               cwd=directory, env=env, stdout=log, stderr=subprocess.STDOUT,
                               creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    try:
        for _ in range(150):
            if process.poll() is not None:
                raise RuntimeError((directory / "server.log").read_text())
            try:
                request(base, "/api/sessions")
                return process, log, base
            except (urllib.error.URLError, ConnectionError):
                time.sleep(.1)
        raise TimeoutError("Server startup timed out")
    except BaseException:
        stop(process, log)
        raise


def stop(process, log):
    process.terminate()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=5)
    log.close()


def server_smoke(directory, endpoint, sqlite):
    directory.mkdir()
    process, log, base = launch(directory, endpoint, sqlite)
    try:
        assert request(base, "/api/harnesses")[0] == 200
        _, session = request(base, "/api/sessions", {"modelId": "smoke/model", "harnessId": "general", "title": "Offline"})
        session_id = session["id"]
        execution_id = str(uuid.uuid4())
        turn = f"/api/sessions/{session_id}/turns"
        execution = f"/api/sessions/{session_id}/executions/{execution_id}"
        payload = {"text": "Use the clock", "executionId": execution_id}
        before = len(Model.requests)
        assert request(base, turn, payload)[0] == 202
        with urllib.request.urlopen(base + execution + "/events?offset=0", timeout=15) as response:
            events = [json.loads(line[5:]) for line in response.read().decode().splitlines() if line.startswith("data:")]
        assert events[-1]["type"] == "done", events
        assert any(event["type"] == "tool" for event in events)
        assert [event["text"] for event in events if event["type"] == "delta"] == ["offline-ok"]
        assert request(base, execution)[1]["terminal"]["type"] == "done"
        assert request(base, turn, payload)[0] == 202
        assert len(Model.requests) - before == 2, "Duplicate execution submitted another model request"
        try:
            urllib.request.urlopen(base + execution + "/events?offset=99999", timeout=15)
            raise AssertionError("Invalid cursor was accepted")
        except urllib.error.HTTPError as error:
            assert error.code == 410
        saved = request(base, f"/api/sessions/{session_id}")[1]
        assert saved["runs"][0]["output"] == "offline-ok"
        assert saved["runs"][0]["continuation"] is None
        assert len(saved["runs"][0]["modelCalls"]) == 2
    finally:
        stop(process, log)
    process, log, base = launch(directory, endpoint, sqlite)
    try:
        saved = request(base, f"/api/sessions/{session_id}")[1]
        assert saved["runs"][0]["status"] == "completed"
        assert len(saved["messages"]) == 2
    finally:
        stop(process, log)
    print(f"Server ({'SQLite' if sqlite else 'JSON'}): HTTP, SSE, tool loop, idempotent submission, cursor 410 and restart passed")


def main():
    with ThreadingHTTPServer(("127.0.0.1", 0), Model) as upstream:
        thread = threading.Thread(target=upstream.serve_forever, daemon=True)
        thread.start()
        endpoint = f"http://127.0.0.1:{upstream.server_port}/chat/completions"
        try:
            with tempfile.TemporaryDirectory(prefix="mingo-smoke-") as temporary:
                directory = Path(temporary)
                server_smoke(directory / "json", endpoint, False)
                server_smoke(directory / "sqlite", endpoint, True)
                embedded = directory / "embedded"
                shutil.copytree(EMBEDDED, embedded, ignore=shutil.ignore_patterns("harness-sessions"))
                env = os.environ.copy()
                env.update({"MINGO_MODEL_ENDPOINT": endpoint, "MINGO_MODEL_ID": "model", "MINGO_ENABLE_TOOLS": "1"})
                result = subprocess.run(["dotnet", str(embedded / "MinGo.Agents.Embedded.dll"), "Use the clock"],
                                        env=env, cwd=embedded, capture_output=True, text=True, timeout=20,
                                        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
                assert result.returncode == 0, result.stderr
                assert "offline-ok" in result.stdout and "2 messages" in result.stdout, result.stdout
                print("Embedded: same offline protocol and tool loop, final output and persisted history passed")
        finally:
            upstream.shutdown()
            thread.join(timeout=5)


if __name__ == "__main__":
    main()
