"""Shared helpers for the Cardputer simulators (protocol as in firmware core.h / session.h)."""
import hashlib, hmac, os, socket, time

HOST = (os.environ.get("CPR_HOST_IP", "127.0.0.1"), 1235)
SEED_ID = "AABBCCDDEEFF"          # matches CPR_SEED_DEVICE in run_core_tests.sh
SEED_KEY = bytes(range(32))


def H(key, msg):
    return hmac.new(key, msg if isinstance(msg, bytes) else msg.encode(), hashlib.sha256)


class Fail(Exception):
    pass


def check(cond, what):
    if not cond:
        raise Fail(what)
    print("  ok:", what)


class Device:
    """A simulated Cardputer bound to 127.0.0.1:1234 (sockets may be shared with SO_REUSEPORT)."""

    def __init__(self, dev_id=SEED_ID, key=SEED_KEY, bind=("127.0.0.1", 1234)):
        self.id, self.key = dev_id, key
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        if hasattr(socket, "SO_REUSEPORT"):
            self.s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEPORT, 1)
        self.s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1 << 20)
        self.s.bind(bind)
        self.nonce = None
        self.seq = 0
        self.frames = {}          # fid -> {idx: bytes, "total": n}
        self.done_frames = []     # (fid, jpeg bytes)
        self.texts = []           # text packets received (decoded), for later inspection
        self.last_ping = 0

    def tx(self, text):
        self.s.sendto(("CPR1 " + text).encode(), HOST)

    def rx(self, timeout=0.3):
        """One datagram: ("V", fid, total, idx, payload) for video, ("T", text) otherwise, None on timeout."""
        self.s.settimeout(timeout)
        try:
            d, _ = self.s.recvfrom(4096)
        except socket.timeout:
            return None
        if d[:1] == b"\xaa":
            fid = int.from_bytes(d[1:5], "little")
            return ("V", fid, d[5], d[6], d[7:])
        t = d.decode("utf-8", "replace")
        self.texts.append(t)
        return ("T", t)

    def expect(self, pred, timeout=2.0, what="packet"):
        """Pumps packets (reassembling video and ACKing it) until pred(text) is true."""
        end = time.time() + timeout
        while time.time() < end:
            p = self.pump(0.1)
            if p and p[0] == "T" and pred(p[1]):
                return p[1]
        raise Fail("timed out waiting for " + what)

    def pump(self, timeout=0.1, ack=True):
        if self.nonce and time.time() - self.last_ping > 1.0:
            self.cmd("PING")
        p = self.rx(timeout)
        if p and p[0] == "V":
            _, fid, total, idx, payload = p
            f = self.frames.setdefault(fid, {"total": total})
            f[idx] = payload
            if len(f) - 1 == total:
                jpg = b"".join(f[i] for i in range(total))
                del self.frames[fid]
                self.done_frames.append((fid, jpg))
                if ack:
                    self.cmd("ACK %d" % fid)
        return p

    # --- connection ---
    def connect(self, claude=False, copies=1):
        for _ in range(copies):
            self.tx("CONN " + self.id)
        chal = self.expect(lambda t: t.startswith("CPR1 CHAL "), what="CHAL")
        self.nonce = chal.split(" ")[2]
        proof = H(self.key, "AUTH" + self.nonce).hexdigest()
        self.tx("AUTH %s %s%s" % (self.id, proof, " CL" if claude else ""))
        sess = self.expect(lambda t: t.startswith("CPR1 SESS"), what="SESS")
        self.seq = 0
        return chal, sess

    def cmd(self, body, mac=None, seq=None):
        """Authenticated command packet: header "C <dev> <seq> <hmac8>" over "<nonce>:<seq>:<body>"."""
        if seq is None:
            self.seq += 1
            seq = self.seq
        if mac is None:
            mac = H(self.key, "%s:%d:%s" % (self.nonce, seq, body)).hexdigest()[:16]
        self.s.sendto(("CPR1 C %s %d %s\n%s" % (self.id, seq, mac, body)).encode(), HOST)
        self.last_ping = time.time()

    def close(self):
        self.s.close()
