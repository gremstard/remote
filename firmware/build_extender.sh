#!/bin/bash
# Build the Wi-Fi extender firmware -> ../dist/CardputerExtender-ADV.bin (merged, flash at 0x0)
#   ./build_extender.sh          compile only
#   ./build_extender.sh flash    compile + flash (hold G0 while plugging in if the port isn't found)
set -euo pipefail
cd "$(dirname "$0")"
CLI="${ARDUINO_CLI:-}"
if [ -z "$CLI" ]; then
  if command -v arduino-cli >/dev/null; then CLI=arduino-cli
  else CLI="/Applications/Arduino IDE.app/Contents/Resources/app/lib/backend/resources/arduino-cli"; fi
fi
FQBN="esp32:esp32:m5stack_cardputer:USBMode=default,CDCOnBoot=default,PartitionScheme=huge_app"
STRIP="-ffile-prefix-map=$HOME=~"
"$CLI" compile --clean --fqbn "$FQBN" --output-dir build-ext \
  --build-property "compiler.c.extra_flags=$STRIP" --build-property "compiler.cpp.extra_flags=$STRIP" \
  CardputerExtender
mkdir -p ../dist
cp build-ext/CardputerExtender.ino.merged.bin ../dist/CardputerExtender-ADV.bin
cp build-ext/CardputerExtender.ino.bin ../dist/CardputerExtender-ADV-app.bin
echo "Firmware: $(cd ../dist && pwd)/CardputerExtender-ADV.bin  (merged image, write at offset 0x0)"
if [ "${1:-}" = "flash" ]; then
  PORT="${2:-$(ls /dev/cu.usbmodem* 2>/dev/null | head -1 || true)}"
  [ -z "$PORT" ] && { echo "No /dev/cu.usbmodem* port. Hold G0 while plugging in the Cardputer and retry."; exit 1; }
  ESPTOOL="$(ls -d ~/Library/Arduino15/packages/esp32/tools/esptool_py/*/esptool 2>/dev/null | sort -V | tail -1)"
  "$ESPTOOL" --chip esp32s3 --port "$PORT" --baud 921600 write_flash 0x0 ../dist/CardputerExtender-ADV.bin
fi
