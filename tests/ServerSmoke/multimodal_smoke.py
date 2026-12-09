"""Offline HTTP acceptance for attachments and public metadata; no account/model required."""
import base64, json, os, socket, subprocess, sys, threading, time, urllib.request, urllib.error
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FOLDER = ROOT / '.artifacts-agent' / ('stage710-http-' + str(time.time_ns()))
FOLDER.mkdir(parents=True)
requests = []
class Upstream(BaseHTTPRequestHandler):
    def log_message(self, *args): pass
    def do_POST(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            chunks = []
            while True:
                length = int(self.rfile.readline().split(b';')[0], 16)
                if length == 0: self.rfile.readline(); break
                chunks.append(self.rfile.read(length)); self.rfile.read(2)
            payload = b''.join(chunks)
        else: payload = self.rfile.read(int(self.headers['Content-Length']))
        requests.append(json.loads(payload))
        data = b'data: {"choices":[{"delta":{"content":"attachment verified"},"finish_reason":"stop"}]}\n\n'
        self.send_response(200); self.send_header('Content-Type', 'text/event-stream'); self.send_header('Content-Length', str(len(data))); self.end_headers(); self.wfile.write(data)

def free_port():
    with socket.socket() as s: s.bind(('127.0.0.1', 0)); return s.getsockname()[1]
port = free_port()
upstream = ThreadingHTTPServer(('127.0.0.1', 0), Upstream)
threading.Thread(target=upstream.serve_forever, daemon=True).start()
base = f'http://127.0.0.1:{port}'
server = None
def call(path, data=None, method='GET', raw=None):
    payload = raw if raw is not None else json.dumps(data).encode() if data is not None else None
    req = urllib.request.Request(base + path, data=payload, method=method, headers={'Content-Type': 'application/octet-stream' if raw is not None else 'application/json'})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            body = r.read(); return r.status, json.loads(body) if body else None
    except urllib.error.HTTPError as e: return e.code, e.read().decode()
def start():
    global server
    dll = Path(os.environ.get('MINGO_MEDIA_SERVER', ROOT / '.artifacts-agent/stage710/MinGo.Agents.Server.dll'))
    server = subprocess.Popen(['dotnet', str(dll), '--urls', base, '--contentRoot', str(FOLDER), '--webroot', str(ROOT / 'src/Application/Web/dist')],
        stdout=open(FOLDER/'server.log','a'), stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
    for _ in range(100):
        try:
            if call('/api/models')[0] == 200: return
        except OSError: pass
        time.sleep(.1)
    raise RuntimeError('Server did not start')
def complete(id):
    for _ in range(100):
        status, session = call('/api/sessions/' + id)
        if session.get('runs') and session['runs'][-1]['status'] in ('completed','failed','context_limit'): return session
        time.sleep(.05)
    raise RuntimeError('Run did not finish')
try:
    start()
    models = [dict(id='vision',protocol='chat',enabled=True,protocols=[dict(id='chat',streaming=True,tools=True,inputModalities=['text','image','file'],contextWindow=32768,maxOutputTokens=1024)]),
              dict(id='text',protocol='chat',enabled=True,protocols=[dict(id='chat',streaming=True,tools=True,inputModalities=['text'],contextWindow=32768,maxOutputTokens=1024)])]
    providers = [dict(id='local',kind='compatible',endpoint=f'http://127.0.0.1:{upstream.server_port}/v1',useBaseAddress=True,discoverModels=False,authentication='none',models=models)]
    assert call('/api/settings/providers', providers, 'PUT')[0] == 204
    png = base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aYfcAAAAASUVORK5CYII=')
    ids = []
    for name, content, media in [('note.txt',b'evidence marker','text/plain'),('pixel.png',png,'image/png'),('note.pdf',b'%PDF-1.4\n%%EOF','application/pdf')]:
        status, file = call('/api/attachments?name=' + name, method='POST', raw=content)
        assert status == 200 and file['mediaType'] == media
        ids.append(file['id']); (FOLDER/name).write_bytes(content)
    assert call('/api/attachments?name=binary',method='POST',raw=b'\x00\x01')[0] == 400
    assert call('/api/attachments?name=large.txt',method='POST',raw=b'x'*(5*1024*1024+1))[0] == 413
    text_id = call('/api/sessions',dict(modelId='local/text',harnessId='general'),'POST')[1]['id']
    assert call('/api/sessions/'+text_id+'/turns',dict(text='inspect',executionId='00000000-0000-4000-8000-000000000001',attachmentIds=[ids[1]]),'POST')[0] == 422
    assert call('/api/sessions/'+text_id)[1]['runs'] == [] and not requests
    id = call('/api/sessions',dict(modelId='local/vision',harnessId='general'),'POST')[1]['id']
    import uuid
    assert call('/api/sessions/'+id+'/turns',dict(text='',executionId=str(uuid.uuid4()),attachmentIds=ids),'POST')[0] == 202
    session = complete(id)
    assert session['runs'][-1]['status'] == 'completed' and len(session['messages'][0]['attachments']) == 3
    assert all(a['data'] == '' for a in session['messages'][0]['attachments'])
    parts = requests[-1]['messages'][-1]['content']
    assert len(parts) == 3 and parts[1]['image_url']['url'].endswith(base64.b64encode(png).decode())
    run = call('/api/sessions/'+id+'/runs/'+session['runs'][-1]['id'])[1]
    assert all(a['data'] == '' for a in run['attachments'])
    server.terminate(); server.wait(timeout=10); start()
    assert call('/api/sessions/'+id+'/turns',dict(text='follow up',executionId=str(uuid.uuid4())),'POST')[0] == 202
    assert complete(id)['runs'][-1]['status'] == 'completed'
    assert any(isinstance(m.get('content'),list) for m in requests[-1]['messages'])
    print('PASS: raw uploads, MIME sniffing, size rejection, unsupported model 422 with no run/call, attachment-only message, public metadata, native content blocks and restarted follow-up', flush=True)
    (FOLDER/'browser.json').write_text(json.dumps(dict(base=base,session=id,folder=str(FOLDER))),encoding='utf8')
    print(str(FOLDER/'browser.json'), flush=True)
    if '--hold' in sys.argv:
        while not (FOLDER/'stop').exists(): time.sleep(.5)
finally:
    if server and server.poll() is None: server.terminate(); server.wait(timeout=10)
    upstream.shutdown()
