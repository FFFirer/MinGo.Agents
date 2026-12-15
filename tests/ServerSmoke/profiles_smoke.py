"""Production config-only profile directory, frozen approvals, validation and optional Web fixture."""
import argparse
import copy
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid

sys.dont_write_bytecode = True
import smoke


def call(base, path, body=None, method=None):
    try:
        return smoke.request(base, path, body, method)
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read() or b"{}")


def events(base, session, execution):
    with urllib.request.urlopen(f"{base}/api/sessions/{session}/executions/{execution}/events?offset=0", timeout=20) as response:
        return [json.loads(line[5:]) for line in response.read().decode().splitlines() if line.startswith("data:")]


def turn(base, session, text="Use the clock"):
    execution = str(uuid.uuid4())
    assert call(base, f"/api/sessions/{session}/turns", dict(text=text, executionId=execution))[0] == 202
    return events(base, session, execution)


def create(base, profile, title):
    status, session = call(base, "/api/sessions", dict(harnessId=profile, modelId="smoke/model", title=title))
    assert status == 201
    return session


def approve(base, session):
    saved = call(base, f"/api/sessions/{session}")[1]
    run = saved["runs"][-1]
    execution = str(uuid.uuid4())
    body = dict(id=run["approvalId"], revision=run["revision"], approved=True, executionId=execution)
    assert call(base, f"/api/sessions/{session}/runs/{run['id']}/decision", body)[0] == 202
    return events(base, session, execution)


def document():
    return dict(schemaVersion=1, defaultHarness="business", resourceFiles=[dict(id="guide", version="1", path="guide.md")],
        profiles=[dict(id="business", name="配置分诊", instructions="PROFILE-GUIDANCE", defaultModel="smoke/model",
            models=[dict(id="smoke/model", version="1")], tools=[dict(id="utc_time", version="1")],
            resources=[dict(id="guide", version="1")], maxToolRounds=3, contextTokens=8192, outputTokens=512,
            components=[dict(id="response-style", version="1", parameters=dict(text="MODULE-GUIDANCE")),
                        dict(id="model-instructions", version="1", parameters=dict(text="MIDDLEWARE-GUIDANCE")),
                        dict(id="redact", version="1", parameters=dict(literals=["offline-ok"], replacement="profile-ok")),
                        dict(id="approval", version="1", parameters=dict(tools=["utc_time"]))])])


