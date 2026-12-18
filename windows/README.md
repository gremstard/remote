# Cardputer Remote for Windows

The Windows version of the host app. It speaks the same protocol as the Mac app, so the same Cardputer firmware works with both.

```
src/Core/     engine: UDP protocol, pairing, sessions, frame pacing (net10.0, cross-platform)
src/Claude/   Claude Code bridge: runs `claude` in stream-json mode for the Cardputer's Claude mode
src/Win/      WinForms tray app: GDI capture, SendInput, focus/caret tracking, commands (net10.0-windows)
src/Host/     headless test host with fake screen and input (runs on macOS/Linux too)
tests/        Python protocol tests and the Claude bridge test harness
```

## Build
Needs the .NET 10 SDK. It cross-builds from macOS or Linux.
```bash
cd src/Win && dotnet publish -c Release
# -> bin/Release/net10.0-windows/win-x64/publish/CardputerRemote.exe (single self-contained file)
```

## Tests (any OS)
```bash
bash tests/run_core_tests.sh                       # pairing, sessions, firewall beacons, streaming, commands
cd tests/ClaudeBridgeTest && dotnet run            # Claude bridge against a fake `claude`
```

## Key mapping
| Cardputer | Windows |
|---|---|
| Aa / Shift | Shift |
| ctrl | Ctrl |
| opt | Windows key |
| alt | Alt |
| fn + arrows | PgUp / PgDn / Home / End |
| fn + 1…0, -, = | F1…F12 |
| fn + other letter | Win + letter |

Settings are stored in `%APPDATA%\Cardputer Remote\`. Crashes are written to `crash.log` there.
