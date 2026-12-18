#!/bin/zsh
# Builds and starts the headless host (windows/src/Host) and runs the protocol tests against it.
# Nothing else may listen on UDP 1235 (quit the Mac "Cardputer Remote" app first).
set -u
cd "$(dirname "$0")/.."
ROOT=$PWD
if lsof -nP -iUDP:1235 >/dev/null 2>&1; then echo "UDP 1235 is in use:"; lsof -nP -iUDP:1235; exit 1; fi
dotnet build src/Host -v q -nologo | grep -E " error |Build succeeded" | sort -u
TMP=$(mktemp -d)
LOG=$TMP/host.log
CPR_DATA_DIR=$TMP/data CPR_SEED_DEVICE="AABBCCDDEEFF:000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f:SeedPuter" \
CPR_TESTCODE=123456 CPR_FAKE_DISPLAYS=2 dotnet src/Host/bin/Debug/net10.0/Host.dll > $LOG 2>&1 &
HPID=$!
trap 'kill $HPID 2>/dev/null; wait $HPID 2>/dev/null' EXIT
sleep 1.5
fail=0
for t in firewall_test conn_dup_test pair2 session_test; do
  echo "=== $t"; python3 tests/$t.py || fail=1
  sleep 0.5
done
echo "=== host log checks"
for pat in "Listening on UDP 1235" "Paired with SimPuter" "Connected: SeedPuter @ 127.0.0.1" "(Claude)" "Console: hello there" \
           "KeyTap 4 Ctrl" "Type 'hello world'" "Disconnected SeedPuter: closed on Cardputer" "pair='Paired with SimPuter'"; do
  if grep -qF -- "$pat" $LOG; then echo "  ok: log has '$pat'"; else echo "  MISSING in log: '$pat'"; fail=1; fi
done
kill $HPID; wait $HPID 2>/dev/null
grep -q "\[host\] stopped" $LOG && echo "  ok: host stopped cleanly" || { echo "  host did not stop cleanly"; fail=1; }
echo "host log: $LOG"
[ $fail = 0 ] && echo "ALL CORE TESTS PASSED" || echo "SOME TESTS FAILED"
exit $fail
