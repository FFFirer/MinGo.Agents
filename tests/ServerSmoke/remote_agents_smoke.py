"""Complete remote agent protocol fixture; local Server has zero models. --hold serves the Web acceptance fixture."""
import argparse
import copy
import json
import os
from pathlib import Path
import shutil
import socket
import sys
import tempfile
import threading
import time
from datetime import datetime, timezone
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import call


class Remote(BaseHTTPRequestHandler):
    records = {}
    runs = {}
    effects = 0
    submissions = 0
    queries = 0
    commands = 0
    lock = threading.Lock()

    def log_message(self, *_): pass
    def read_json(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            chunks=[]
            while True:
                size=int(self.rfile.readline().split(b";",1)[0],16)
                if not size:
                    while self.rfile.readline().strip(): pass
                    break
                chunks.append(self.rfile.read(size)); assert self.rfile.read(2)==b"\r\n"
            return json.loads(b"".join(chunks))
        return json.loads(self.rfile.read(int(self.headers.get("Content-Length",0))) or b"{}")
    def reply(self, status, data):
        raw=json.dumps(data).encode(); self.send_response(status); self.send_header("Content-Type","application/json")
        self.send_header("Content-Length",str(len(raw))); self.end_headers()
        try: self.wfile.write(raw)
        except ConnectionError: pass
    def authorized(self):
        if self.headers.get("Authorization")!="Bearer PRIVATE-REMOTE-CREDENTIAL":
            self.reply(401,{}); return False
        return True
    def ids(self):
        parts=self.path.strip("/").split("/")
        assert parts[0:2]==["prefix","sessions"] and parts[3]=="invocations",self.path
        return parts[2],parts[4],parts[5] if len(parts)>5 else None
    def do_GET(self):
        if not self.authorized(): return
        session,invocation,_=self.ids()
        with Remote.lock:
            Remote.queries+=1
            record=Remote.records.get((session,invocation))
            if not record or record["prompt"]=="unknown": return self.reply(404,{})
            if record["missing"]>0: record["missing"]-=1; return self.reply(404,{})
            status=copy.deepcopy(record["status"]); delay=record.get("delay",0)
            if delay:
                status["state"]="completed"; status["output"]="late remote answer"
                record["status"]=copy.deepcopy(status)
        if delay: time.sleep(delay)
        self.reply(200,status)
    def do_POST(self):
        if not self.authorized(): return
        session,invocation,action=self.ids(); body=self.read_json()
        with Remote.lock:
            if action is None:
                Remote.submissions+=1
                assert (session,invocation) not in Remote.records,"Duplicate remote dispatch"
                prompt=body["prompt"]
                state={"wait":"waiting_for_human","paused":"paused","reconcile":"needs_reconciliation","cancel":"running","slow":"running"}.get(prompt,"completed")
                run=str(uuid.uuid4()); at=datetime.now(timezone.utc).isoformat()
                status=dict(invocationId=invocation,runId=run,state=state,revision=1,output="remote answer" if state=="completed" else None,
                    inspection="Remote checkpoint inspected", modelCalls=[dict(id=str(uuid.uuid4()),revision=1,startedAt=at,endedAt=at,status="completed",input=11,output=4)] if state=="completed" else None,
                    approval=dict(id=str(uuid.uuid4()),summary="远端请求批准一次外部操作") if state=="waiting_for_human" else None,
                    privateContinuation="PRIVATE-REMOTE-CONTINUATION",credentials="PRIVATE-UPSTREAM-SECRET")
                record=dict(prompt=prompt,status=status,missing=2 if prompt=="lost" else 0,delay=2 if prompt=="slow" else 0,effected=state not in ("waiting_for_human","paused"))
                Remote.effects+=int(record["effected"])
                Remote.records[session,invocation]=record; Remote.runs[run]=record
                if prompt in ("lost","unknown"):
                    self.connection.shutdown(socket.SHUT_RDWR); self.connection.close(); return
            elif action=="cancel":
                Remote.commands+=1; record=Remote.records[session,invocation]
                record["status"]["state"]="cancelled"; record["status"]["revision"]+=1; status=record["status"]
            else:
                Remote.commands+=1
                record=Remote.runs[body["runId"]]
                assert body["revision"]==record["status"]["revision"]
                if action=="decision": assert body["decision"]["id"]==record["status"]["approval"]["id"]
                if action=="reconcile": assert body["reconciliation"]["evidence"]
                if not record["effected"]:
                    Remote.effects+=1; record["effected"]=True
                state="paused" if action=="decision" and body["decision"]["approved"] else "completed"
                status=dict(record["status"],invocationId=invocation,state=state,revision=body["revision"]+1,output="remote recovered answer" if state=="completed" else None,approval=None)
                record["status"]=status; Remote.records[session,invocation]=record
        self.reply(200,status)


def config(endpoint):
    full=dict(id="remote",name="离线远端专家",version="1",endpoint=endpoint,tokenEnvironment="MINGO_REMOTE_FIXTURE_TOKEN",
        timeoutSeconds=3,query=True,cancel=True,resume=True,approval=True,reconciliation=True,inspection=True,modelCalls=True)
    blind=dict(full,id="blind",name="仅派发 Agent",query=False,cancel=False,resume=False,approval=False,reconciliation=False,inspection=False,modelCalls=False)
    limited=dict(blind,id="limited",name="只读恢复 Agent",query=True)
    return dict(Agent=dict(RemoteAgents=[full,blind,limited]))


def create(base, backend="remote"):
    status,session=call(base,"/api/sessions",dict(backendId=backend,title="Remote test"))
    assert status==201,(status,session)
    assert session["modelId"]=="" and session["remote"]["backendId"]==backend
    return session


def submit(base,session,prompt,operation=None):
    body=dict(operationId=operation or str(uuid.uuid4()),prompt=prompt,revision=session["revision"])
    code,result=call(base,f"/api/sessions/{session['id']}/remote/turns",body); assert code==200,(code,result)
    return result,body


def refresh(base,session):
    run=session["runs"][-1]
    status,result=call(base,f"/api/sessions/{session['id']}/remote/runs/{run['id']}/refresh",{})
    assert status==200,(status,result)
    return result


def command(base,session,kind,**fields):
    run=session["runs"][-1]; remote=run["remote"]
    operation=dict(id=str(uuid.uuid4()),kind=kind,revision=remote.get("revision"),**fields)
    body=dict(operation=operation,revision=session["revision"])
    path=f"/api/sessions/{session['id']}/remote/runs/{run['id']}/commands"
    status,result=call(base,path,body); assert status==200,(status,result)
    return result,path,body


def verify(directory, endpoint, sqlite):
    directory.mkdir(parents=True)
    document=config(endpoint); (directory/"appsettings.json").write_text(json.dumps(document))
    process,log,base=smoke.launch(directory,"http://127.0.0.1:9/unused",sqlite,provider_settings=[])
    try:
        assert call(base,"/api/models")[1]==[]
        catalog=call(base,"/api/agents")[1]; assert len(catalog)==3
        assert "endpoint" not in json.dumps(catalog).lower() and "PRIVATE-" not in json.dumps(catalog)
        session=create(base); before=Remote.effects; dispatches=Remote.submissions
        pending,body=submit(base,session,"lost"); run=pending["runs"][-1]
        assert run["remote"]["state"]=="pending_confirmation" and Remote.effects==before+1
        code,repeated=call(base,f"/api/sessions/{session['id']}/remote/turns",body); assert code==200
        assert repeated["runs"][-1]["remote"]["state"]=="pending_confirmation"
        process.kill(); process.wait(timeout=5); log.close(); process=None
        process,log,base=smoke.launch(directory,"http://127.0.0.1:9/unused",sqlite,provider_settings=[])
        pending=refresh(base,pending); assert pending["runs"][-1]["remote"]["state"]=="pending_confirmation"
        done=refresh(base,pending); assert done["runs"][-1]["status"]=="completed" and done["runs"][-1]["id"]==run["id"]
        assert done["runs"][-1]["remote"]["runId"]
        assert Remote.effects==before+1 and Remote.submissions==dispatches+1
        for _ in range(3): done=refresh(base,done)
        usage=call(base,f"/api/usage?sessionId={session['id']}")[1]
        assert usage["summary"]["requests"]==1 and usage["summary"]["input"]==11 and usage["summary"]["output"]==4,usage
        assert len(done["messages"])==2 and "PRIVATE-" not in json.dumps(done)
        followup,_=submit(base,done,"followup")
        assert followup["remote"]["sessionId"]==session["remote"]["sessionId"] and len(followup["messages"])==4
        assert call(base,f"/api/usage?sessionId={session['id']}")[1]["summary"]["requests"]==2
        assert call(base,f"/api/sessions/{session['id']}/model",dict(modelId="remote",revision=done["revision"]),"PATCH")[0]==400
        assert call(base,f"/api/sessions/{session['id']}/workspace",dict(workspaceId=None,revision=done["revision"]),"PATCH")[0]==400

        blind=create(base,"blind"); queries=Remote.queries; effects=Remote.effects
        blind,_=submit(base,blind,"unknown"); blind=refresh(base,blind); assert Remote.queries==queries
        current=blind["runs"][-1]
        path=f"/api/sessions/{blind['id']}/remote/runs/{current['id']}/resolution"
        evidence=dict(id=str(uuid.uuid4()),invocationId=current["remote"]["invocationId"],revision=blind["revision"],outcome="completed",evidence="Checked external receipt",output="verified externally")
        code,settled=call(base,path,evidence); assert code==200 and settled["runs"][-1]["status"]=="completed"
        assert call(base,path,evidence)[1]["revision"]==settled["revision"]
        assert call(base,path,dict(evidence,evidence="conflicting receipt"))[0]==409
        assert Remote.effects==effects+1
        usage=call(base,f"/api/usage?sessionId={blind['id']}")[1]
        assert usage["callCount"]==0 and usage["remoteUsageUnknownRuns"]==1

        for mode,kind in (("paused","resume"),("wait","decision"),("reconcile","reconcile"),("cancel","cancel")):
            current,_=submit(base,create(base),mode); run_id=current["runs"][-1]["id"]
            extra=dict(decisionId=current["runs"][-1]["remote"]["approvalId"],approved=True) if kind=="decision" else dict(outcome="completed",evidence="Receipt verified") if kind=="reconcile" else {}
            resumed,path,body=command(base,current,kind,**extra); count=Remote.commands
            assert call(base,path,body)[0]==200 and Remote.commands==count
            assert call(base,path,dict(body,operation=dict(body["operation"],kind="invalid")))[0]==409
            if kind=="decision": resumed,_,_=command(base,resumed,"resume")
            assert resumed["runs"][-1]["id"]==run_id and resumed["runs"][-1]["status"] in ("completed","cancelled")
        limited,_=submit(base,create(base,"limited"),"paused")
        local_run=limited["runs"][-1]
        assert call(base,f"/api/sessions/{limited['id']}/remote/runs/{local_run['id']}/commands",dict(operation=dict(id=str(uuid.uuid4()),kind="resume",revision=1),revision=limited["revision"]))[0]==409
        print(f"Remote HTTP ({'SQLite' if sqlite else 'JSON'}): zero-model session, lost response/kill/restart/query-only, temporary 404, capabilities, evidence, approval/pause/resume/cancel, credentials, ledger and effect deduplication passed",flush=True)
    finally:
        if process is not None: smoke.stop(process,log)


def main():
    parser=argparse.ArgumentParser(); parser.add_argument("--server",type=Path,required=True); parser.add_argument("--hold",action="store_true")
    args=parser.parse_args(); smoke.SERVER=args.server.resolve(); os.environ["MINGO_REMOTE_FIXTURE_TOKEN"]="PRIVATE-REMOTE-CREDENTIAL"
    with ThreadingHTTPServer(("127.0.0.1",0),Remote) as remote:
        worker=threading.Thread(target=remote.serve_forever,daemon=True); worker.start()
        try:
            endpoint=f"http://127.0.0.1:{remote.server_port}/prefix"
            if args.hold:
                root=smoke.ROOT/".artifacts-agent"/"stage9"/("web-"+uuid.uuid4().hex); root.mkdir(parents=True)
                (root/"appsettings.json").write_text(json.dumps(config(endpoint)))
                process,log,base=smoke.launch(root,"http://127.0.0.1:9/unused",False,provider_settings=[])
                try:
                    shutil.copytree(smoke.ROOT/"src/Application/Web/dist",root/"wwwroot",dirs_exist_ok=True)
                    sessions={}
                    for prompt in ("unknown","wait","paused","reconcile","slow"):
                        sessions[prompt]=submit(base,create(base),prompt)[0]["id"]
                    sessions["blind"]=submit(base,create(base,"blind"),"unknown")[0]["id"]
                    sessions["limited"]=submit(base,create(base,"limited"),"paused")[0]["id"]
                    print(json.dumps(dict(base=base,root=str(root),sessions=sessions)),flush=True)
                    while True: time.sleep(1)
                finally: smoke.stop(process,log)
            else:
                with tempfile.TemporaryDirectory(prefix="mingo-remote-http-") as folder:
                    for sqlite in (False,True): verify(Path(folder)/("sqlite" if sqlite else "json"),endpoint,sqlite)
        finally: remote.shutdown(); worker.join(timeout=3)

if __name__=="__main__": main()
