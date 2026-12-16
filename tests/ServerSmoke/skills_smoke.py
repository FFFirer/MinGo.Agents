"""Offline HTTP/SSE coverage for opt-in inline skills and legacy turns."""
import argparse
import json
import os
import sys
import tempfile
import threading
import uuid
from pathlib import Path
from unittest.mock import patch

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import call, create, events
from workspace_smoke import Model


MARKER = "把要点整理为「会议摘要」「决议」「行动项」三节。"


def assert_private(*payloads):
    for payload in payloads:
        assert MARKER not in json.dumps(payload, ensure_ascii=False), payload


def verify(folder, endpoint, sqlite):
    folder.mkdir()
    profile = {"id": "notes", "name": "Pure chat", "instructions": "Host instructions",
               "defaultModel": "smoke/model", "models": [{"id": "smoke/model", "version": "1"}],
               "tools": [], "maxToolRounds": 0, "includeGeneralTools": False}
    catalog = folder / "profiles.json"
    budget = dict(profile, id="budget", tools=[dict(id="utc_time", version="1")])
    catalog.write_text(json.dumps({"schemaVersion": 1, "profiles": [profile, budget]}))

    def start(enabled, skills_enabled=True):
        with patch.dict(os.environ, {"Agent__HarnessProfilesPath": str(catalog),
                                     "Agent__SkillsEnabled": str(skills_enabled).lower()}):
            if enabled:
                os.environ["Agent__EnableMeetingNotesSkill"] = "true"
            else:
                os.environ.pop("Agent__EnableMeetingNotesSkill", None)
            return smoke.launch(folder, endpoint, sqlite)

    def turn(base, path, body):
        status, response = call(base, f"{path}/turns", body)
        assert status == 202, response
        stream = events(base, path.rsplit("/", 1)[-1], body["executionId"])
        assert stream[-1]["type"] == "done", stream
        assert_private(stream)
        return stream

    process, log, base = start(False)
    try:
        session = create(base, "notes", "Meeting notes")
        path = f"/api/sessions/{session['id']}"
        assert session["workspaceId"] is None and session["plan"]["toolNames"] == [], session
        assert call(base, f"{path}/skills") == (200, [])
        before = len(Model.requests)
        status, response = call(base, f"{path}/turns", {
            "text": "Meeting notes", "executionId": str(uuid.uuid4()),
            "skill": {"id": "inline:meeting-notes", "digest": "0" * 64},
        })
        assert status == 404 and response["code"] == "skill_not_found" and len(Model.requests) == before
        turn(base, path, {"text": "An old request before enabling the sample.", "executionId": str(uuid.uuid4())})
        assert len(Model.requests) == before + 1 and not Model.requests[-1].get("tools")
    finally:
        smoke.stop(process, log)

    process, log, base = start(True)
    try:
        status, skills = call(base, f"{path}/skills")
        assert status == 200 and len(skills) == 1, skills
        descriptor = skills[0]
        assert set(descriptor) == {"id", "name", "source", "description", "digest", "available",
                                   "unavailableReason", "requiresWorkspace", "requiredTools"}, descriptor
        assert descriptor["available"] and not descriptor["requiredTools"] and not descriptor["requiresWorkspace"]
        assert descriptor["source"] == "inline" and descriptor["name"] == "meeting-notes"
        assert_private(skills)
        assert call(base, f"/api/sessions/{uuid.uuid4()}/skills")[0] == 404
        selection = {field: descriptor[field] for field in ("id", "digest")}

        before = len(Model.requests)
        for body, expected in (
            ({"skill": selection}, 400),
            ({"text": "Notes", "skill": {"id": descriptor["id"]}}, 400),
            ({"text": "Notes", "skill": dict(selection, id="inline:missing")}, 404),
            ({"text": "Notes", "skill": dict(selection, digest="0" * 64)}, 409),
        ):
            status, response = call(base, f"{path}/turns", dict(body, executionId=str(uuid.uuid4())))
            assert status == expected, response
            assert_private(response)
        assert len(Model.requests) == before

        prompt = "Team agreed to record minutes. The owner is undecided."
        body = {"text": prompt, "executionId": str(uuid.uuid4()), "skill": selection}
        if sqlite:
            body["sessionRevision"] = call(base, path)[1]["revision"]
        stream = turn(base, path, body)
        assert len(Model.requests) == before + 1
        request = Model.requests[-1]
        references = [message for message in request["messages"] if MARKER in message["content"]]
        assert len(references) == 1 and references[0]["role"] == "user", request
        assert references[0]["content"].count(MARKER) == 1
        assert request["messages"][-1] == {"role": "user", "content": prompt}, request
        assert not request.get("tools")

        session = call(base, path)[1]
        run = session["runs"][-1]
        assert run["skill"] == descriptor and "skillSnapshot" not in run, run
        assert session["messages"][-2]["text"] == prompt and session["route"]["protocol"] == "chat"
        status, detail = call(base, f"{path}/runs/{run['id']}")
        assert status == 200 and detail["skill"] == descriptor and detail["modelCalls"], detail
        status, ledger = call(base, f"/api/usage/calls/{detail['modelCalls'][0]['id']}")
        assert status == 200, ledger
        assert_private(stream, session, detail, ledger)

        assert turn(base, path, body) == stream
        assert len(Model.requests) == before + 1
        turn(base, path, {"text": "Follow up without a skill.", "executionId": str(uuid.uuid4())})
        assert len(Model.requests) == before + 2
        assert not Model.requests[-1].get("tools")
        assert_private(Model.requests[-1])
        updated = call(base, path)[1]
        assert "skill" not in updated["runs"][-1] and updated["runs"][-2]["skill"] == descriptor
        assert_private(updated)

        for selected in (False, True):
            sid = create(base, "budget", "Budget pause")["id"]
            route = f"/api/sessions/{sid}"
            submission = dict(text="Pause", executionId=str(uuid.uuid4()))
            if selected:
                submission["skill"] = selection
            assert call(base, route + "/turns", submission)[0] == 202
            stream = events(base, sid, submission["executionId"])
            paused = call(base, route)[1]["runs"][-1]
            assert_private(stream, paused)
            assert stream[-1]["type"] == "run_paused" and paused["pauseReason"] == "tool_budget"
            cancel = f"{route}/runs/{paused['id']}/cancel?revision={paused['revision']}"
            if not selected:
                assert call(base, cancel, {})[0] == 409
                assert call(base, route)[1]["runs"][-1]["status"] == "paused"
        assert len(Model.requests) == before + 2
    finally:
        smoke.stop(process, log)

    process, log, base = start(True, skills_enabled=False)
    try:
        before = len(Model.requests)
        status, response = call(base, f"{path}/turns", body)
        assert status == 409 and response["code"] == "execution_already_accepted", response
        assert len(Model.requests) == before and len(call(base, path)[1]["runs"]) == 3
        assert call(base, cancel, {})[0] == 204
        assert call(base, cancel, {})[0] == 409
        assert call(base, route)[1]["runs"][-1]["status"] == "cancelled"
    finally:
        smoke.stop(process, log)

    transcript = (folder / "server.log").read_text(encoding="utf-8")
    assert MARKER not in transcript and json.dumps(MARKER)[1:-1].lower() not in transcript.lower()
    print(f"Skills HTTP ({'SQLite' if sqlite else 'JSON'}): opt-in, zero-tool Profile, one-turn selection, legacy, public views and rollback cancellation passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, default=smoke.SERVER)
    smoke.SERVER = parser.parse_args().server.resolve()
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), Model) as upstream:
        thread = threading.Thread(target=upstream.serve_forever, daemon=True)
        thread.start()
        try:
            endpoint = f"http://127.0.0.1:{upstream.server_port}/chat/completions"
            with tempfile.TemporaryDirectory(prefix="mingo-skills-http-") as temporary:
                root = Path(temporary)
                verify(root / "json", endpoint, False)
                verify(root / "sqlite", endpoint, True)
        finally:
            upstream.shutdown()
            thread.join(timeout=5)


if __name__ == "__main__":
    main()
