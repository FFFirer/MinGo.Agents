"""Offline structured input, restart, conflicts, cancellation and replay."""
import json
from pathlib import Path
import tempfile
import threading
import urllib.error
import urllib.request
import uuid
import smoke


def uid():
    return str(uuid.uuid4())


class Model(smoke.Model):
    def transform(self, body, delta):
        if "tool_calls" in delta:
            assert any(t["function"]["name"] == "request_user_input" for t in body["tools"])
            questions = [
                dict(id="scope", prompt="Where?", type="single", options=[dict(id="here", label="Here", recommended=True)]),
                dict(id="parts", prompt="Which?", type="multiple", min=2, max=2,
                     options=[dict(id="a", label="A"), dict(id="b", label="B")]),
                dict(id="note", prompt="Note?", type="text", required=False)]
            delta["tool_calls"].append(dict(index=1, id="ask", type="function",
                function=dict(name="request_user_input", arguments=json.dumps(dict(questions=questions)))))
        return delta


def check(directory, endpoint, sqlite):
    def api(path, body=None, expected=200):
        try:
            status, result = smoke.request(base, path, body)
        except urllib.error.HTTPError as error:
            status, result = error.code, error.read()
        assert status == expected, (path, status, result)
        return result

    def events(execution):
        with urllib.request.urlopen(base + session + "/executions/" + execution + "/events", timeout=15) as stream:
            return [json.loads(line[5:]) for line in stream.read().decode().splitlines() if line.startswith("data:")]

    for cancel in [False, True]:
        process, log, base = smoke.launch(directory, endpoint, sqlite)
        try:
            session = "/api/sessions/" + api("/api/sessions", dict(modelId="smoke/model", harnessId="general", title="Ask"), 201)["id"]
            execution = uid()
            api(session + "/turns", dict(text="Ask first", executionId=execution), 202)
            stream = events(execution)
            assert stream[-1]["type"] == "interaction_required", stream
            run = api(session)["runs"][0]
            assert not run.get("approvalId") and not run.get("continuation"), run
            path = session + "/runs/" + run["id"] + "/interactions"
            item = api(path)[0]
            path += "/" + item["id"]
        finally:
            smoke.stop(process, log)
        process, log, base = smoke.launch(directory, endpoint, sqlite)
        try:
            assert api(path) == item
            submit = path + "/responses"
            answers = [dict(questionId="scope", selectedOptionIds=["here"]),
                       dict(questionId="parts", selectedOptionIds=["b", "a"]),
                       dict(questionId="note", skipped=True) if sqlite else dict(questionId="note", text="details")]
            body = dict(submissionId=uid(), expectedInteractionRevision=item["revision"], kind="answer", answers=answers)
            api(submit, dict(body, answers=[]), 400)
            api(submit, dict(body, answers=[dict(questionId="scope", skipped=True)] + answers[1:]), 400)
            api(submit, dict(body, answers=[answers[0], dict(questionId="parts", selectedOptionIds=["a","a"]), answers[2]]), 400)
            api(submit, dict(body, kind="approve"), 400)
            api(submit, dict(body, extra=True), 400)
            api(submit, dict(body, extra="x"*33000), 413)
            if cancel:
                api(path + "/cancel?revision=" + str(item["revision"]), {}, 204)
                api(submit, body, 409)
                assert api(session)["runs"][0]["status"] == "cancelled"
                continue
            receipt = api(submit, body, 202)
            stream = events(receipt["executionId"])
            assert stream[-1]["type"] == "done", stream
            assert api(submit, body)["executionId"] == receipt["executionId"]
            api(submit, dict(body, submissionId=uid()), 409)
            api(submit, dict(body, answers=answers[:2]+[dict(questionId="note", text="changed")]), 409)
            saved = api(session)["runs"]
            assert len(saved) == 1 and saved[0]["id"] == run["id"] and saved[0]["status"] == "completed"
            assert [t["call"]["id"] for t in saved[0]["tools"]] == ["clock","ask"]
            assert api(path)["receipt"]["resumeStatus"] == "consumed"
            tools = [m for m in Model.requests[-1]["messages"] if m["role"] == "tool"]
            assert len(tools) == 2 and tools[-1]["tool_call_id"] == "ask" and "here" in tools[-1]["content"]
        finally:
            smoke.stop(process, log)
    print("Interaction restart, validation, replay, conflicts and cancellation passed", "SQLite" if sqlite else "JSON")


if __name__ == "__main__":
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), Model) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            for sqlite in (False, True):
                with tempfile.TemporaryDirectory() as directory:
                    check(Path(directory), f"http://127.0.0.1:{server.server_port}/chat/completions", sqlite)
        finally:
            server.shutdown()
