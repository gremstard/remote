#!/bin/bash
# Build the Cardputer firmware and (optionally) flash it.
#   ./build_and_flash.sh            compile only -> ../dist/CardputerRemoteMac-ADV.bin (merged, flash at 0x0)
#   ./build_and_flash.sh flash      compile + flash (auto-detects the Cardputer's USB serial port)
#   ./build_and_flash.sh flash /dev/cu.usbmodemXXXX
#
# If flashing can't find / open the port: hold the G0 button (top-left, labelled "BtnG0")
# while plugging in USB-C, then run again. This firmware uses TinyUSB (it acts as a USB
# keyboard + mouse), so the board must be in download mode to be flashed.
set -euo pipefail
cd "$(dirname "$0")"

CLI="${ARDUINO_CLI:-}"
if [ -z "$CLI" ]; then
  if command -v arduino-cli >/dev/null; then CLI=arduino-cli
  else CLI="/Applications/Arduino IDE.app/Contents/Resources/app/lib/backend/resources/arduino-cli"; fi
fi
FQBN="esp32:esp32:m5stack_cardputer:USBMode=default,CDCOnBoot=default,PartitionScheme=huge_app"

echo "==> Compiling ($FQBN)"
# Strip local folder names (e.g. /Users/<you>/...) from assert messages in the binary.
STRIP="-ffile-prefix-map=$HOME=~"
"$CLI" compile --clean --fqbn "$FQBN" --output-dir build \
  --build-property "compiler.c.extra_flags=$STRIP" --build-property "compiler.cpp.extra_flags=$STRIP" \
  CardputerRemoteMac
mkdir -p ../dist
cp build/CardputerRemoteMac.ino.merged.bin ../dist/CardputerRemoteMac-ADV.bin
echo "Firmware: $(cd ../dist && pwd)/CardputerRemoteMac-ADV.bin  (merged image, write at offset 0x0)"

if [ "${1:-}" = "flash" ]; then
  PORT="${2:-$(ls /dev/cu.usbmodem* 2>/dev/null | head -1 || true)}"
  if [ -z "$PORT" ]; then echo "No /dev/cu.usbmodem* port. Hold G0 while plugging in the Cardputer and retry."; exit 1; fi
  ESPTOOL="$(ls -d ~/Library/Arduino15/packages/esp32/tools/esptool_py/*/esptool 2>/dev/null | sort -V | tail -1)"
  echo "==> Flashing $PORT"
  "$ESPTOOL" --chip esp32s3 --port "$PORT" --baud 921600 write_flash 0x0 ../dist/CardputerRemoteMac-ADV.bin
  echo "Done. Press the reset button (or unplug/replug) to start."
fi
