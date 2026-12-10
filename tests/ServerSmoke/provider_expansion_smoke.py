"""Native DashScope and reviewed capacity settings through real HTTP/SSE, without real credentials."""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import uuid
from urllib.parse import parse_qs, urlsplit

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import call, events


class Upstream(smoke.BaseHTTPRequestHandler):
    fail = False
    window = 32768
    requests = []
    pages = []
    def log_message(self, *_): pass
    def respond(self, status, data, kind="application/json"):
        payload = data if isinstance(data, bytes) else json.dumps(data).encode()
        self.send_response(status); self.send_header("Content-Type", kind); self.send_header("Content-Length", str(len(payload))); self.end_headers(); self.wfile.write(payload)
    def do_GET(self):
        assert self.headers.get("Authorization") == "Bearer fixture-key"
        parsed = urlsplit(self.path); assert parsed.path == "/prefix/api/v1/models"
        page = int(parse_qs(parsed.query)["page_no"][0]); Upstream.pages.append(page)
        if self.fail and page == 2: self.respond(503, {}); return
        model = dict(model="qwen3-32b", features=["function-calling"], model_info=dict(context_window=self.window,max_output_tokens=2048), inference_metadata=dict(request_modality=["Text"]))
        self.respond(200, dict(success=True, output=dict(total=3,page_no=page,models=[model,dict(model="inventory-model")] if page == 1 else [dict(model="inventory-model")])))
    def do_POST(self):
        assert self.path == "/prefix/compatible-mode/v1/chat/completions"
        assert self.headers.get("Authorization") == "Bearer fixture-key"
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            parts=[]
            while True:
                size=int(self.rfile.readline().split(b";",1)[0],16)
                if not size:
                    while self.rfile.readline().strip(): pass
                    break
                parts.append(self.rfile.read(size)); assert self.rfile.read(2) == b"\r\n"
            data=b"".join(parts)
        else: data=self.rfile.read(int(self.headers["Content-Length"]))
        body=json.loads(data); Upstream.requests.append(body)
        assert body["enable_thinking"] is True and "reasoning_effort" not in body
        has_result=any(message["role"] == "tool" for message in body["messages"])
        if not has_result:
            delta=dict(reasoning_content="PRIVATE-THINKING-FIXTURE",tool_calls=[dict(index=0,id="clock",type="function",function=dict(name="utc_time",arguments="{}"))]); reason="tool_calls"
        else:
            previous=next(message for message in body["messages"] if message.get("tool_calls"))
            assert previous["reasoning_content"] == "PRIVATE-THINKING-FIXTURE"
            delta,reason=dict(content="dashscope-ok"),"stop"
        frame=dict(id="fixture-response",model="qwen3-32b",choices=[dict(delta=delta,finish_reason=reason)],usage=dict(prompt_tokens=10,completion_tokens=3))
        self.respond(200,("data: "+json.dumps(frame)+"\n\ndata: [DONE]\n\n").encode(),"text/event-stream")


