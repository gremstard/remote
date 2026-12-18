"""Code pairing: a wrong code must end in PAIRBAD, the right one in PAIRDONE, after which
CONN/CHAL/AUTH/SESS works with the derived key. The host must run with CPR_TESTCODE=<code>
(it "types" that code when a Cardputer starts showing one).
Usage: python3 pair2.py [right_code]   (default 123456)"""
import os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cprsim import Device, H, check, Fail

RIGHT = sys.argv[1] if len(sys.argv) > 1 else "123456"
WRONG = "000000" if RIGHT != "000000" else "111111"
DEV = "112233445566"


def attempt(d, code):
    """Shows a code (PAIRREQ2, sent twice per round as the broadcast + unicast mirror would) until
    the host answers; returns ("bad"|"done", derived key, host name)."""
    nonce = os.urandom(12).hex()
    end = time.time() + 8
    last = 0
    key = mn = None
    while time.time() < end:
        if key is None and time.time() - last > 0.7:
            for _ in range(2):
                d.tx("PAIRREQ2 %s %s SimPuter" % (DEV, nonce))
            last = time.time()
        if key is not None:                     # confirm (duplicate copies, like the firmware's resends)
            for _ in range(2):
                d.tx("PAIROK %s %s" % (DEV, H(key, "PAIRDEV" + DEV + mn).hexdigest()))
        p = d.rx(0.2)
        if not p or p[0] != "T":
            continue
        parts = p[1].split(" ")
        if parts[1] == "PAIRTRY" and key is None:
            _, _, did, mn, proof, *name = parts
            k = H(code.encode(), "CPRKEY" + nonce + mn).digest()
            if H(k, "PAIRMAC" + DEV + mn).hexdigest() != proof:
                d.tx("PAIRBAD " + DEV); d.tx("PAIRBAD " + DEV)
                print("  cardputer: host proof does not match code %s -> PAIRBAD" % code)
                # The host must not confirm anything after PAIRBAD.
                t_end = time.time() + 1.0
                while time.time() < t_end:
                    q = d.rx(0.2)
                    if q and q[0] == "T" and " PAIRDONE" in q[1]:
                        raise Fail("PAIRDONE after PAIRBAD")
                return "bad", None, " ".join(name)
            print("  cardputer: code verified, host =", " ".join(name))
            key = k
        elif parts[1] == "PAIRDONE" and key is not None:
            return "done", key, " ".join(parts[2:])
    return "timeout", None, None


d = Device(dev_id=DEV, key=None)
try:
    print("pair2: wrong code")
    r, _, _ = attempt(d, WRONG)
    check(r == "bad", "wrong code -> PAIRBAD path")
    time.sleep(0.5)
    print("pair2: right code")
    r, key, host = attempt(d, RIGHT)
    check(r == "done", "right code -> PAIRDONE (host '%s')" % host)
    d.key = key
    chal, sess = d.connect(copies=2)
    check(sess.startswith("CPR1 SESS"), "CONN/CHAL/AUTH/SESS with the derived key: " + sess.strip())
    d.cmd("BYE")
    print("PASS pair2")
except Fail as e:
    print("FAIL pair2:", e); sys.exit(1)
finally:
    d.close()
