"""Actual local/remote task workflow API and optional production Web fixture."""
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
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import call, events
from remote_agents_smoke import Remote, config as remote_config


class TaskRemote(Remote):
    def reply(self, status, data):
        data=copy.deepcopy(data)
        if status==200 and data.get("state")=="completed":
            run=data["runId"]
            proof=dict(id="receipt-"+run,kind="artifact",runId=run,reference="https://fixture.invalid/receipt/"+run,description="Remote fixture verified delivery receipt")
            record=Remote.runs.get(run,{})
            mode=record.get("prompt","")
            state={"remote-wait":"waiting_for_user","remote-external":"waiting_external","remote-blocked":"blocked"}.get(mode,"completed")
            data["evidence"]=[proof]
            data["taskResult"]=dict(state=state,summary="Remote task result",evidence=[proof] if state=="completed" else [])
        super().reply(status,data)


class Model(BaseHTTPRequestHandler):
    requests=[]
    read_json=Remote.read_json
    def log_message(self,*_): pass
    def do_POST(self):
        body=self.read_json(); Model.requests.append(body)
        messages=body["messages"]; user_index=max(i for i,item in enumerate(messages) if item["role"]=="user")
        prompt=messages[user_index]["content"]
        if isinstance(prompt,list): prompt="".join(item.get("text","") for item in prompt)
        has_result=any(item["role"]=="tool" for item in messages[user_index+1:])
        followup="User/external follow-up:" in prompt
        mode=next((part for part in ("local-wait","local-external","local-blocked","local-text","local-claim","local-route") if part in prompt),"local-clock")
        if mode=="local-route": delta=dict(content=prompt.split("local-route ",1)[1].strip()); reason="stop"
        elif not followup and mode in ("local-wait","local-external","local-blocked","local-text","local-claim"):
            state={"local-wait":"waiting_for_user","local-external":"waiting_external","local-blocked":"blocked"}.get(mode,"completed")
            text="已完成" if mode=="local-text" else json.dumps(dict(task=dict(state=state,summary="Need user/external delivery evidence",evidence=[])))
            delta=dict(content=text); reason="stop"
        elif not has_result and "local-question" in prompt:
            args=json.dumps(dict(questions=[dict(id="note",type="text",prompt="Which source?")]))
            delta=dict(tool_calls=[dict(index=0,id="ask",type="function",function=dict(name="request_user_input",arguments=args)),
                                   dict(index=1,id="clock",type="function",function=dict(name="utc_time",arguments="{}"))])
            reason="tool_calls"
        elif not has_result:
            delta=dict(tool_calls=[dict(index=0,id="clock-"+uuid.uuid4().hex,type="function",function=dict(name="utc_time",arguments="{}"))]); reason="tool_calls"
        else:
            delta=dict(content=json.dumps(dict(task=dict(state="completed",summary="Clock execution verified for this fixture task",evidence=["tools"])))); reason="stop"
        frame=dict(id="workflow-model",model="model",choices=[dict(delta=delta,finish_reason=reason)],usage=dict(prompt_tokens=10,completion_tokens=5))
        raw=("data: "+json.dumps(frame)+"\n\ndata: [DONE]\n\n").encode()
        self.send_response(200); self.send_header("Content-Type","text/event-stream"); self.send_header("Content-Length",str(len(raw))); self.end_headers()
        try: self.wfile.write(raw)
        except ConnectionError: pass


def setup(root, endpoint):
    document=remote_config(endpoint)
    for backend in document["Agent"]["RemoteAgents"]: backend["taskResults"]=True
    profiles=dict(schemaVersion=1,defaultHarness="general",profiles=[dict(id="approval",name="Task approval",instructions="Approve UTC tool",defaultModel="smoke/model",
        models=[dict(id="smoke/model",version="1")],tools=[dict(id="utc_time",version="1")],maxToolRounds=3,
        components=[dict(id="approval",version="1",parameters=dict(tools=["utc_time"]))])])
    (root/"profiles.json").write_text(json.dumps(profiles))
    document["Agent"]["HarnessProfilesPath"]=str(root/"profiles.json")
    (root/"appsettings.json").write_text(json.dumps(document))


def local(base,title="Local task",harness="general"):
    code,session=call(base,"/api/sessions",dict(modelId="smoke/model",harnessId=harness,title=title)); assert code==201,(code,session)
    return session["id"]


def remote(base,title="Remote task"):
    code,session=call(base,"/api/sessions",dict(backendId="remote",title=title)); assert code==201,(code,session)
    return session["id"]


