"""Offline production HTTP/SSE workspace configuration and optional browser fixture."""
import argparse
import json
import shutil
import sys
import tempfile
import threading
import time
import uuid
from pathlib import Path

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import call, events


class Model(smoke.BaseHTTPRequestHandler):
    requests = []
    entered = threading.Event()
    release = threading.Event()

    def log_message(self, *_): pass

    def reject(self, prompt):
        return False

    def do_POST(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            parts = []
            while True:
                size = int(self.rfile.readline().split(b";", 1)[0], 16)
                if not size:
                    while self.rfile.readline().strip(): pass
                    break
                parts.append(self.rfile.read(size)); assert self.rfile.read(2) == b"\r\n"
            raw = b"".join(parts)
        else: raw = self.rfile.read(int(self.headers["Content-Length"]))
        body = json.loads(raw); Model.requests.append(body)
        messages = body["messages"]
        last = max(i for i, item in enumerate(messages) if item["role"] == "user")
        prompt = messages[last]["content"]
        if self.reject(prompt): return
        if prompt == "BLOCK":
            Model.entered.set(); Model.release.wait(15)
        results = [item for item in messages[last:] if item["role"] == "tool"]
        names = {item["function"]["name"] for item in body.get("tools", [])}
        name = None
        if "workspace_read" in names and not results:
            name, args = "workspace_read", dict(path="sample.txt")
        elif prompt == "EDIT" and len(results) == 1:
            read = json.loads(results[0]["content"])
            name, args = "workspace_edit", dict(path="sample.txt", revision=read["revision"], before="DATA-A", after="EDITED-A")
        if name:
            delta, reason = dict(tool_calls=[dict(index=0, id=uuid.uuid4().hex, type="function", function=dict(name=name, arguments=json.dumps(args)))]), "tool_calls"
        else: delta, reason = dict(content="workspace-ok"), "stop"
        frame = dict(id="offline", model="model", choices=[dict(delta=delta, finish_reason=reason)], usage=dict(prompt_tokens=10, completion_tokens=3))
        payload = ("data: " + json.dumps(frame) + "\n\ndata: [DONE]\n\n").encode()
        self.send_response(200); self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(payload))); self.end_headers()
        try: self.wfile.write(payload)
        except ConnectionError: pass