def verify(root, endpoint, sqlite):
    root.mkdir()
    profile=root/"profiles.json"
    profile.write_text(json.dumps(dict(schemaVersion=1,profiles=[dict(id="private-checkpoint",name="Private checkpoint",tools=[dict(id="utc_time",version="1")],components=[dict(id="approval",version="1",parameters=dict(tools=["utc_time"]))])])))
    os.environ["Agent__HarnessProfilesPath"]=str(profile)
    process=log=None
    def start():
        previous=json.loads((root/"providers.json").read_text()) if (root/"providers.json").exists() else None
        return smoke.launch(root, endpoint, sqlite, previous)
    try:
        process,log,base=start()
        types=call(base,"/api/settings/provider-types")[1]
        assert all(region in types for region in ("dashscope","dashscope-intl","dashscope-us","dashscope-hk"))
        address=endpoint.removesuffix("/chat/completions")
        native=dict(id="qwen",kind="dashscope",endpoint=address,models=[dict(id="qwen3-32b",protocol="chat",discovered=True)],discoverModels=True)
        reviewed=dict(id="native",kind="openai",models=[dict(id="gpt-4.1",protocol="chat")],discoverModels=False)
        gateway=dict(id="gateway",kind="compatible",endpoint=address+"/chat/completions",authentication="none",models=[dict(id="gpt-4.1",protocol="chat")],discoverModels=False)
        for invalid in (dict(native,endpoint=address+"?unexpected=1"),dict(native,modelsEndpoint="https://elsewhere.test/models"),dict(native,kind="dashscope-unknown"),dict(native,models=[dict(id="qwen3-32b",protocol="messages")])):
            response=call(base,"/api/settings/providers",[invalid],"PUT")
            assert response[0]==400,(invalid,response)
        assert call(base,"/api/settings/providers",[native,reviewed,gateway],"PUT")[0] == 204
        assert call(base,"/api/settings/providers/qwen/credential",dict(apiKey="fixture-key"),"PUT")[0] == 204
        assert call(base,"/api/settings/providers/qwen/models")[0] == 200
        assert Upstream.pages[-2:] == [1,2]
        models=call(base,"/api/models")[1]
        known=next(model for model in models if model["id"]=="native/gpt-4.1")
        unknown=next(model for model in models if model["id"]=="gateway/gpt-4.1")
        assert known["contextWindow"]==1047576 and known["contextSource"].startswith("catalog:")
        assert unknown["contextWindow"] is None and unknown["contextSource"]=="application_default"
        code,session=call(base,"/api/sessions",dict(harnessId="private-checkpoint",modelId="qwen/qwen3-32b",reasoningEffort="high")); assert code==201,session
        sid=session["id"]
        assert call(base,f"/api/sessions/{sid}/configuration",dict(contextTokens=4096,outputTokens=512),"PATCH")[0]==200
        execution=str(uuid.uuid4())
        assert call(base,f"/api/sessions/{sid}/turns",dict(text="Use the clock",executionId=execution))[0]==202
        stream=events(base,sid,execution); assert stream[-1]["type"]=="approval_required",stream
        session=call(base,f"/api/sessions/{sid}")[1]; run=session["runs"][-1]
        assert "PRIVATE-THINKING-FIXTURE" not in json.dumps(stream)+json.dumps(session)
        smoke.stop(process,log); process=log=None
        process,log,base=start()
        assert call(base,f"/api/sessions/{sid}")[1]["contextLimits"]["windowTokens"]==4096
        execution=str(uuid.uuid4())
        assert call(base,f"/api/sessions/{sid}/runs/{run['id']}/decision",dict(id=run["approvalId"],revision=run["revision"],approved=True,executionId=execution))[0]==202
        stream=events(base,sid,execution); assert stream[-1]["type"]=="done",stream
        assert "PRIVATE-THINKING-FIXTURE" not in json.dumps(stream)+json.dumps(call(base,f"/api/sessions/{sid}")[1])
        Upstream.fail=True
        assert call(base,"/api/settings/providers/qwen/models")[0]==502
        qwen=call(base,"/api/settings/providers/qwen")[1]
        assert next(model for model in qwen["models"] if model["id"]=="qwen3-32b")["protocols"][0]["contextWindow"]==32768
        Upstream.fail=False; Upstream.window=65536
        assert call(base,"/api/settings/providers/qwen/models")[0]==200
        assert call(base,f"/api/sessions/{sid}")[1]["contextLimits"]["windowTokens"]==4096
        public=call(base,"/api/settings/providers")[1]
        assert "fixture-key" not in json.dumps(public)
        print(f"Providers HTTP ({'SQLite' if sqlite else 'JSON'}): regional types, native pagination, settings/source isolation, failed refresh preserves inventory, frozen budget, approval restart with private reasoning replay and public redaction passed",flush=True)
    finally:
        Upstream.fail=False; Upstream.window=32768
        if process is not None: smoke.stop(process,log)
        os.environ.pop("Agent__HarnessProfilesPath",None)


def main():
    parser=argparse.ArgumentParser(); parser.add_argument("--server",required=True,type=Path); args=parser.parse_args(); smoke.SERVER=args.server.resolve()
    with smoke.ThreadingHTTPServer(("127.0.0.1",0),Upstream) as upstream:
        worker=threading.Thread(target=upstream.serve_forever,daemon=True); worker.start()
        try:
            endpoint=f"http://127.0.0.1:{upstream.server_port}/prefix/compatible-mode/v1/chat/completions"
            with tempfile.TemporaryDirectory(prefix="mingo-providers-http-") as folder:
                for sqlite in (False,True): verify(Path(folder)/("sqlite" if sqlite else "json"),endpoint,sqlite)
        finally: upstream.shutdown(); worker.join(timeout=5)

if __name__=="__main__": main()