def step(key,actor,prompt,**options): return dict(id=key,agentId=actor,prompt=prompt,**options)
def task(base,steps,goal="Verify workflow delivery",budget=16,provider="manual"):
    code,value=call(base,"/api/settings/workflows/tasks",dict(goal=goal,steps=steps,maxCalls=budget,planProvider=provider)); assert code==200,(code,value)
    return value
def advance(base,value):
    code,current=call(base,f"/api/settings/workflows/{value['id']}/advance",{}); assert code==200,(code,current)
    return current
def until(base,value,predicate):
    for _ in range(100):
        value=advance(base,value)
        if predicate(value): return value
        time.sleep(.04)
    raise AssertionError(value)
def action(base,value,kind,index=0,**fields):
    saved=value["steps"][index]
    body=dict(id=str(uuid.uuid4()),revision=value["revision"],kind=kind,stepId=saved["stepId"],invocationRevision=(saved.get("invocation") or {}).get("revision"),**fields)
    path=f"/api/settings/workflows/{value['id']}/actions"
    code,current=call(base,path,body); assert code==200,(code,current)
    return current,path,body


def verify(root,upstream,endpoint,sqlite,hold=False):
    root.mkdir(parents=True,exist_ok=True); setup(root,endpoint)
    process=log=None
    def start(): return smoke.launch(root,upstream,sqlite)
    try:
        process,log,base=start()
        if hold: shutil.copytree(smoke.ROOT/"src/Application/Web/dist",root/"wwwroot",dirs_exist_ok=True)
        first=local(base,"本地执行参与者"); other=remote(base,"远端执行参与者"); supervisor=local(base,"主管参与者")
        listing=call(base,"/api/settings/workflows/agents")[1]
        assert {item["kind"] for item in listing}=={"local","remote"},listing
        assert "PRIVATE-" not in json.dumps(listing)
        bad=dict(goal="bad",steps=[step("a",first,"local-clock",dependsOn=["b"]),step("b",other,"work",dependsOn=["a"])],maxCalls=10)
        assert call(base,"/api/settings/workflows/tasks",bad)[0]==400
        assert call(base,"/api/settings/workflows/tasks",dict(bad,steps=[step("a",str(uuid.uuid4()),"work")]))[0]==400
        assert call(base,"/api/settings/workflows/tasks",dict(bad,steps=[step("a",first,"work"),step("b",other,"work")],maxCalls=1))[0]==400

        # Complete the local prefix, lose the remote response, kill the consumer process and recover by query only.
        mixed=task(base,[step("local",first,"local-clock"),step("remote",other,"lost",dependsOn=["local"])])
        mixed=until(base,mixed,lambda value: value["steps"][1]["state"]=="pending_confirmation")
        original=copy.deepcopy(mixed); before=len(Model.requests); effects=Remote.effects; submits=Remote.submissions
        process.kill(); process.wait(timeout=5); log.close(); process=None
        process,log,base=start()
        mixed=until(base,mixed,lambda value:value["result"]["state"]=="completed")
        assert len(Model.requests)==before and Remote.effects==effects and Remote.submissions==submits
        assert mixed["steps"][0]["request"]==original["steps"][0]["request"] and mixed["steps"][1]["request"]==original["steps"][1]["request"]
        assert {proof["kind"] for proof in mixed["result"]["evidence"]}=={"tool","artifact"}
        assert mixed["callsUsed"]==2
        for _ in range(2): mixed=advance(base,mixed)
        assert Remote.effects==effects and len(Model.requests)==before

        fixtures=dict(mixed=mixed["id"])
        if not hold:
            for mode,kind in (("cancel","cancel"),("reconcile","reconcile")):
                prefix=local(base,"Mixed prefix "+mode); remote_actor=remote(base,"Mixed remote "+mode); suffix=local(base,"Mixed suffix "+mode)
                sequence=task(base,[step("prefix",prefix,"local-clock"),step("remote",remote_actor,mode,dependsOn=["prefix"]),step("suffix",suffix,"local-clock",dependsOn=["remote"])])
                sequence=until(base,sequence,lambda value:value["steps"][1]["invocation"] is not None)
                original_prefix=sequence["steps"][0]["request"]; model_count=len(Model.requests); effect=Remote.effects
                extra=dict(outcome="completed",evidence="Mixed-flow external effect receipt verified") if kind=="reconcile" else {}
                sequence,_,_=action(base,sequence,kind,index=1,**extra)
                if kind=="cancel":
                    assert sequence["result"]["state"]=="cancelled" and sequence["steps"][2]["request"] is None
                    assert len(Model.requests)==model_count
                else:
                    sequence=until(base,sequence,lambda value:value["result"]["state"]=="completed")
                    assert len(Model.requests)==model_count+2 and Remote.effects==effect
                assert sequence["steps"][0]["request"]==original_prefix
        for mode,expected in (("local-text","blocked"),("local-claim","blocked"),("local-wait","waiting_for_user"),("local-external","waiting_external"),("local-blocked","blocked")):
            actor=local(base,mode); waiting=task(base,[step("work",actor,mode)])
            waiting=until(base,waiting,lambda value:value["steps"][0]["invocation"] and value["steps"][0]["invocation"]["state"]=="completed")
            assert waiting["result"]["state"]==expected,(mode,waiting)
            fixtures[mode]=waiting["id"]
            if hold: continue
            count=len(Model.requests); unchanged=advance(base,waiting); assert len(Model.requests)==count
            supplied,path,body=action(base,unchanged,"input",input="Verified external detail supplied")
            duplicate=call(base,path,body); assert duplicate[0]==200 and duplicate[1]["revision"]==supplied["revision"]
            assert call(base,path,dict(body,input="conflict"))[0]==409
            supplied=until(base,supplied,lambda value:value["result"]["state"]=="completed")
            assert len(supplied["steps"][0]["attempts"])==1 and supplied["callsUsed"]==2

        routed=task(base,[step("supervisor",supervisor,"local-route "+other,resultPolicy="response"),
            dict(id="worker",prompt="work",candidates=[first,other],router="supervisor",selectionFrom="supervisor")])
        routed=until(base,routed,lambda value:value["result"]["state"]=="completed")
        assert routed["steps"][1]["selection"]["agent"]["id"]==other and routed["callsUsed"]==2
        fixtures["supervisor"]=routed["id"]

        for mode,kind in (("paused","resume"),("wait","decision"),("reconcile","reconcile"),("cancel","cancel")):
            actor=remote(base,"远端恢复 "+mode); current=task(base,[step("work",actor,mode)])
            current=until(base,current,lambda value:value["steps"][0]["invocation"] is not None)
            fixtures[mode]=current["id"]
            if hold: continue
            old=current["steps"][0]["invocation"]["runId"]; effect=Remote.effects
            fields=dict(decisionId=current["steps"][0]["invocation"]["approval"]["id"],approved=True) if kind=="decision" else dict(outcome="completed",evidence="Checked receipt") if kind=="reconcile" else {}
            continued,path,body=action(base,current,kind,**fields)
            count=Remote.commands
            assert call(base,path,body)[0]==200 and Remote.commands==count
            if kind=="decision": continued,_,_=action(base,continued,"resume")
            if kind=="cancel": assert continued["result"]["state"]=="cancelled"
            else:
                continued=until(base,continued,lambda value:value["result"]["state"]=="completed")
                assert continued["steps"][0]["invocation"]["runId"]==old
                if kind=="reconcile": assert Remote.effects==effect

        participant=local(base,"本地提问")
        asking=task(base,[step("question",participant,"local-question")])
        asking=until(base,asking,lambda value:value["steps"][0]["state"]=="waiting_for_human")
        invocation=asking["steps"][0]["invocation"]
        assert invocation["interactionKind"]=="question" and not invocation.get("approval")
        run=call(base,f"/api/sessions/{participant}")[1]["runs"][-1]
        assert run["tools"][1]["status"]=="pending"
        item=run["interactions"][0]
        path=f"/api/sessions/{participant}/runs/{run['id']}/interactions/{item['id']}/responses"
        code,receipt=call(base,path,dict(kind="answer",expectedInteractionRevision=item["revision"],
            submissionId=str(uuid.uuid4()),answers=[dict(questionId="note",text="UTC")]))
        assert code==202 and events(base,participant,receipt["executionId"])[-1]["type"]=="done"
        finished=until(base,asking,lambda value:value["result"]["state"]=="completed")
        assert finished["steps"][0]["invocation"]["runId"]==run["id"]
        assert finished["steps"][0]["request"]==asking["steps"][0]["request"]

        # Local approval is owned by the participant session. Its result propagates back through the frozen Invocation.
        approval=local(base,"本地审批",harness="approval")
        approved=task(base,[step("work",approval,"local-clock")]); approved=until(base,approved,lambda value:value["steps"][0]["state"]=="waiting_for_human")
        fixtures["local-approval"]=approved["id"]
        if not hold:
            session=call(base,f"/api/sessions/{approval}")[1]; run=session["runs"][-1]; execution=str(uuid.uuid4())
            code,_=call(base,f"/api/sessions/{approval}/runs/{run['id']}/decision",dict(id=run["approvalId"],revision=run["revision"],approved=True,executionId=execution)); assert code==202
            assert events(base,approval,execution)[-1]["type"]=="done"
            approved=until(base,approved,lambda value:value["result"]["state"]=="completed")
        if hold:
            print(json.dumps(dict(base=base,root=str(root),tasks=fixtures,agents=dict(local=first,remote=other))),flush=True)
            while True: time.sleep(1)
        print(f"Task HTTP ({'SQLite' if sqlite else 'JSON'}): local/remote mixed lost-response+kill recovery, evidence, waiting/follow-up, supervisor freeze, approvals, cancel, reconciliation and no repeated effect passed",flush=True)
    finally:
        if process is not None: smoke.stop(process,log)


