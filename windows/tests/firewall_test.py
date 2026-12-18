"""Windows-firewall workaround: the host must broadcast "CPR1 WB <name>" every second (limited
broadcast + each interface's directed broadcast) and, once a device sent HI, unicast "CPR1 WP"
to it. Listens on 0.0.0.0:1234 with SO_REUSEADDR/REUSEPORT and IP_RECVDSTADDR (to see where each
datagram was addressed, macOS/BSD)."""
import os, socket, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cprsim import HOST, check, Fail

IP_RECVDSTADDR = 7 if sys.platform == "darwin" else None
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
if hasattr(socket, "SO_REUSEPORT"): s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEPORT, 1)
if IP_RECVDSTADDR: s.setsockopt(socket.IPPROTO_IP, IP_RECVDSTADDR, 1)
s.bind(("0.0.0.0", 1234))


def listen(secs):
    out, end = [], time.time() + secs
    while time.time() < end:
        s.settimeout(max(0.01, end - time.time()))
        try:
            data, anc, _, src = s.recvmsg(4096, 64)
        except socket.timeout:
            break
        dst = "?"
        for lvl, typ, val in anc:
            if lvl == socket.IPPROTO_IP and typ == IP_RECVDSTADDR and len(val) >= 4:
                dst = socket.inet_ntoa(val[:4])
        out.append((data.decode("utf-8", "replace"), src, dst))
    return out


try:
    pk = listen(2.5)
    wb = [(t, src, dst) for t, src, dst in pk if t.startswith("CPR1 WB ")]
    check(len(wb) >= 2, "%d WB beacons in 2.5 s, e.g. %r from %s:%d" % (len(wb), wb[0][0] if wb else "", *(wb[0][1] if wb else ("", 0))))
    check(all(src[1] == 1235 for _, src, _ in wb), "WB sent from the host's port 1235 (so firewall state matches)")
    dsts = sorted({d for _, _, d in wb})
    print("  WB destination addresses seen:", dsts)
    check(not any(t.startswith("CPR1 WP") for t, _, _ in pk), "no WP before any device is known")

    s.sendto(b"CPR1 HI DDEEFF001122 0 FwSim", HOST)
    t0 = time.time(); got = None
    while time.time() - t0 < 2.5 and not got:
        for t, src, dst in listen(0.3):
            if t.startswith("CPR1 WP"): got = (t, src, dst)
        s.sendto(b"CPR1 HI DDEEFF001122 0 FwSim", HOST)
    check(got is not None, "WP unicast after HI: %r to %s (%.1f s)" % (got[0] if got else None, got[2] if got else "", time.time() - t0))
    print("PASS firewall_test")
except Fail as e:
    print("FAIL firewall_test:", e); sys.exit(1)
