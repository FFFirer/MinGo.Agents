"""Offline ledger API/SSE, process crash, summary, retained deletion and optional browser fixture."""
import argparse
import json
from pathlib import Path
import shutil
import sys
import tempfile
import threading
import time
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.dont_write_bytecode = True
import smoke


class Model(BaseHTTPRequestHandler):
    release = threading.Event()

    def log_message(self, *_):
        pass

    def do_POST(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            parts = []
            while True:
                size = int(self.rfile.readline().split(b";", 1)[0], 16)
                if not size:
                    while self.rfile.readline().strip():
                        pass
                    break
                parts.append(self.rfile.read(size))
                assert self.rfile.read(2) == b"\r\n"
            payload = b"".join(parts)
        else:
            payload = self.rfile.read(int(self.headers["Content-Length"]))
        body = json.loads(payload)
        blocked = any(message.get("content") in ("ledger-crash", "ledger-cancel") for message in body["messages"])
        usage = {"prompt_tokens": 13}
        if not blocked:
            usage["completion_tokens"] = 4
        frame = {"id": "ledger-offline", "model": "model", "choices": [{"delta": {"content": "short summary"}, "finish_reason": None if blocked else "stop"}], "usage": usage}
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Connection", "close")
        self.end_headers()
        try:
            self.wfile.write(("data: " + json.dumps(frame) + "\n\n").encode())
            self.wfile.flush()
            if blocked:
                self.release.wait(180)
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
        except (BrokenPipeError, ConnectionError):
            pass


def events(base, session_id, execution):
    with urllib.request.urlopen(f"{base}/api/sessions/{session_id}/executions/{execution}/events?offset=0", timeout=20) as response:
        return [json.loads(line[5:]) for line in response.read().decode().splitlines() if line.startswith("data:")]


def turn(base, session, prompt, wait=True):
    execution = str(uuid.uuid4())
    assert smoke.request(base, f"/api/sessions/{session}/turns", dict(text=prompt, executionId=execution))[0] == 202
    if wait:
        assert events(base, session, execution)[-1]["type"] == "done"
    return execution


def create(base, title):
    return smoke.request(base, "/api/sessions", dict(modelId="smoke/model", harnessId="general", title=title))[1]["id"]


def usage(base, session=None):
    return smoke.request(base, "/api/usage" + (f"?sessionId={session}" if session else ""))[1]


def wait_observed(base, session):
    for _ in range(100):
        rows = usage(base, session)["calls"]
        if rows and rows[0]["call"]["usage"] and rows[0]["call"]["usage"]["input"] == 13:
            return rows[0]
        time.sleep(.1)
    raise AssertionError("Streaming usage was not durably observed before completion")


def verify(folder, endpoint, sqlite, hold=False):
    folder.mkdir(parents=True, exist_ok=True)
    # Known pricing, same rate for summary and inference.
    (folder / "appsettings.json").write_text(json.dumps({"Agent": {"UsageRates": [{
        "provider": "smoke", "model": "model", "currency": "CNY", "version": "ledger-price-1",
        "effectiveFrom": "2020-01-01T00:00:00Z", "input": 1, "output": 2}]}}))
    process, log, base = smoke.launch(folder, endpoint, sqlite)
    try:
        normal = create(base, "账本验收：推理与摘要")
        turn(base, normal, "early material " + "x" * 1800)
        turn(base, normal, "recent question")
        compressed = smoke.request(base, f"/api/sessions/{normal}/context/compress", {}, "POST")[1]
        report = usage(base, normal)
        assert report["callCount"] == 3 and report["summary"]["compactions"] == 1
        assert report["summary"]["input"] == 39 and report["summary"]["output"] == 12
        assert abs(report["summary"]["cost"]["CNY"] - .000063) < 1e-12
        compactions = [row for row in report["calls"] if row["contextOperationId"]]
        assert len(compactions) == 1 and compactions[0]["call"]["purpose"] == "compaction"
        for row in report["calls"]:
            detail = smoke.request(base, "/api/usage/calls/" + row["call"]["id"])[1]
            assert detail["call"] == row["call"] and detail["call"]["cost"]["priceVersion"] == "ledger-price-1"
            if row["runId"]:
                run = smoke.request(base, f"/api/sessions/{normal}/runs/{row['runId']}")[1]
                saved_call = next(call for call in run["modelCalls"] if call["id"] == row["call"]["id"])
                assert all(saved_call[key] == row["call"][key] for key in ("usage", "cost", "status", "id", "durationMs"))
            assert "early material" not in json.dumps(detail)
        cancelled = create(base, "账本验收：取消")
        execution = turn(base, cancelled, "ledger-cancel", wait=False)
        wait_observed(base, cancelled)
        smoke.request(base, f"/api/sessions/{cancelled}/executions/{execution}/stop", {}, "POST")
        events(base, cancelled, execution)
        for _ in range(100):
            call = usage(base, cancelled)["calls"][0]["call"]
            if call["status"] == "cancelled":
                break
            time.sleep(.05)
        assert call["status"] == "cancelled" and call["usage"]["output"] is None

        crashed = create(base, "账本验收：崩溃恢复")
        turn(base, crashed, "ledger-crash", wait=False)
        observed = wait_observed(base, crashed)
        process.kill()
        process.wait(timeout=10)
        log.close()
        process, log, base = smoke.launch(folder, endpoint, sqlite)
        report = usage(base, crashed)
        call = report["calls"][0]["call"]
        assert report["callCount"] == 1 and call["status"] == "interrupted" and call["usage"] == observed["call"]["usage"]
        assert call["durationMs"] == observed["call"]["durationMs"] and report["summary"]["incomplete"] == 1
        assert usage(base, normal)["callCount"] == 3
        smoke.request(base, f"/api/sessions/{normal}", method="DELETE")
        assert usage(base, normal)["callCount"] == 3
        retained = report["calls"][0]["call"]["id"]
        assert smoke.request(base, "/api/usage/calls/" + retained)[1]["call"]["status"] == "interrupted"
        smoke.stop(process, log)
        process, log, base = smoke.launch(folder, endpoint, sqlite)
        assert usage(base, normal)["callCount"] == 3 and usage(base)["callCount"] == 5
        print(f"Ledger HTTP ({'SQLite' if sqlite else 'JSON'}): inference/summary counts and cost, detail consistency, partial usage cancellation, process crash, restart deduplication and retained deletion passed", flush=True)
        if hold:
            dist = Path(__file__).resolve().parents[2] / "src/Application/Web/dist"
            shutil.copytree(dist, folder / "wwwroot", dirs_exist_ok=True)
            print(json.dumps(dict(base=base, folder=str(folder), crashed=crashed, cancelled=cancelled)), flush=True)
            while not (folder / "stop").exists():
                time.sleep(.2)
    finally:
        smoke.stop(process, log)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--hold", action="store_true")
    args = parser.parse_args()
    smoke.SERVER = args.server.resolve()
    with ThreadingHTTPServer(("127.0.0.1", 0), Model) as upstream:
        thread = threading.Thread(target=upstream.serve_forever, daemon=True)
        thread.start()
        try:
            endpoint = f"http://127.0.0.1:{upstream.server_port}/chat/completions"
            if args.hold:
                root = Path(__file__).resolve().parents[2] / ".artifacts-agent" / ("ledger-http-" + uuid.uuid4().hex)
                verify(root, endpoint, False, hold=True)
            else:
                with tempfile.TemporaryDirectory(prefix="mingo-ledger-http-") as temporary:
                    for sqlite in (False, True):
                        verify(Path(temporary) / ("sqlite" if sqlite else "json"), endpoint, sqlite)
        finally:
            Model.release.set()
            upstream.shutdown()
            thread.join(timeout=5)


if __name__ == "__main__":
    main()
