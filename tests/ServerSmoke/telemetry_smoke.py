"""Local OTLP HTTP/protobuf receiver + independent SDK probe + real Server acceptance. No external backend."""
import argparse
import json
import os
from pathlib import Path
import queue
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.dont_write_bytecode = True
import smoke
from profiles_smoke import call, events


def varint(data, offset):
    value = shift = 0
    while True:
        byte = data[offset]; offset += 1; value |= (byte & 127) << shift
        if byte < 128: return value, offset
        shift += 7


def fields(data):
    result = {}; offset = 0
    while offset < len(data):
        tag, offset = varint(data, offset); number, wire = tag >> 3, tag & 7
        if wire == 0: value, offset = varint(data, offset)
        elif wire in (1, 5):
            size = 8 if wire == 1 else 4; value = data[offset:offset+size]; offset += size
        elif wire == 2:
            size, offset = varint(data, offset); value = data[offset:offset+size]; offset += size
        else: raise AssertionError(f"Unsupported protobuf wire type {wire}")
        result.setdefault(number, []).append(value)
    return result


def first(message, key, default=None): return message.get(key, [default])[0]
def text(message, key, default=""): return first(message, key, default.encode()).decode()
def any_value(raw):
    value = fields(raw)
    if 1 in value: return text(value, 1)
    if 2 in value: return bool(first(value, 2))
    if 3 in value: return first(value, 3)
    if 4 in value: return struct.unpack("<d", first(value, 4))[0]
    return None
def attributes(raws):
    return {text(item := fields(raw), 1): any_value(first(item, 2, b"")) for raw in raws}


def decode(path, payload):
    rows = []
    for resource in fields(payload).get(1, []):
        for scope in fields(resource).get(2, []):
            for raw in fields(scope).get(2, []):
                item = fields(raw)
                if path.endswith("traces"):
                    rows.append(dict(name=text(item,5),trace=first(item,1,b"").hex(),span=first(item,2,b"").hex(),parent=first(item,4,b"").hex(),attrs=attributes(item.get(9,[]))))
                elif path.endswith("logs"):
                    rows.append(dict(body=any_value(first(item,5,b"")),attrs=attributes(item.get(6,[])),trace=first(item,9,b"").hex(),span=first(item,10,b"").hex()))
                else:
                    kind = next((key for key in (5,7,9,10) if key in item), None)
                    if kind is None: continue
                    for point in fields(first(item,kind)).get(1,[]):
                        data=fields(point)
                        value = first(data,6,None) if kind in (5,7) else first(data,5,None)
                        if kind in (5,7):
                            value = struct.unpack("<q",value)[0] if isinstance(value,bytes) else struct.unpack("<d",first(data,4,b"\x00"*8))[0]
                        else: value = struct.unpack("<d",value or b"\x00"*8)[0]
                        if kind in (5,7) and 4 in data: value=struct.unpack("<d",first(data,4))[0]
                        rows.append(dict(name=text(item,1),attrs=attributes(data.get(7 if kind in (5,7) else 9,[])),value=value))
    return rows


