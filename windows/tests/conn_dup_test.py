"""Duplicate CONN copies (broadcast + unicast mirror) must get the same challenge nonce, and a
CONN from an unpaired device gets ERR NOTPAIRED."""
import os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cprsim import Device, check, Fail

d = Device()
try:
    for _ in range(3): d.tx("CONN " + d.id)
    chals, end = [], time.time() + 1.5
    while time.time() < end and len(chals) < 3:
        p = d.rx(0.2)
        if p and p[0] == "T" and p[1].startswith("CPR1 CHAL "): chals.append(p[1].split(" ")[2])
    check(len(chals) == 3 and len(set(chals)) == 1, "3 CONN copies -> 3 CHALs with one nonce %s" % (chals[:1]))
    d.nonce = None
    chal, sess = d.connect(copies=2)
    check(chal.split(" ")[2] == chals[0], "re-CONN within 4 s reuses the same nonce")
    check(sess.startswith("CPR1 SESS"), "AUTH with that nonce -> " + sess.strip())
    d.cmd("BYE")
    d.tx("CONN 000000000000")
    t = d.expect(lambda t: t.startswith("CPR1 ERR"), 1.5, "ERR")
    check(t.strip() == "CPR1 ERR NOTPAIRED", "unknown device -> " + t.strip())
    print("PASS conn_dup_test")
except Fail as e:
    print("FAIL conn_dup_test:", e); sys.exit(1)
finally:
    d.close()
