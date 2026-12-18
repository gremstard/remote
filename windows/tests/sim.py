import socket, hmac, hashlib, os, json, time, sys, subprocess
KEY = bytes(range(32)); DEV = "AABBCCDDEEFF"
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.bind(("127.0.0.1", 1234)); s.settimeout(0.6)
MAC = ("127.0.0.1", 1235)
def tx(t): s.sendto(("CPR1 " + t).encode(), MAC)
def rx(timeout=0.6):
    s.settimeout(timeout)
    try: d, a = s.recvfrom(2048); return d
    except socket.timeout: return None
# connect
tx("CONN " + DEV)
nonce = None
for _ in range(10):
    d = rx()
    if d and d.startswith(b"CPR1 CHAL"): nonce = d.decode().split(" ")[2]; break
assert nonce, "no CHAL"
tx("AUTH %s %s CL" % (DEV, hmac.new(KEY, ("AUTH" + nonce).encode(), hashlib.sha256).hexdigest()))
d = rx(); assert d and d.startswith(b"CPR1 SESS"), d
seq = 0; rid = 0
def cc(line, expect_ok=True, tries=4):
    global seq, rid
    rid += 1
    for _ in range(tries):
        seq += 1
        body = "CC %d %s" % (rid, line)
        mac = hmac.new(KEY, ("%s:%d:%s" % (nonce, seq, body)).encode(), hashlib.sha256).hexdigest()[:16]
        s.sendto(("CPR1 C %s %d %s\n%s" % (DEV, seq, mac, body)).encode(), MAC)
        t0 = time.time()
        while time.time() - t0 < 1.0:
            d = rx(0.3)
            if not d: continue
            t = d.decode("utf-8", "replace")
            if t.startswith("CPR1 CC %d\n" % rid):
                p = t.split("\n", 1)[1]
                if expect_ok and not p.startswith("ok"): print("  !!", line, "->", p[:200])
                return p
    raise SystemExit("no reply to " + line)
logs = {}
def poll(sid, wait_idle=True, timeout=10):
    off = logs.get(sid, (0, b""))[0]; buf = logs.get(sid, (0, ""))[1]
    t0 = time.time()
    while True:
        p = cc("POLL %s %d" % (sid, off))
        head, _, body = p.partition("\n")
        kv = dict(x.split("=", 1) for x in head.split(" ")[1:] if "=" in x and not x.startswith("t="))
        o = int(kv["o"]); assert o == off, (o, off)
        buf += body; off += len(body.encode())
        logs[sid] = (off, buf)
        if off < int(kv["len"]): continue
        if not wait_idle or kv["st"] in ("idle", "wait") or time.time() - t0 > timeout: return kv, buf
        time.sleep(0.15)
def show(buf): return buf.replace("\x01", "\n|").strip()
print("INFO", cc("INFO"))
r = cc("NEW chat sonnet default default"); sid = r.split()[1]; print("NEW", r)
cc("SEND %s hi there\\nsecond line" % sid)
kv, buf = poll(sid); print("chat:", kv["st"], "cost", kv["c"], "ctx", kv["ctx"], "\n", show(buf))
# code session with permission flow
os.makedirs("/tmp/cpr_proj", exist_ok=True)
r = cc("NEW code opus acceptEdits high /tmp/cpr_proj"); csid = r.split()[1]
cc("SEND %s please edit a file" % csid)
kv, buf = poll(csid); print("code:", kv["st"], "perm", kv["p"])
assert kv["st"] == "wait"
pg = cc("PGET %s" % csid); print("PGET:", pg)
rid_perm = pg.split()[1]
r1 = cc("PERM %s %s always" % (csid, rid_perm)); r2 = cc("PERM %s %s always" % (csid, rid_perm), expect_ok=False)
print("dup perm ->", r2)
kv, buf = poll(csid); print(kv["st"], "\n", show(buf))
# ask question
cc("SEND %s ask me" % csid); kv, buf = poll(csid); pg = cc("PGET %s" % csid); print("Q:", pg)
cc("PERM %s %s answer 1" % (csid, pg.split()[1])); kv, buf = poll(csid); print(show(buf)[-80:])
# model / mode / effort / list
print(cc("MODEL %s haiku" % csid), cc("PMODE %s plan" % csid), cc("PMODE %s bypassPermissions" % csid, expect_ok=False), cc("EFFORT %s low" % csid))
cc("NAME %s My test session" % csid)
print("LIST code:", cc("LIST code 0"))
print("LIST chat:", cc("LIST chat 0"))
print("FOLD:", cc("FOLD 0")[:300])
print("DIR:", cc("DIR 0 ~")[:200])
# long reply: many polls
cc("SEND %s long please" % sid); kv, buf = poll(sid, timeout=20); print("long len", kv["len"], len(logs[sid][1]))
# interrupt while waiting
cc("SEND %s edit again" % csid); kv, _ = poll(csid); print("before stop", kv["st"]); cc("STOP %s" % csid); time.sleep(0.5); kv, buf = poll(csid); print("after stop", kv["st"], show(buf)[-120:])
cc("SEND %s fail now" % sid); kv, buf = poll(sid); print(show(buf)[-260:])
cc("END %s" % csid); time.sleep(0.5); kv,_ = poll(csid, wait_idle=False); print("ended st", kv["st"])
cc("SEND %s after end" % csid); kv, buf = poll(csid); print(show(buf)[-60:])
print("HIDE", cc("HIDE %s" % csid)); print("LIST code after hide:", cc("LIST code 0")[:200])
tx("C %s 0 x\nBYE" % DEV)
print("ALL DONE")