def main():
    parser=argparse.ArgumentParser(); parser.add_argument("--server",type=Path,required=True); parser.add_argument("--previous-server",type=Path); parser.add_argument("--port",type=int); parser.add_argument("--hold",action="store_true")
    args=parser.parse_args(); smoke.SERVER=args.server.resolve(); os.environ["MINGO_REMOTE_FIXTURE_TOKEN"]="PRIVATE-REMOTE-CREDENTIAL"
    if args.port: smoke.free_port=lambda:args.port
    with ThreadingHTTPServer(("127.0.0.1",0),Model) as model, ThreadingHTTPServer(("127.0.0.1",0),TaskRemote) as remote_server:
        workers=[threading.Thread(target=server.serve_forever,daemon=True) for server in (model,remote_server)]
        for worker in workers: worker.start()
        try:
            upstream=f"http://127.0.0.1:{model.server_port}/chat/completions"; endpoint=f"http://127.0.0.1:{remote_server.server_port}/prefix"
            if args.hold:
                root=smoke.ROOT/".artifacts-agent"/"stage10"/("web-"+uuid.uuid4().hex); verify(root,upstream,endpoint,False,True)
            else:
                with tempfile.TemporaryDirectory(prefix="mingo-task-http-") as folder:
                    if args.previous_server: verify_upgrade(Path(folder)/"upgrade",upstream,endpoint,args.previous_server.resolve(),args.server.resolve())
                    for sqlite in (False,True): verify(Path(folder)/("sqlite" if sqlite else "json"),upstream,endpoint,sqlite)
        finally:
            model.shutdown(); remote_server.shutdown()
            for worker in workers: worker.join(timeout=3)

