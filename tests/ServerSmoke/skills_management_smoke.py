"""Offline skill management and project scope coverage, with an optional Web fixture."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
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
from unittest.mock import patch

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import approve, call, events
from workspace_smoke import Model as WorkspaceModel


PURE_PROFILE = {"id": "notes", "name": "纯对话", "instructions": "Host instructions",
                "defaultModel": "smoke/model", "models": [{"id": "smoke/model", "version": "1"}],
                "tools": [], "maxToolRounds": 0, "includeGeneralTools": False}


class Model(WorkspaceModel):
    reject_once = threading.Event()
    failure_gate = threading.Lock()

    def reject(self, prompt):
        if isinstance(prompt, list):
            prompt = next((part.get("text") for part in prompt if part.get("type") == "text"), None)
        with self.failure_gate:
            if prompt != "FAIL-ONCE" or not self.reject_once.is_set():
                return False
            self.reject_once.clear()
        self.send_error(500, "Offline fixture failure")
        return True


def document(name, text, header=""):
    return f"---\nname: {name}\ndescription: >\n  A useful {name} skill.\n{header}---\n{text}\n".encode()


def write_skill(root, name, text, header=""):
    directory = root / ".agents" / "skills" / name
    directory.mkdir(parents=True, exist_ok=True)
    file = directory / "SKILL.md"
    file.write_bytes(document(name, text, header))
    return file


def upload(base, contents, field="file", two_files=False):
    boundary = uuid.uuid4().hex
    header = f'--{boundary}\r\nContent-Disposition: form-data; name="{field}"; filename="ignored.md"\r\n\r\n'.encode()
    payload = header + contents + b"\r\n"
    if two_files:
        payload += header + contents + b"\r\n"
    payload += f"--{boundary}--\r\n".encode()
    request = urllib.request.Request(base + "/api/skills", payload, method="POST",
                                     headers={"Content-Type": f"multipart/form-data; boundary={boundary}"})
    return send(request)


def send(request):
    try:
        response = urllib.request.urlopen(request, timeout=15)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        return response.status, json.loads(response.read() or b"{}")


def result(reply, status, code=None):
    actual, body = reply
    assert actual == status, reply
    if code is not None:
        assert body["code"] == code, reply
    return body


def enable(base, path, item, enabled=True, status=200, code=None):
    return result(call(base, f"{path}/{item['id']}/state", {"enabled": enabled, "digest": item["digest"]}, "PUT"), status, code)


def remove(base, path, item, status=204, code=None):
    return result(call(base, f"{path}/{item['id']}?digest={item['digest']}", method="DELETE"), status, code)


def create(base, title, workspace=None):
    return result(call(base, "/api/sessions", {"modelId": "smoke/model", "harnessId": "coding" if workspace else "notes",
                                               "title": title, "workspaceId": workspace}), 201)


def submit(base, session, skill, status=202, code=None):
    sid = session["id"]
    execution = str(uuid.uuid4())
    turn = {"text": "Summarize today's decisions", "skill": {field: skill[field] for field in ("id", "digest")},
            "executionId": execution, "sessionRevision": result(call(base, f"/api/sessions/{sid}"), 200)["revision"]}
    before = len(Model.requests)
    result(call(base, f"/api/sessions/{sid}/turns", turn), status, code)
    if status == 202:
        stream = events(base, sid, execution)
        assert stream[-1]["type"] == "done", stream
        return Model.requests[before], stream
    assert len(Model.requests) == before


def names(base, path):
    return {item["name"]: item for item in result(call(base, path), 200)}


def verify(folder, endpoint, sqlite, hold):
    folder.mkdir()
    catalog = folder / "profiles.json"
    catalog.write_text(json.dumps({"schemaVersion": 1, "profiles": [PURE_PROFILE]}))
    a, b = folder / "Workspace-A", folder / "Workspace-B"
    project_a = write_skill(a, "decision-notes", "PROJECT-A-PRIVATE")
    project_b = write_skill(b, "decision-notes", "PROJECT-B-PRIVATE")
    mounted = folder / "mounted" / "group" / "mounted-skill"
    mounted.mkdir(parents=True)
    mounted_file = mounted / "SKILL.md"
    mounted_file.write_bytes(document("mounted-skill", "MOUNTED-V1"))
    mount_root = folder / "mounted"
    for root in (a, b):
        directory = root / "shared" / "mounted-skill"
        directory.mkdir(parents=True)
        (directory / "SKILL.md").write_bytes(document("mounted-skill", "WORKSPACE-MOUNT"))
    for root, label in ((a, "A"), (b, "B")):
        (root / "sample.txt").write_text("DATA-" + label)
    (a / "AGENTS.md").write_text("PROJECT-RULE-A")
    if hold:
        shutil.copytree(smoke.ROOT / "src/Application/Web/dist", folder / "wwwroot")

    def start(skills_enabled=True):
        with patch.dict(os.environ, {"Agent__HarnessProfilesPath": str(catalog), "Agent__EnableMeetingNotesSkill": "true",
                                     "Agent__SkillsEnabled": str(skills_enabled).lower(),
                                     "Agent__SkillLibraries__0__Id": "local", "Agent__SkillLibraries__0__Name": "Local",
                                     "Agent__SkillLibraries__0__Root": str(mount_root), "Agent__SkillLibraries__0__Mode": "Recursive",
                                     "Agent__SkillLibraries__1__Id": "shared", "Agent__SkillLibraries__1__Name": "Shared",
                                     "Agent__SkillLibraries__1__Root": "shared", "Agent__SkillLibraries__1__Scope": "workspace",
                                     "Agent__SkillLibraries__2__Id": "invalid", "Agent__SkillLibraries__2__Name": "Invalid",
                                     "Agent__SkillLibraries__2__Root": "relative-not-allowed"}):
            return smoke.launch(folder, endpoint, sqlite)

    process, log, base = start()
    try:
        aid, bid = [result(call(base, "/api/settings/workspaces", {"path": str(root), "enable": True}), 200)["selectedId"]
                    for root in (a, b)]
        app, a_path, b_path = "/api/skills", f"/api/workspaces/{aid}/skills", f"/api/workspaces/{bid}/skills"
        local = names(base, app)["mounted-skill"]
        diagnostics = result(call(base, app + "/libraries"), 200)
        assert any(d["id"] == "invalid" and d["errorCode"] == "skill_invalid_library" for d in diagnostics)
        ma = names(base, a_path)["mounted-skill"]
        mb = names(base, b_path)["mounted-skill"]
        assert local["relativePath"] == "group/mounted-skill" and len({local["id"], ma["id"], mb["id"]}) == 3
        result(call(base, f"{b_path}/{ma['id']}"), 404, "skill_not_found")
        enable(base, app, local)
        enable(base, a_path, ma)
        remove(base, app, local, 403, "skill_read_only")
        mounted_file.write_bytes(document("mounted-skill", "MOUNTED-V2"))
        enable(base, app, local, status=409, code="skill_version_changed")
        assert names(base, app)["mounted-skill"]["status"] == "changed"
        inline = names(base, app)["meeting-notes"]
        marker = "APPLICATION-PRIVATE"
        body = document("decision-notes", f'{marker}\n<img src="/unexpected-resource" onerror="window.skillXss=true">')
        imported = result(upload(base, body), 201)
        assert imported["status"] == "disabled" and imported["canEnable"] and imported["canRemove"], imported
        assert imported["digest"] == hashlib.sha256(body).hexdigest().upper() and marker in imported["text"], imported
        assert result(call(base, f"{app}/{imported['id']}"), 200) == imported
        assert "text" not in names(base, app)["decision-notes"]
        first = names(base, a_path)["decision-notes"]
        second = names(base, b_path)["decision-notes"]
        assert len({imported["id"], first["id"], second["id"]}) == 3
        assert first["requiresWorkspace"] and not first["canRemove"]
        assert result(call(base, f"{a_path}/{first['id']}"), 200)["text"].strip() == "PROJECT-A-PRIVATE"
        result(call(base, f"{b_path}/{first['id']}"), 404, "skill_not_found")
        enable(base, b_path, first, status=404, code="skill_not_found")
        enable(base, app, inline, False, 403, "skill_read_only")
        remove(base, app, inline, 403, "skill_read_only")
        remove(base, app, first, 404, "skill_not_found")
        hostile = urllib.request.Request(base + app, headers={"Origin": "https://unrelated.example"})
        result(send(hostile), 403, "skill_management_forbidden")
        enable(base, app, imported)
        enable(base, a_path, first)
        pure = create(base, "纯对话技能")
        project = create(base, "项目代码评审", aid)
        other = create(base, "另一个项目", bid)
        submit(base, pure, local, 409, "skill_version_changed")
        submit(base, other, ma, 404, "skill_not_found")

        if hold:
            application = folder / "data" / "skills" / "decision-notes" / "SKILL.md"
            files = {"application": str(application), "project": str(project_a), "projectB": str(project_b)}
            standalone = folder / "SKILL.md"
            standalone.write_bytes(document("browser-import", "Browser import marker <script>window.skillXss=true</script>"))
            Model.reject_once.set()
            print(json.dumps(dict(base=base, folder=str(folder), pure=pure["id"], project=project["id"], other=other["id"],
                                  a=aid, b=bid, files=files, upload=str(standalone), stop=str(folder / "stop")),
                             ensure_ascii=False), flush=True)
            while not (folder / "stop").exists():
                if (folder / "release").exists():
                    Model.release.set()
                    (folder / "release").unlink()
                if (folder / "fail-once").exists():
                    Model.reject_once.set()
                    (folder / "fail-once").unlink()
                time.sleep(.2)
            return

        for malformed, code in (
            (b"\xff", "skill_invalid_utf8"),
            (b"---\nname: [oops\n---\nInvalid YAML", "skill_invalid_yaml"),
            (document("../outside", "invalid name"), "skill_invalid_name"),
            (document("no-body", "   "), "skill_empty_body"),
            (document("with-alias", "body", "example: &a other\ncopy: *a\n"), "skill_invalid_yaml"),
            (document("with-duplicates", "body", "name: duplicate\n"), "skill_invalid_yaml"),
            (document("deep", "body", "example: " + "[" * 15 + "x" + "]" * 15 + "\n"), "skill_invalid_yaml"),
        ):
            result(upload(base, malformed), 400, code)
        result(upload(base, body, "wrong"), 400, "skill_invalid_upload")
        result(upload(base, body, two_files=True), 400, "skill_invalid_upload")
        result(upload(base, body), 409, "skill_name_conflict")
        result(upload(base, document("too-large", "Z" * (128 * 1024))), 413, "skill_too_large")
        managed = result(upload(base, document("requires-tool", "TOOL-PRIVATE", "allowed-tools: workspace_edit\n"
            "metadata:\n  mingo-required-tools: workspace_read\n")), 201)
        assert managed["allowedTools"] == "workspace_edit" and managed["requiredTools"] == ["workspace_read"], managed
        enable(base, app, managed)
        submit(base, pure, managed, 422)

        bad = write_skill(a, "broken", "Invalid directory name")
        bad.write_bytes(document("mismatch", "Ignored"))
        large = write_skill(a, "too-large", "Z" * (128 * 1024))
        sibling = names(base, a_path)
        assert sibling["broken"]["errorCode"] == "skill_name_mismatch" and sibling["too-large"]["errorCode"] == "skill_too_large"
        assert sibling["decision-notes"]["status"] == "enabled"
        outside = folder / "outside.md"
        outside.write_bytes(document("linked", "OUTSIDE-PRIVATE"))
        linked = project_a.parent.parent / "linked"
        linked.mkdir()
        try:
            (linked / "SKILL.md").symlink_to(outside)
        except OSError:
            print("Skill link test skipped because the OS denied symbolic link creation.", flush=True)
        else:
            assert names(base, a_path)["linked"]["errorCode"] == "skill_unsafe_path"
        assert outside.read_bytes() == document("linked", "OUTSIDE-PRIVATE")
        assert large.exists() and bad.exists()

        def session_skills(session):
            return result(call(base, f"/api/sessions/{session['id']}/skills"), 200)

        assert [item["id"] for item in session_skills(pure) if item["available"]] == [inline["id"], imported["id"]]
        assert first["id"] in {item["id"] for item in session_skills(project)}
        assert all(item["source"] != "project" for item in session_skills(other))
        submit(base, pure, first, 404, "skill_not_found")
        submit(base, other, first, 404, "skill_not_found")
        request, stream = submit(base, pure, imported)
        assert not request.get("tools") and json.dumps(request).count(marker) == 1 and marker not in json.dumps(stream)
        def check_public_rules(stream):
            path = f"/api/sessions/{project['id']}"
            session = result(call(base, path), 200)
            run = session["runs"][-1]
            detail = result(call(base, f"{path}/runs/{run['id']}"), 200)
            assert [item["text"] for item in stream if item["type"] == "project_rules"] == ["AGENTS.md"]
            assert run["projectRuleSource"] == detail["projectRuleSource"] == "AGENTS.md"
            for payload in (stream, session, detail):
                text = json.dumps(payload, ensure_ascii=False)
                assert json.dumps(str(a), ensure_ascii=False)[1:-1] not in text and a.as_posix() not in text
                assert "PROJECT-A-PRIVATE" not in text and "PROJECT-A-V2" not in text.replace("PROJECT-A-V2-DESCRIPTION", "")

        request, stream = submit(base, project, first)
        assert "PROJECT-A-PRIVATE" in json.dumps(request) and "PROJECT-B-PRIVATE" not in json.dumps(request)
        assert any(m["role"] == "system" and "PROJECT-RULE-A" in m["content"] for m in request["messages"])
        check_public_rules(stream)
        public = (session_skills(pure), session_skills(project), names(base, a_path), names(base, app))
        assert marker not in json.dumps(public) and "PROJECT-A-PRIVATE" not in json.dumps(public) and str(a) not in json.dumps(public)

        previous = project_a.read_bytes()
        updated = document("decision-notes", "PROJECT-A-V2", "metadata:\n  mingo-required-tools: workspace_read\n")
        updated = updated.replace(b"A useful decision-notes skill.", b"PROJECT-A-V2-DESCRIPTION")
        project_a.write_bytes(updated)
        changed = names(base, a_path)["decision-notes"]
        assert changed["status"] == "changed" and changed["id"] == first["id"] and changed["digest"] != first["digest"]
        visible = session_skills(project)
        assert not any(item["id"] == first["id"] for item in visible)
        assert changed["digest"] not in json.dumps(visible) and "PROJECT-A-V2-DESCRIPTION" not in json.dumps(visible)
        submit(base, project, first, 409, "skill_version_changed")
        submit(base, project, changed, 409, "skill_version_changed")
        submit(base, other, changed, 404, "skill_not_found")
        enable(base, a_path, first, status=409, code="skill_version_changed")
        enable(base, a_path, changed)
        selected = next(item for item in session_skills(project) if item["id"] == changed["id"])
        assert selected["digest"] == changed["digest"] and selected["description"] == "PROJECT-A-V2-DESCRIPTION"
        assert selected["requiredTools"] == ["workspace_read"]
        assert project_a.read_bytes() != previous and project_a.read_bytes() == updated
        sid = project["id"]
        execution = str(uuid.uuid4())
        revision = result(call(base, f"/api/sessions/{sid}"), 200)["revision"]
        result(call(base, f"/api/sessions/{sid}/turns", {"text": "EDIT", "executionId": execution, "sessionRevision": revision,
                    "skill": {field: changed[field] for field in ("id", "digest")}}), 202)
        stream = events(base, sid, execution)
        assert stream[-1]["type"] == "approval_required"
        check_public_rules(stream)
        assert (a / "sample.txt").read_text() == "DATA-A"
        project_a.write_bytes(document("decision-notes", "PROJECT-A-V3"))
        # Pause new skill use, then finish the accepted run with its original snapshot.
        state = folder / "data" / "skills.settings.json"
        saved_state = state.read_bytes()
        smoke.stop(process, log)
        process = log = None
        process, log, base = start(False)
        assert session_skills(pure) == session_skills(project) == []
        assert names(base, app)["decision-notes"]["status"] == "enabled"
        assert result(call(base, f"/api/sessions/{pure['id']}"), 200)["runs"][-1]["skill"]["digest"] == imported["digest"]
        submit(base, pure, inline, 404, "skill_not_found")
        submit(base, pure, imported, 404, "skill_not_found")
        submit(base, create(base, "Project while skills are paused", aid), changed, 404, "skill_not_found")
        result(upload(base, document("paused-import", "Should not be written")), 403, "skills_disabled")
        assert "paused-import" not in names(base, app)
        pure_id = pure["id"]
        ordinary = str(uuid.uuid4())
        result(call(base, f"/api/sessions/{pure_id}/turns", {"text": "Ordinary chat", "executionId": ordinary}), 202)
        assert events(base, pure_id, ordinary)[-1]["type"] == "done"
        assert marker not in json.dumps(Model.requests[-1])
        stream = approve(base, sid)
        assert stream[-1]["type"] == "done"
        check_public_rules(stream)
        resumed_request = json.dumps(Model.requests[-1])
        assert resumed_request.count("PROJECT-A-V2") == 1 and "PROJECT-A-V3" not in resumed_request
        assert (a / "sample.txt").read_text() == "EDITED-A"
        assert state.read_bytes() == saved_state

        smoke.stop(process, log)
        process = log = None
        process, log, base = start()
        assert imported["id"] in {item["id"] for item in session_skills(pure)}
        assert inline["id"] in {item["id"] for item in session_skills(pure)}
        assert state.read_bytes() == saved_state
        enable(base, app, imported, False)
        submit(base, pure, imported, 404, "skill_not_found")
        assert result(call(base, f"/api/sessions/{pure['id']}"), 200)["runs"][-2]["skill"]["digest"] == imported["digest"]

        # Concurrent edits to different entries must preserve both decisions.
        with ThreadPoolExecutor(max_workers=6) as pool:
            futures = [pool.submit(enable, base, path, item, enabled) for path, item, enabled in
                       [(app, imported, True), (app, managed, False), (b_path, second, True)]]
            for future in futures:
                future.result()
            race = document("racing-import", "race marker")
            assert sorted(pool.map(lambda _: upload(base, race)[0], range(6))) == [201, 409, 409, 409, 409, 409]
        enable(base, app, names(base, app)["mounted-skill"])
        smoke.stop(process, log)
        process = log = None
        abandoned = folder / "data" / f"skills-{uuid.uuid4().hex}.tmp"
        abandoned.mkdir()
        (abandoned / "SKILL.md").write_bytes(document("abandoned", "Unused write"))
        mount_root = folder / "mounted-replacement"
        replacement = mount_root / "group" / "mounted-skill"
        replacement.mkdir(parents=True)
        (replacement / "SKILL.md").write_bytes(mounted_file.read_bytes())
        process, log, base = start()
        replacement_item = names(base, app)["mounted-skill"]
        assert replacement_item["id"] != local["id"] and replacement_item["status"] == "disabled"
        result(call(base, f"{app}/{local['id']}"), 404, "skill_not_found")
        assert not abandoned.exists()
        assert names(base, app)["decision-notes"]["status"] == "enabled"
        assert names(base, app)["requires-tool"]["status"] == "disabled"
        assert names(base, b_path)["decision-notes"]["status"] == "enabled"
        assert not list((folder / "data").glob("skills-*.tmp"))
        root = b.with_name("Workspace-B-moved")
        shutil.copytree(b, root)
        new_id = result(call(base, "/api/settings/workspaces", {"path": str(root), "enable": True}), 200)["selectedId"]
        b.rename(b.with_name("Workspace-B-offline"))
        result(call(base, b_path), 404, "skill_not_found")
        submit(base, other, second, 404, "skill_not_found")
        relocated = names(base, f"/api/workspaces/{new_id}/skills")["decision-notes"]
        assert relocated["status"] == "disabled" and relocated["id"] != second["id"]
        application = folder / "data" / "skills" / "decision-notes" / "SKILL.md"
        application.write_bytes(document("decision-notes", "APP-V2"))
        remove(base, app, imported, 409, "skill_version_changed")
        current = names(base, app)["decision-notes"]
        assert current["status"] == "changed"
        remove(base, app, current)
        assert not application.exists()
        submit(base, pure, current, 404, "skill_not_found")
        assert result(upload(base, body), 201)["status"] == "disabled"
        catalog_root = project_a.parent.parent
        for index in range(501):
            (catalog_root / f"over-limit-{index}").mkdir()
        result(call(base, a_path), 422, "skill_catalog_limit")
        assert all(item["source"] != "project" for item in session_skills(project))
        print(f"Skills management ({'SQLite' if sqlite else 'JSON'}): scopes, preview, version privacy, concurrency, rollback switch, frozen approval and removal passed.", flush=True)
    finally:
        if process:
            smoke.stop(process, log)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, default=smoke.SERVER)
    parser.add_argument("--hold", action="store_true", help="serve pre-seeded skills and Web dist until a stop file is created")
    args = parser.parse_args()
    smoke.SERVER = args.server.resolve()
    with smoke.ThreadingHTTPServer(("127.0.0.1", 0), Model) as upstream:
        worker = threading.Thread(target=upstream.serve_forever, daemon=True)
        worker.start()
        try:
            endpoint = f"http://127.0.0.1:{upstream.server_port}/chat/completions"
            with tempfile.TemporaryDirectory(prefix="mingo-skills-management-") as temp:
                root = Path(temp).resolve()
                verify(root / "json", endpoint, False, args.hold)
                if not args.hold:
                    verify(root / "sqlite", endpoint, True, False)
        finally:
            upstream.shutdown()
            worker.join(timeout=5)


if __name__ == "__main__":
    main()