def verify(folder, endpoint, hold=False):
    folder.mkdir(parents=True, exist_ok=True)
    catalog = folder / "profiles.json"
    os.environ["Agent__HarnessProfilesPath"] = str(catalog)
    doc = document()
    catalog.write_text(json.dumps(doc))
    (folder / "guide.md").write_text("RESOURCE-GUIDANCE-ONE")
    process = log = None

    def start():
        return smoke.launch(folder, endpoint, False)

    try:
        process, log, base = start()
        listing = call(base, "/api/harnesses")[1]
        assert len(listing) == 5 and listing[0]["harnessId"] == "business" and listing[0]["isDefault"]
        assert {item["harnessId"] for item in listing} == {"general", "research", "research-brief", "coding", "business"}
        brief = next(item for item in listing if item["harnessId"] == "research-brief")
        assert len(brief["stages"]) == 2
        assert listing[0]["profile"]["resources"][0]["hash"]
        assert {item["id"] for item in call(base, "/api/harness-components")[1]} >= {"response-style", "model-instructions", "redact", "approval"}
        session = create(base, "business", "Profile：冻结审批")
        assert session["contextLimits"]["windowTokens"] == 8192 and session["plan"]["profile"]["components"] == []
        assert turn(base, session["id"])[-1]["type"] == "approval_required"
        system = next(item["content"] for item in smoke.Model.requests[-1]["messages"] if item["role"] == "system")
        assert all(item in system for item in ("PROFILE-GUIDANCE", "RESOURCE-GUIDANCE-ONE", "MODULE-GUIDANCE", "MIDDLEWARE-GUIDANCE"))
        smoke.stop(process, log); process = log = None
        doc["defaultHarness"] = "general"; doc["profiles"][0]["name"] = "改名后的分诊"
        catalog.write_text(json.dumps(doc))
        process, log, base = start()
        assert call(base, "/api/harnesses")[1][0]["harnessId"] == "general"
        assert approve(base, session["id"])[-1]["type"] == "done"
        saved = call(base, f"/api/sessions/{session['id']}")[1]
        assert saved["plan"]["name"] == "配置分诊" and saved["runs"][-1]["output"] == "profile-ok"
        plain = create(base, "general", "普通预设不受过滤影响")
        assert turn(base, plain["id"])[-1]["type"] == "done"
        assert call(base, f"/api/sessions/{plain['id']}")[1]["runs"][-1]["output"] == "offline-ok"

        denied = create(base, "business", "拒绝反馈")["id"]
        assert turn(base, denied)[-1]["type"] == "approval_required"
        run = call(base, f"/api/sessions/{denied}")[1]["runs"][-1]
        path = f"/api/sessions/{denied}/runs/{run['id']}"
        body = dict(submissionId=str(uuid.uuid4()), expectedInteractionRevision=run["revision"], kind="reject", reason="Use cached data")
        code, receipt = call(base, path + f"/interactions/{run['approvalId']}/responses", body)
        assert code == 202 and events(base, denied, receipt["executionId"])[-1]["type"] == "done"
        tool = call(base, f"/api/sessions/{denied}")[1]["runs"][-1]["tools"][0]
        assert tool["status"] == "denied" and not tool.get("startedAt")
        assert "Use cached data" in smoke.Model.requests[-1]["messages"][-1]["content"]
        assert call(base, path + "/decision", dict(id=run["approvalId"], revision=run["revision"],
                    approved=True, executionId=str(uuid.uuid4())))[0] == 409
        recover = create(base, "business", "保存决定后配置失效")["id"]
        assert turn(base, recover)[-1]["type"] == "approval_required"
        prior = call(base, f"/api/sessions/{recover}")[1]["runs"][-1]
        target = f"/api/sessions/{recover}/runs/{prior['id']}/interactions/{prior['approvalId']}"
        pending = create(base, "business", "Profile：不兼容配置")
        assert turn(base, pending["id"])[-1]["type"] == "approval_required"
        before = len(smoke.Model.requests)
        smoke.stop(process, log); process = log = None
        original = copy.deepcopy(doc)
        for change in ("parameters", "resource"):
            modified = copy.deepcopy(original)
            if change == "parameters":
                modified["profiles"][0]["components"][0]["parameters"]["text"] = "CHANGED-MODULE"
            else:
                (folder / "guide.md").write_text("RESOURCE-GUIDANCE-TWO")
            catalog.write_text(json.dumps(modified))
            process, log, base = start()
            if change == "parameters":
                code, receipt = call(base, target + "/responses", dict(submissionId=str(uuid.uuid4()),
                    expectedInteractionRevision=prior["revision"], kind="approve"))
                assert code == 202 and events(base, recover, receipt["executionId"])[-1]["type"] == "error"
                assert call(base, target)[1]["receipt"]["resumeStatus"] == "accepted"
            assert approve(base, pending["id"])[-1]["type"] == "error"
            assert len(smoke.Model.requests) == before
            smoke.stop(process, log); process = log = None
            (folder / "guide.md").write_text("RESOURCE-GUIDANCE-ONE")
        catalog.write_text(json.dumps(original))
        process, log, base = start()
        assert approve(base, pending["id"])[-1]["type"] == "done"
        code, attempt = call(base, target + "/continue", {})
        assert code == 202 and events(base, recover, attempt["executionId"])[-1]["type"] == "done"
        assert call(base, target)[1]["receipt"]["resumeStatus"] == "consumed"
        smoke.stop(process, log); process = log = None

        bad_cases = []
        for mutation in ("unknown-field", "unknown-component", "wrong-version", "bad-parameters", "order-cycle"):
            bad = copy.deepcopy(original)
            component = bad["profiles"][0]["components"][1]
            if mutation == "unknown-field": bad["profiles"][0]["mystery"] = True
            elif mutation == "unknown-component": component["id"] = "missing"
            elif mutation == "wrong-version": component["version"] = "999"
            elif mutation == "bad-parameters": component["parameters"] = dict(text=3)
            else: component["before"] = ["model-instructions"]
            bad_cases.append(bad)
        before = len(smoke.Model.requests)
        for bad in bad_cases:
            catalog.write_text(json.dumps(bad))
            try:
                process, log, base = start()
                raise AssertionError("Invalid profile started the server")
            except RuntimeError as error:
                assert "$.profiles[0]" in str(error), str(error)
            finally:
                process = log = None
        assert len(smoke.Model.requests) == before
        catalog.write_text(json.dumps(original))
        process, log, base = start()
        print("Profiles HTTP: config-only module/middleware/resource preset, policies, defaults/rename restart, frozen approvals, incompatible changes and invalid startup rejection passed", flush=True)
        if hold:
            doc = document()
            catalog.write_text(json.dumps(doc))
            smoke.stop(process, log); process = log = None
            dist = Path(__file__).resolve().parents[2] / "src/Application/Web/dist"
            shutil.copytree(dist, folder / "wwwroot", dirs_exist_ok=True)
            process, log, base = start()
            from profile_browser_proxy import Proxy
            proxy = Proxy(base)
            try:
                print(json.dumps(dict(base=f"http://127.0.0.1:{proxy.server_port}", folder=str(folder), session=session["id"], plain=plain["id"], pending=pending["id"])), flush=True)
                while not (folder / "stop").exists(): time.sleep(.2)
            finally:
                proxy.shutdown(); proxy.server_close(); proxy.worker.join(timeout=5)
    finally:
        if process is not None: smoke.stop(process, log)
        os.environ.pop("Agent__HarnessProfilesPath", None)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--hold", action="store_true")
    args = parser.parse_args(); smoke.SERVER = args.server.resolve()
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), smoke.Model) as upstream:
        thread = threading.Thread(target=upstream.serve_forever, daemon=True); thread.start()
        try:
            endpoint = f"http://127.0.0.1:{upstream.server_port}/chat/completions"
            if args.hold:
                root = Path(__file__).resolve().parents[2] / ".artifacts-agent" / ("profiles-http-" + uuid.uuid4().hex)
                verify(root, endpoint, True)
            else:
                with tempfile.TemporaryDirectory(prefix="mingo-profiles-http-") as temporary: verify(Path(temporary), endpoint)
        finally:
            upstream.shutdown(); thread.join(timeout=5)


if __name__ == "__main__": main()
