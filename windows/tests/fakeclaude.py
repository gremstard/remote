#!/usr/bin/env python3
# Stand-in for `claude -p --input-format stream-json ...` used to test the Mac bridge.
import sys, json, uuid, time, os
HERE = os.environ.get("CPR_FAKE_LOGDIR") or os.path.dirname(os.path.abspath(__file__))
args = sys.argv[1:]
open(os.path.join(HERE, "args.log"),"a").write(json.dumps(args)+"\n")
leak = [k for k in os.environ if k.startswith("CLAUDE")]
if leak: open(os.path.join(HERE, "envleak.log"), "a").write(" ".join(leak) + "\n")
if args == ["--version"]: print("9.9.9 (Fake Claude)"); sys.exit(0)
if args[:2] == ["auth", "status"]: print(json.dumps({"loggedIn": os.environ.get("CPR_FAKE_LOGGEDIN", "1") == "1", "authMethod": "fake"})); sys.exit(0)
sid = None
for flag in ("--session-id","--resume"):
    if flag in args: sid = args[args.index(flag)+1]
if "--fork-session" in args: sid = str(uuid.uuid4())
model = args[args.index("--model")+1] if "--model" in args else "claude-opus-5-5"
def out(o): sys.stdout.write(json.dumps(o)+"\n"); sys.stdout.flush()
cost = 0.0; inited = False; rid = 0
def wait_response(want):
    for line in sys.stdin:
        o = json.loads(line)
        if o.get("type") == "control_response" and o["response"]["request_id"] == want: return o["response"]
        if o.get("type") == "control_request" and o["request"]["subtype"] == "interrupt":
            out({"type":"control_response","response":{"subtype":"success","request_id":o["request_id"],"response":{}}})
            return None
    return None
def stream_text(t):
    mid = "msg_" + uuid.uuid4().hex[:8]
    out({"type":"stream_event","event":{"type":"message_start","message":{"id":mid,"usage":{"input_tokens":1200,"cache_read_input_tokens":3000}}},"parent_tool_use_id":None})
    out({"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}},"parent_tool_use_id":None})
    for w in t.split(" "):
        out({"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":w+" "}},"parent_tool_use_id":None})
        time.sleep(0.01)
    out({"type":"assistant","message":{"id":mid,"content":[{"type":"text","text":t}]},"parent_tool_use_id":None})
def result():
    global cost; cost += 0.0123
    out({"type":"result","subtype":"success","is_error":False,"total_cost_usd":cost,"result":"","session_id":sid})
for line in sys.stdin:
    o = json.loads(line)
    t = o.get("type")
    if t == "control_request":
        sub = o["request"]["subtype"]
        out({"type":"control_response","response":{"subtype":"success","request_id":o["request_id"],"response":{"commands":[]}}})
        if sub == "set_model": model = o["request"]["model"]
        continue
    if t != "user": continue
    text = o["message"]["content"]
    if not inited:
        out({"type":"system","subtype":"init","session_id":sid,"model":model,"permissionMode":"default","cwd":"/tmp"}); inited = True
    if "edit" in text:
        stream_text("I'll create the file — “notes.txt”.")
        tu = "toolu_" + uuid.uuid4().hex[:6]
        inp = {"file_path": "/tmp/x/notes.txt", "content": "line1\nline2\n"}
        out({"type":"assistant","message":{"id":"m2","content":[{"type":"tool_use","id":tu,"name":"Write","input":inp}]},"parent_tool_use_id":None})
        rid += 1; r = "req%d" % rid
        out({"type":"control_request","request_id":r,"request":{"subtype":"can_use_tool","tool_name":"Write","input":inp,"tool_use_id":tu,"permission_suggestions":[{"type":"addRules","rules":[{"toolName":"Write"}],"behavior":"allow","destination":"session"}]}})
        resp = wait_response(r)
        open(os.path.join(HERE, "resp.log"),"a").write(json.dumps(resp)+"\n")
        if resp is None: out({"type":"result","subtype":"error_during_execution","is_error":True,"result":"Interrupted","total_cost_usd":cost}); continue
        ok = resp["response"]["behavior"] == "allow"
        out({"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":tu,"content":"File created" if ok else "denied","is_error": not ok}]},"parent_tool_use_id":None})
        stream_text("Done." if ok else "OK, I won't.")
        result()
    elif "ask" in text:
        inp = {"questions":[{"question":"Which color?","header":"Color","multiSelect":False,"options":[{"label":"Red","description":"warm"},{"label":"Blue","description":"cool"}]}]}
        rid += 1; r = "req%d" % rid
        out({"type":"control_request","request_id":r,"request":{"subtype":"can_use_tool","tool_name":"AskUserQuestion","input":inp,"tool_use_id":"tq"}})
        resp = wait_response(r)
        open(os.path.join(HERE, "resp.log"),"a").write(json.dumps(resp)+"\n")
        stream_text("You picked " + json.dumps(resp["response"]["updatedInput"].get("answers")))
        result()
    elif "long" in text:
        stream_text(" ".join("word%d" % i for i in range(1500)))
        result()
    elif "fail" in text:
        out({"type":"assistant","message":{"id":"syn","model":"<synthetic>","content":[{"type":"text","text":"Failed to authenticate: OAuth session expired"}]},"parent_tool_use_id":None})
        out({"type":"result","subtype":"success","is_error":True,"result":"Failed to authenticate","total_cost_usd":0})
    else:
        stream_text("Hello from fake Claude. You said: " + text)
        result()
