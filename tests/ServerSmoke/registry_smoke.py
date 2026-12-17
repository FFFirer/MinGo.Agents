"""Online GitHub registry smoke test; downloads a pinned public archive."""
import argparse
import json
import sys
import os
from pathlib import Path
import tempfile
import threading
from unittest.mock import patch
sys.dont_write_bytecode = True
import smoke
from skills_management_smoke import result, names, Model, PURE_PROFILE, create, submit
from profiles_smoke import call

REPO = 'anthropics/skills'
COMMIT = 'c82f95bc9d46711013adb11f692bcd915f559ce0'

def run(endpoint, sqlite):
    with tempfile.TemporaryDirectory(prefix='mingo-registry-live-') as temp:
        root = Path(temp)
        catalog = root / 'profiles.json'
        catalog.write_text(json.dumps({'schemaVersion': 1, 'profiles': [PURE_PROFILE]}))
        env = {'Agent__HarnessProfilesPath': str(catalog),'SkillRegistry__GitHub__Repositories__0': REPO,
               'SkillRegistry__GitHub__Commits__0': REPO + '@' + COMMIT}
        def start():
            with patch.dict(os.environ, env):
                return smoke.launch(root, endpoint, sqlite)
        process, log, base = start()
        try:
            preview = result(call(base, '/api/skill-registry-previews', {'registryId':'github', 'itemId':REPO, 'revision':COMMIT, 'skillPath':'skills/algorithmic-art'}), 200)
            assert preview['version'] == COMMIT and preview['files']
            result(call(base, '/api/skill-packages', {'previewToken':preview['previewToken']}), 200)
            item = names(base, '/api/skills')[preview['name']]
            assert item['status'] == 'disabled'
            item = result(call(base, '/api/skills/' + item['id'] + '/state', {'enabled':True, 'digest':item['digest'], 'revision':item['registryRevision']}, 'PUT'), 200)
            assert item['status'] == 'enabled'
            session = create(base, 'Registry smoke')
            assert item['id'] in {s['id'] for s in result(call(base, '/api/sessions/' + session['id'] + '/skills'), 200)}
            request, _ = submit(base, session, item)
            assert any(preview['text'] in str(message.get('content', '')) for message in request['messages'])
            smoke.stop(process, log)
            env.clear()
            env['Agent__HarnessProfilesPath'] = str(catalog)
            process, log, base = start()
            item = names(base, '/api/skills')[preview['name']]
            assert item['status'] == 'enabled'
            submit(base, session, item)
            result(call(base, '/api/skill-packages/' + preview['packageId'] + '?digest=' + item['digest'] + '&revision=' + item['registryRevision'], method='DELETE'), 204)
            assert preview['name'] not in names(base, '/api/skills')
            assert item['id'] not in {s['id'] for s in result(call(base, '/api/sessions/' + session['id'] + '/skills'), 200)}
            print('Live registry preview, install, enable, restart and uninstall passed.')
        finally:
            smoke.stop(process, log)

if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', type=Path, default=smoke.SERVER)
    smoke.SERVER = parser.parse_args().server.resolve()
    with smoke.ThreadingHTTPServer(('127.0.0.1', 0), Model) as upstream:
        worker = threading.Thread(target=upstream.serve_forever, daemon=True)
        worker.start()
        try:
            for sqlite in (False, True):
                run(f'http://127.0.0.1:{upstream.server_port}/chat/completions', sqlite)
        finally:
            upstream.shutdown()
            worker.join(timeout=5)