def verify(folder, endpoint, sqlite=False, hold=False):
    folder.mkdir(parents=True, exist_ok=True)
    a, b = folder / "Workspace-A", folder / "Workspace-B"
    for root, label in ((a, "A"), (b, "B")):
        root.mkdir(); (root / "AGENTS.md").write_text("RULE-" + label)
        (root / "sample.txt").write_text("DATA-" + label)
    process = log = None

    def start(): return smoke.launch(folder, endpoint, sqlite)
    def get(sid): return call(base, f"/api/sessions/{sid}")[1]
    def patch(sid, workspace, revision): return call(base, f"/api/sessions/{sid}/workspace", dict(workspaceId=workspace, revision=revision), "PATCH")
    def create(title, workspace=None, harness="coding"):
        code, saved = call(base, "/api/sessions", dict(harnessId=harness, modelId="smoke/model", title=title, workspaceId=workspace))
        assert code == 201, saved
        return saved
    def turn(saved, text="READ"):
        execution = str(uuid.uuid4()); body = dict(text=text, sessionRevision=saved["revision"], executionId=execution)
        assert call(base, f"/api/sessions/{saved['id']}/turns", body)[0] == 202
        return events(base, saved["id"], execution), body

    try:
        process, log, base = start()
        ids = []
        for root in (a, b):
            code, added = call(base, "/api/settings/workspaces", dict(path=str(root), enable=True))
            assert code == 200, added
            ids.append(added["selectedId"])
        aid, bid = ids
        session = create("Workspace：更换和清除", aid); sid = session["id"]
        before = len(Model.requests)
        for body in ({}, dict(revision=session["revision"]), dict(workspaceId=None), dict(workspaceId=None, revision=-1)):
            assert call(base, f"/api/sessions/{sid}/workspace", body, "PATCH")[0] == 400
        assert patch(str(uuid.uuid4()), bid, 0)[0] == 404
        assert patch(sid, str(uuid.uuid4()), session["revision"])[0] == 400
        plain = create("Workspace：另一会话", harness="general")
        assert patch(plain["id"], bid, plain["revision"])[0] == 400
        assert len(Model.requests) == before

        old = session["revision"]
        code, session = call(base, f"/api/sessions/{sid}/model", dict(modelId="smoke/model", revision=old), "PATCH")
        assert code == 200
        # A genuine directory change makes the model request's revision stale.
        code, session = patch(sid, bid, session["revision"]); assert code == 200
        assert call(base, f"/api/sessions/{sid}/model", dict(modelId="smoke/model", revision=old), "PATCH")[0] == 409
        assert patch(sid, aid, old)[0] == 409
        assert call(base, f"/api/sessions/{sid}/turns", dict(text="READ", executionId=str(uuid.uuid4()), sessionRevision=old))[0] == 409
        assert len(Model.requests) == before

        for selected in (aid, bid, None, aid):
            session = get(sid); preferences = session["modelPreferences"]; limits = session["contextLimits"]
            code, updated = patch(sid, selected, session["revision"]); assert code == 200, updated
            smoke.stop(process, log); process = log = None
            process, log, base = start(); session = get(sid)
            assert session["workspaceId"] == selected and session["modelPreferences"] == preferences and session["contextLimits"] == limits
            before = len(Model.requests)
            stream, body = turn(session); assert stream[-1]["type"] == "done", stream
            request = Model.requests[before]
            system = " ".join(item["content"] for item in request["messages"] if item["role"] == "system")
            tools = {item["function"]["name"] for item in request.get("tools", [])}
            saved = get(sid); run = saved["runs"][-1]
            assert run["workspace"]["id"] == selected and run["workspace"]["sessionRevision"] == session["revision"]
            if selected is None:
                assert not any(name.startswith("workspace_") for name in tools) and "RULE-" not in system and run["projectRuleSource"] is None
            else:
                label = "A" if selected == aid else "B"
                assert "RULE-" + label in system and "workspace_read" in tools
                assert any("DATA-" + label in item["content"] for item in Model.requests[-1]["messages"] if item["role"] == "tool")
            count = len(Model.requests)
            assert call(base, f"/api/sessions/{sid}/turns", body)[0] == 202
            assert len(Model.requests) == count, "Duplicate execution ran again after its revision became old"

        # Genuine approval and restart: subsequent edit stays on A with frozen rules.
        session = get(sid); stream, _ = turn(session, "EDIT")
        assert stream[-1]["type"] == "approval_required", stream
        pending = get(sid)
        for selected in (bid, None, aid): assert patch(sid, selected, pending["revision"])[0] == 409
        (a / "AGENTS.md").write_text("RULE-A-CHANGED")
        smoke.stop(process, log); process = log = None
        process, log, base = start(); pending = get(sid)
        assert patch(sid, None, pending["revision"])[0] == 409
        run = pending["runs"][-1]; execution = str(uuid.uuid4())
        assert call(base, f"/api/sessions/{sid}/runs/{run['id']}/decision", dict(id=run["approvalId"], revision=run["revision"], approved=True, executionId=execution))[0] == 202
        assert events(base, sid, execution)[-1]["type"] == "done"
        assert (a / "sample.txt").read_text() == "EDITED-A" and (b / "sample.txt").read_text() == "DATA-B"
        system = " ".join(item["content"] for item in Model.requests[-1]["messages"] if item["role"] == "system")
        assert "RULE-A" in system and "RULE-A-CHANGED" not in system

        # Host admission is blocked even while the upstream inference is outstanding.
        active = create("Workspace：运行门控", aid)
        Model.entered.clear(); Model.release.clear()
        execution = str(uuid.uuid4())
        assert call(base, f"/api/sessions/{active['id']}/turns", dict(text="BLOCK", executionId=execution, sessionRevision=active["revision"]))[0] == 202
        assert Model.entered.wait(8)
        assert patch(active["id"], None, get(active["id"])["revision"])[0] == 409
        Model.release.set(); assert events(base, active["id"], execution)[-1]["type"] == "done"

        # Disabled or missing directories never resolve to contentRoot/cwd.
        config = call(base, "/api/settings/workspaces")[1]; config["enabled"] = False
        assert call(base, "/api/settings/workspaces", config, "PUT")[0] == 200
        assert patch(sid, bid, get(sid)["revision"])[0] == 400
        before = len(Model.requests); assert turn(get(sid))[0][-1]["type"] == "done"
        assert not any(item["function"]["name"].startswith("workspace_") for item in Model.requests[before].get("tools", []))
        config["enabled"] = True; assert call(base, "/api/settings/workspaces", config, "PUT")[0] == 200
        a.rename(folder / "Workspace-A-offline")
        before = len(Model.requests); assert turn(get(sid))[0][-1]["type"] == "done"
        request = Model.requests[before]
        assert not any(item["function"]["name"].startswith("workspace_") for item in request.get("tools", []))
        assert "RULE-A-CHANGED" not in " ".join(item["content"] for item in request["messages"] if item["role"] == "system")
        (folder / "Workspace-A-offline").rename(a)
        print(f"Workspace HTTP ({'SQLite' if sqlite else 'JSON'}): explicit clear, validation, revisions, idempotent admission, A/B/None restart, real read/edit approval on frozen A, active gate and unavailable roots passed", flush=True)
        if hold:
            shutil.copytree(Path(__file__).resolve().parents[2] / "src/Application/Web/dist", folder / "wwwroot", dirs_exist_ok=True)
            smoke.stop(process, log); process = log = None
            process, log, base = start()
            from profile_browser_proxy import Proxy
            proxy = Proxy(base)
            proxy.workspace_fixture = sid
            try:
                print(json.dumps(dict(base=f"http://127.0.0.1:{proxy.server_port}", folder=str(folder), session=sid, other=plain["id"], a=aid, b=bid)), flush=True)
                while not (folder / "stop").exists(): time.sleep(.2)
            finally: proxy.shutdown(); proxy.server_close(); proxy.worker.join(timeout=5)
    finally:
        Model.release.set()
        if process is not None: smoke.stop(process, log)


def main():
    parser = argparse.ArgumentParser(); parser.add_argument("--server", required=True, type=Path); parser.add_argument("--hold", action="store_true")
    args = parser.parse_args(); smoke.SERVER = args.server.resolve()
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), Model) as upstream:
        worker = threading.Thread(target=upstream.serve_forever, daemon=True); worker.start()
        try:
            endpoint = f"http://127.0.0.1:{upstream.server_port}/chat/completions"
            if args.hold:
                verify(Path(__file__).resolve().parents[2] / ".artifacts-agent" / ("workspace-http-" + uuid.uuid4().hex), endpoint, hold=True)
            else:
                with tempfile.TemporaryDirectory(prefix="mingo-workspace-http-") as root:
                    for sqlite in (False, True): verify(Path(root) / ("sqlite" if sqlite else "json"), endpoint, sqlite)
        finally: upstream.shutdown(); worker.join(timeout=5)


if __name__ == "__main__": main()
