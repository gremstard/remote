"""Session test against the headless host (seeded device AABBCCDDEEFF / key bytes(range(32)),
CPR_FAKE_DISPLAYS=2): video chunks + ACK, ST lines, OSD replies, auth checks, console X,
Claude CC, BYE, then a Claude-only (CL) session."""
import os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cprsim import Device, check, Fail


def osd(d, body, prefix, timeout=1.5):
    d.cmd(body)
    t = d.expect(lambda t: t.startswith("CPR1 O "), timeout, "OSD for " + body)
    check(t.startswith("CPR1 O " + prefix), "%-8s -> %s" % (body, t[5:].strip()))
    return t


def console(d, line, timeout=3.0):
    """X <line>: collects R packets until RE; returns the lines."""
    d.cmd("X " + line)
    lines, packets = [], 0
    end = time.time() + timeout
    while time.time() < end:
        p = d.pump(0.1)
        if p and p[0] == "T":
            if p[1].startswith("CPR1 R "):
                lines += p[1][7:].split("\n"); packets += 1
            elif p[1].startswith("CPR1 RE"):
                return lines, packets
    raise Fail("no RE for X " + line)


def cc(d, rid, line, timeout=2.0):
    d.cmd("CC %d %s" % (rid, line))
    t = d.expect(lambda t: t.startswith("CPR1 CC %d\n" % rid), timeout, "CC reply %d" % rid)
    return t.split("\n", 1)[1]


d = Device()
try:
    print("session: connect")
    chal, sess = d.connect()
    check(sess.strip().startswith("CPR1 SESS "), "SESS: " + sess.strip())

    print("session: video")
    end = time.time() + 2.5
    while time.time() < end:
        d.pump(0.05)
    n = len(d.done_frames)
    check(n >= 10, "received and ACKed %d complete frames in 2.5 s" % n)
    fid, jpg = d.done_frames[-1]
    check(jpg[:2] == b"\xff\xd8" and jpg[-2:] == b"\xff\xd9", "frame %d is %d bytes, SOI..EOI" % (fid, len(jpg)))
    check(b"\xff\xe1" not in jpg[:40] and b"junk-metadata" not in jpg, "APP1 metadata stripped")
    check(b"FRAME n=" in jpg, "payload: " + jpg[jpg.find(b"FRAME"):jpg.find(b"FRAME") + 60].decode())
    check(len(jpg) > 1400, "frame spans %d chunks" % ((len(jpg) + 1399) // 1400))
    fids = [f for f, _ in d.done_frames]
    check(fids == sorted(fids), "frame ids increase")

    st = d.expect(lambda t: t.startswith("CPR1 ST "), 1.5, "ST")
    check("mon=1/2" in st and "app=Fake_App" in st and "z=1 " in st, "ST: " + st.strip())
    st = d.expect(lambda t: t.startswith("CPR1 ST "), 1.5, "ST")
    rtt = int(st.split("rtt=")[1].split()[0]); fps = int(st.split("fps=")[1].split()[0])
    check(fps > 5, "ST reports fps=%d rtt=%dms after ACKs" % (fps, rtt))

    print("session: view commands / OSD")
    osd(d, "Z+", "Y ZOOM 1.25x")
    osd(d, "Z+", "Y ZOOM 1.5x")
    osd(d, "ZS 4", "C ZOOM 4x")
    osd(d, "F1", "C FOLLOW: MOUSE")
    osd(d, "U", "Y PAN (FOLLOW OFF)")
    osd(d, "Z0", "C ZOOM RESET 1x")
    osd(d, "COL", "G COLOR: GRAYSCALE")
    osd(d, "ASP", "G ASPECT: FILL (crop)")
    osd(d, "S", "G SHARPEN: HIGH")
    osd(d, "CUR", "Y CURSOR: ALWAYS")
    osd(d, "FPS", "Y FPS CAP: 10")
    osd(d, "WIN", "C WINDOW FOCUS: ON")
    osd(d, "WIN", "C WINDOW FOCUS: OFF")
    osd(d, "ZR", "C READ 6x @ TEXT CARET")
    osd(d, "INFO", "W ")
    osd(d, "A lock", "C ACTION LOCK")
    osd(d, "A nope", "R UNKNOWN ACTION")
    osd(d, "G", "Y GLOBE / FN")
    d.cmd("MON")
    got = set()
    end = time.time() + 2
    while time.time() < end and len(got) < 2:
        p = d.pump(0.1)
        if p and p[0] == "T" and p[1].startswith("CPR1 O "):
            got.add(p[1][5:].strip())
    check("O O SWITCHING MONITOR..." in got and any("MONITOR 2/2" in g for g in got), "MON -> %s" % sorted(got))
    st = d.expect(lambda t: t.startswith("CPR1 ST "), 1.5, "ST")
    check("mon=2/2" in st, "ST after MON: mon=2/2")
    d.cmd("K 4 2\nMM 5 -3\nMB 0 1\nMB 0 0\nMC 0 2\nSC 0 -2\nM 1\nTXT hello world")   # several lines in one packet

    print("session: authentication")
    seq_before = d.seq
    d.cmd("Z+", mac="0" * 16)                       # wrong HMAC
    d.cmd("Z+", seq=1)                              # replayed old seq
    try:
        d.expect(lambda t: t.startswith("CPR1 O "), 1.0, "")
        raise Fail("host accepted a bad command packet")
    except Fail as e:
        if "accepted" in str(e): raise
        check(True, "bad HMAC and replayed seq are ignored")

    print("session: console")
    lines, pk = console(d, "hello there")
    check(lines[0] == "echo: hello there", "X hello there -> %s" % lines)
    lines, pk = console(d, "zoom 4")
    check(lines == ["zoom 4x"], "X zoom 4 (engine view command) -> %s" % lines)
    lines, pk = console(d, "lines 120")
    check(len(lines) == 120 and pk >= 2 and lines[-1].startswith("line 120  of 120"), "X lines 120 -> %d lines in %d R packets, tabs expanded" % (len(lines), pk))

    print("session: Claude CC")
    r = cc(d, 1, "INFO")
    check(len(r) > 0, "CC INFO -> %r" % r[:120])
    r1 = cc(d, 7, "LIST code 0"); r2 = cc(d, 7, "LIST code 0")
    check(len(r1) > 0, "CC LIST -> %r" % r1[:80])
    r3 = cc(d, 9, "NAME x y"); r4 = cc(d, 9, "NAME x y")
    check(r3 == r4, "CC retransmit with same rid answered from cache")

    print("session: BYE")
    d.cmd("BYE")
    time.sleep(0.4)
    while d.rx(0.05): pass
    d.cmd("Z+")
    p, end, video = None, time.time() + 1.0, 0
    while time.time() < end:
        p = d.rx(0.1)
        if p and p[0] == "V": video += 1
        if p and p[0] == "T" and p[1].startswith("CPR1 O "): raise Fail("session still alive after BYE")
    check(video == 0, "no OSD and no video after BYE")

    print("session: Claude-only (CL) session")
    d.frames.clear(); d.done_frames.clear()
    d.connect(claude=True)
    check(True, "CL session established")
    end = time.time() + 1.2
    while time.time() < end: d.pump(0.05)
    check(not d.done_frames and not any(t.startswith("CPR1 ST") for t in d.texts[-20:]), "no video, no ST in Claude-only mode")
    r = cc(d, 1, "INFO")
    check(len(r) > 0, "CC INFO in CL session -> %r" % r[:80])
    d.cmd("BYE")
    print("PASS session_test")
except Fail as e:
    print("FAIL session_test:", e); sys.exit(1)
finally:
    d.close()