def verify_upgrade(root,upstream,endpoint,previous,current):
    root.mkdir(parents=True); setup(root,endpoint)
    document=json.loads((root/"appsettings.json").read_text())
    for backend in document["Agent"]["RemoteAgents"]: backend.pop("taskResults",None)
    (root/"appsettings.json").write_text(json.dumps(document))
    process=log=None
    try:
        smoke.SERVER=previous; process,log,base=smoke.launch(root,upstream,False)
        actor=remote(base,"Phase 9 persisted binding")
        session=call(base,f"/api/sessions/{actor}")[1]
        code,paused=call(base,f"/api/sessions/{actor}/remote/turns",dict(operationId=str(uuid.uuid4()),prompt="paused",revision=session["revision"])); assert code==200
        original_run=paused["runs"][-1]
        approval=local(base,"Phase 9 persisted local approval",harness="approval")
        execution=str(uuid.uuid4())
        assert call(base,f"/api/sessions/{approval}/turns",dict(text="local-clock",executionId=execution))[0]==202
        assert events(base,approval,execution)[-1]["type"]=="approval_required"
        smoke.stop(process,log); process=None
        smoke.SERVER=current; process,log,base=smoke.launch(root,upstream,False)
        code,restored=call(base,f"/api/sessions/{actor}/remote/runs/{original_run['id']}/refresh",{})
        assert code==200 and restored["remote"]["identity"]==paused["remote"]["identity"],(code,restored)
        saved=call(base,f"/api/sessions/{approval}")[1]; run=saved["runs"][-1]; decision=str(uuid.uuid4())
        assert call(base,f"/api/sessions/{approval}/runs/{run['id']}/decision",dict(id=run["approvalId"],revision=run["revision"],approved=True,executionId=decision))[0]==202
        assert events(base,approval,decision)[-1]["type"]=="done"
        print("Phase 9 -> 10: exact remote binding query recovery and original local Profile approval continuation passed",flush=True)
    finally:
        smoke.SERVER=current
        if process is not None: smoke.stop(process,log)


if __name__=="__main__": main()