class Receiver(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    def __init__(self, port=0):
        self.packets=[]; self.delay=0; self.status=200; self.lock=threading.Lock()
        super().__init__(("127.0.0.1",port), ReceiverHandler)
        self.worker=threading.Thread(target=self.serve_forever,daemon=True); self.worker.start()
    @property
    def endpoint(self): return f"http://127.0.0.1:{self.server_port}"
    def rows(self, signal):
        with self.lock: packets=list(self.packets)
        return [row for path,body in packets if path.endswith(signal) for row in decode(path,body)]
    def close(self): self.shutdown(); self.server_close(); self.worker.join(timeout=3)


class ReceiverHandler(BaseHTTPRequestHandler):
    def log_message(self,*_): pass
    def handle(self):
        try: super().handle()
        except ConnectionError: pass  # Timeout/disconnect probes intentionally reset keep-alive sockets.
    def do_POST(self):
        assert self.path in ("/v1/traces","/v1/metrics","/v1/logs"),self.path
        assert self.headers.get("Content-Type","").startswith("application/x-protobuf")
        data=self.rfile.read(int(self.headers.get("Content-Length",0)))
        with self.server.lock: self.server.packets.append((self.path,data))
        time.sleep(self.server.delay)
        try:
            self.send_response(self.server.status); self.send_header("Content-Type","application/x-protobuf"); self.send_header("Content-Length","0"); self.end_headers()
        except ConnectionError: pass


class Probe:
    def __init__(self, dll, endpoint, mode="sampled"):
        env=os.environ.copy()
        # Poison the generic resource environment: the dedicated resource must not inherit it.
        env["OTEL_RESOURCE_ATTRIBUTES"]="private=PRIVATE-RESOURCE-ENV"
        self.process=subprocess.Popen(["dotnet",str(dll),"telemetry-probe",endpoint,mode],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,env=env,creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
        self.lines=queue.Queue()
        def reader():
            for line in self.process.stdout:
                if line.strip(): self.lines.put(line)
        self.worker=threading.Thread(target=reader,daemon=True); self.worker.start()
        assert self.read().get("ready")
    def read(self):
        try: return json.loads(self.lines.get(timeout=20))
        except queue.Empty:
            if self.process.poll() is not None: raise AssertionError(self.process.stderr.read())
            raise AssertionError("Telemetry probe did not respond within its bound")
    def command(self, command):
        self.process.stdin.write(command+"\n"); self.process.stdin.flush(); return self.read()
    def close(self):
        if self.process.poll() is None:
            result=self.command("stop"); assert result["elapsedMs"] < 2600,result
            self.process.wait(timeout=4); assert self.process.returncode==0,self.process.stderr.read()
            return result


def assert_private(receiver):
    assert all(b"PRIVATE-" not in body for _,body in receiver.packets), "Private content escaped into OTLP payload"
    for row in receiver.rows("metrics"):
        assert set(row["attrs"]) <= {"operation","purpose","mingo.status","gen_ai.token.type","otel.metric.overflow"},row


def verify_probe(dll):
    reference=None
    for mode in ("sampled","unsampled","disabled"):
        receiver=Receiver(); probe=None
        try:
            probe=Probe(dll,receiver.endpoint,mode)
            normal=probe.command("flow"); assert normal["callCount"]==2 and normal["effects"]==1,normal
            assert set(normal["active"].values())=={0},normal
            facts=[(call["purpose"],call["status"],call["usage"]) for call in normal["calls"]]
            if reference is None: reference=facts
            else: assert facts==reference,"Sampling changed ledger usage"
            if mode=="sampled":
                outcomes={}
                for command in ("unknown","failure","cancel","summary","stages","ledger-fault"):
                    result=probe.command(command)
                    # Drain the bounded 16-span queue between independent correctness cases.
                    # Queue saturation is exercised separately in verify_faults.
                    assert probe.command("flush")["flushed"]
                    outcomes[command]=result
                    assert result["active"] and all(value==0 for value in result["active"].values()),result
                    if command=="summary": assert any(call["purpose"]=="compaction" and call["contextOperationId"] for call in result["calls"]),result
                    if command in ("failure","cancel"): assert result["errorType"] and result["calls"][0]["usage"]["output"] is None,result
                assert probe.command("poison")["poisoned"]
            probe.command("flush"); probe.close(); probe=None
            if mode=="disabled": assert not receiver.packets,"Disabled export sent traffic"
            else:
                assert receiver.rows("metrics") and receiver.rows("logs")
                if mode=="unsampled": assert not receiver.rows("traces"),"Zero sampling exported traces"
                else:
                    spans=receiver.rows("traces")
                    run=next(row for row in spans if row["name"]=="invoke_agent" and row["attrs"].get("gen_ai.conversation.id")==normal["sessionId"])
                    children=[row for row in spans if row["parent"]==run["span"] and row["trace"]==run["trace"]]
                    assert sorted(row["name"] for row in children)==["chat","chat","execute_tool"],children
                    call_ids={call["id"] for call in normal["calls"]}
                    assert {row["attrs"].get("mingo.model_call.id") for row in children if row["name"]=="chat"}==call_ids
                    assert all(row["attrs"].get("mingo.run.id") in normal["runIds"] for row in children)
                    tool=next(row for row in children if row["name"]=="execute_tool")
                    assert tool["attrs"]["mingo.model_call.id"] in call_ids and len(tool["attrs"]["mingo.tool.operation.id"])==64
                    logs=receiver.rows("logs")
                    assert any(row["attrs"].get("run_id") in normal["runIds"] and row["trace"]==run["trace"] for row in logs)
                    for command in ("failure","cancel","summary","stages"):
                        result=outcomes[command]
                        related=[row for row in spans if row["attrs"].get("gen_ai.conversation.id")==result["sessionId"]]
                        model_spans=[row for row in related if row["name"]=="chat"]
                        assert {row["span"] for row in model_spans}=={call["spanId"] for call in result["calls"]},(command,related,result)
                        for call in result["calls"]:
                            span=next(row for row in model_spans if row["attrs"].get("mingo.model_call.id")==call["id"])
                            assert span["attrs"]["mingo.status"]==call["status"]
                            if call["purpose"]=="compaction":
                                assert span["attrs"]["mingo.context_operation.id"]==call["contextOperationId"]
                                assert any(parent["name"]=="compress_context" and parent["span"]==span["parent"] for parent in related)
                        if command=="stages": assert {row["attrs"]["mingo.stage.index"] for row in model_spans}=={0,1}
                    metrics=receiver.rows("metrics")
                    assert any(row["name"]=="mingo.model.usage.unknown" and row["value"]>0 for row in metrics),metrics
                    assert any(row["name"]=="mingo.model.ledger.errors" and row["value"]>0 for row in metrics),metrics
                    latest={}
                    for row in metrics:
                        if row["name"]=="mingo.operations.active": latest[row["attrs"]["operation"]]=row["value"]
                    assert latest and all(value==0 for value in latest.values()),latest
                assert_private(receiver)
            print(f"OTLP {mode}: independent ledger facts, low-cardinality metrics and private-content isolation passed",flush=True)
        finally:
            if probe is not None:
                try: probe.close()
                finally:
                    if probe.process.poll() is None: probe.process.kill()
            receiver.close()


def verify_faults(dll):
    receiver=Receiver(); probe=None
    try:
        probe=Probe(dll,receiver.endpoint,"fault")
        receiver.delay=1; receiver.status=503
        burst=probe.command("burst 10000")
        assert burst["elapsedMs"]<5000 and burst["traceQueue"]["capacity"]==16 and burst["traceQueue"]["batchSize"]==8,burst
        expected_effects=1
        normal=probe.command("flow"); assert normal["callCount"]==2 and normal["effects"]==expected_effects,normal
        time.sleep(.5)
        receiver.delay=0; receiver.status=200
        probe.command("flush")
        assert max((len(decode(path,body)) for path,body in receiver.packets if path.endswith(("traces","logs"))),default=0)<=8
        assert len(receiver.rows("traces"))<10000 and len(receiver.rows("logs"))<10000,"Saturated queue did not drop telemetry"
        port=receiver.server_port; receiver.close()
        expected_effects+=1
        disconnected=probe.command("flow"); assert disconnected["callCount"]==2 and disconnected["effects"]==expected_effects,disconnected
        # Attempt to drain the old connection's pending batch while the collector is unavailable.
        probe.command("flush")
        receiver=Receiver(port)
        deadline=time.monotonic()+8
        while True:
            expected_effects+=1
            restarted=probe.command("flow"); assert restarted["callCount"]==2 and restarted["effects"]==expected_effects,restarted
            probe.command("flush")
            if any(row["attrs"].get("gen_ai.conversation.id")==restarted["sessionId"] for row in receiver.rows("traces")): break
            remaining=deadline-time.monotonic()
            if remaining<=0:
                raise AssertionError(f"Restarted collector did not observe any post-restart flow trace within 8 seconds; last session {restarted['sessionId']}")
            time.sleep(min(.2,remaining))
        receiver.delay=3
        probe.command("burst 32")
        stopped=probe.close(); probe=None; assert stopped["elapsedMs"]<2600
        print("OTLP faults: bounded 16-item queues/8-item batches under 10000 operations, slow/503/disconnected/restarted collector, business continuity and bounded close passed",flush=True)
    finally:
        if probe is not None:
            try: probe.close()
            finally:
                if probe.process.poll() is None: probe.process.kill()
        receiver.close()
    receiver=Receiver(); probe=Probe(dll,receiver.endpoint,"shutdown")
    try:
        run=probe.command("flow")
        probe.close(); probe=None
        assert any(row["attrs"].get("gen_ai.conversation.id")==run["sessionId"] for row in receiver.rows("traces")),"Shutdown did not flush pending trace batch"
        assert receiver.rows("metrics") and receiver.rows("logs"),"Shutdown did not flush all three signals"
        print("OTLP graceful close: pending traces/metrics/logs flushed before the 60-second schedule passed",flush=True)
    finally:
        if probe is not None: probe.close()
        receiver.close()


def verify_server(dll):
    receiver=Receiver(); process=log=None
    with smoke.ThreadingHTTPServer(("127.0.0.1",0),smoke.Model) as model:
        worker=threading.Thread(target=model.serve_forever,daemon=True); worker.start()
        try:
            with tempfile.TemporaryDirectory(prefix="mingo-otel-server-") as folder:
                root=Path(folder)
                (root/"appsettings.json").write_text(json.dumps(dict(Agent=dict(Telemetry=dict(enabled=True,endpoint=receiver.endpoint,intervalMs=100,exportTimeoutMs=300)))))
                smoke.SERVER=dll
                process,log,base=smoke.launch(root,f"http://127.0.0.1:{model.server_port}/chat/completions",False)
                sid=call(base,"/api/sessions",dict(modelId="smoke/model",harnessId="general"))[1]["id"]
                import uuid
                execution=str(uuid.uuid4())
                assert call(base,f"/api/sessions/{sid}/turns",dict(text="PRIVATE-PROMPT",executionId=execution))[0]==202
                assert events(base,sid,execution)[-1]["type"]=="done"
                for _ in range(100):
                    if receiver.rows("traces") and receiver.rows("metrics") and receiver.rows("logs"): break
                    time.sleep(.05)
                assert any(row["attrs"].get("gen_ai.conversation.id")==sid for row in receiver.rows("traces"))
                assert_private(receiver)
                print("OTLP production Server: opt-in configuration and actual HTTP/SSE run exported all three signals passed",flush=True)
                smoke.stop(process,log); process=log=None
        finally:
            if process is not None: smoke.stop(process,log)
            model.shutdown(); worker.join(timeout=3); receiver.close()


def main():
    parser=argparse.ArgumentParser(); parser.add_argument("--probe",type=Path,required=True); parser.add_argument("--server",type=Path,required=True)
    args=parser.parse_args()
    verify_probe(args.probe.resolve()); verify_faults(args.probe.resolve()); verify_server(args.server.resolve())

if __name__=="__main__": main()
