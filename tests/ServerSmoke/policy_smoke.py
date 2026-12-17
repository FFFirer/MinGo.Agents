"""Production HTTP public-result and frozen-approval checks with a local offline model."""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import threading
import urllib.error
import urllib.request
import uuid

sys.dont_write_bytecode = True
import smoke


def events(base, session_id, execution_id):
    url = f"{base}/api/sessions/{session_id}/executions/{execution_id}/events?offset=0"
    with urllib.request.urlopen(url, timeout=15) as response:
        return [json.loads(line[5:]) for line in response.read().decode().splitlines() if line.startswith("data:")]


def verify(folder, endpoint):
    folder.mkdir()
    process, log, base = smoke.launch(folder, endpoint, False)
    try:
        _, session = smoke.request(base, "/api/sessions", {"modelId": "smoke/model", "harnessId": "general"})
        session_id = session["id"]
        execution_id = str(uuid.uuid4())
        assert smoke.request(base, f"/api/sessions/{session_id}/turns", {"text": "Use the clock", "executionId": execution_id})[0] == 202
        stream = events(base, session_id, execution_id)
        assert stream[-1]["type"] == "done", stream
        for item in stream:
            if item.get("execution"):
                assert item["execution"].get("originalResult") is None
                assert item["execution"].get("projectionInput") is None
        saved_path = folder / "sessions" / f"{session_id}.json"
        snapshot = json.loads(saved_path.read_text(encoding="utf-8-sig"))
    finally:
        smoke.stop(process, log)

    # Seed the trusted persisted state with independently recognizable raw and visible results.
    # This tests the production session, run and pagination routes rather than a test DTO.
    raw_marker = "private-original-marker"
    projection_marker = "private-projection-input-marker"
    visible = "visible-" + "x" * 4500 + "-tail"
    trusted = snapshot["Runs"][0]
    run_id = trusted["Id"]
    trusted["Tools"][0].update(OriginalResult=raw_marker, ProjectionInput=projection_marker, Result=visible)
    resource_marker = "private-skill-resource-marker"
    resource = copy.deepcopy(trusted["Tools"][0])
    resource["Call"].update(Id="resource-test", Name="read_skill_resource")
    resource.update(Result=resource_marker, OriginalResult=resource_marker)
    trusted["Tools"].append(resource)
    saved_path.write_text(json.dumps(snapshot), encoding="utf-8")
    process, log, base = smoke.launch(folder, endpoint, False)
    try:
        for path in [f"/api/sessions/{session_id}", f"/api/sessions/{session_id}/runs/{run_id}",
                     f"/api/sessions/{session_id}/runs/{run_id}/tools/clock/result?offset=4490&limit=50"]:
            status, body = smoke.request(base, path)
            encoded = json.dumps(body)
            assert status == 200 and raw_marker not in encoded and projection_marker not in encoded and resource_marker not in encoded, (path, body)
            assert "visible" in encoded or "-tail" in encoded, (path, body)
        try:
            smoke.request(base, f"/api/sessions/{session_id}/runs/{run_id}/tools/resource-test/result")
            raise AssertionError("Skill resource result lookup succeeded")
        except urllib.error.HTTPError as error:
            assert error.code == 404
        try:
            smoke.request(base, f"/api/sessions/{uuid.uuid4()}/runs/{run_id}/tools/clock/result")
            raise AssertionError("Cross-session result lookup succeeded")
        except urllib.error.HTTPError as error:
            assert error.code == 404
    finally:
        smoke.stop(process, log)

    # A saved, prepared approval intent uses the same production composition identity as the run.
    pending = copy.deepcopy(trusted["Tools"][0])
    pending.update(Status="pending", Result=None, OriginalResult=None, ProjectionInput=None, StartedAt=None, EndedAt=None)
    pending["Prepared"] = True
    pending["ArgumentsHash"] = hashlib.sha256(b"{}").hexdigest().upper()
    approval_id = str(uuid.uuid4())
    trusted.update(Status="waiting_for_human", Revision=1, ApprovalId=approval_id, Output=None, EndedAt=None,
                   Tools=[pending], Decisions=[], StageIndex=0,
                   Continuation={"Round": 0, "OriginalMessageCount": 1,
                                 "Context": [{"Role": "user", "Text": "Use the clock"},
                                             {"Role": "assistant", "Text": "", "Calls": [pending["Call"]]}],
                                 "Pending": [pending]})
    snapshot["Messages"] = []
    saved_path.write_text(json.dumps(snapshot), encoding="utf-8")
    process, log, base = smoke.launch(folder, endpoint, False)
    try:
        _, saved = smoke.request(base, f"/api/sessions/{session_id}")
        operation_id = saved["runs"][0]["tools"][0]["operationId"]
        before = len(smoke.Model.requests)
        for extra in [dict(operationId="wrong", argumentsHash=pending["ArgumentsHash"]),
                      dict(operationId=operation_id, argumentsHash="wrong")]:
            execution_id = str(uuid.uuid4())
            body = dict(id=approval_id, revision=1, approved=True, executionId=execution_id, **extra)
            assert smoke.request(base, f"/api/sessions/{session_id}/runs/{run_id}/decision", body)[0] == 202
            assert events(base, session_id, execution_id)[-1]["type"] == "error"
            assert len(smoke.Model.requests) == before
        execution_id = str(uuid.uuid4())
        body = dict(id=approval_id, revision=1, approved=True, executionId=execution_id,
                    operationId=operation_id, argumentsHash=pending["ArgumentsHash"])
        assert smoke.request(base, f"/api/sessions/{session_id}/runs/{run_id}/decision", body)[0] == 202
        assert events(base, session_id, execution_id)[-1]["type"] == "done"
        assert len(smoke.Model.requests) == before + 1
        print("Policies HTTP: SSE strips raw results; session/run/pagination isolate raw storage; wrong approval operation/hash cannot execute; matching approval resumes passed")
    finally:
        smoke.stop(process, log)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, type=Path)
    args = parser.parse_args()
    smoke.SERVER = args.server.resolve()
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), smoke.Model) as upstream:
        thread = threading.Thread(target=upstream.serve_forever, daemon=True)
        thread.start()
        try:
            with tempfile.TemporaryDirectory(prefix="mingo-policy-http-") as temporary:
                verify(Path(temporary) / "fixture", f"http://127.0.0.1:{upstream.server_port}/chat/completions")
        finally:
            upstream.shutdown()
            thread.join(timeout=5)


if __name__ == "__main__":
    main()
