# Cardputer Wi-Fi Extender

A separate firmware that turns the Cardputer ADV into a small travel router: it joins an existing Wi-Fi network and
shares it on its own hotspot using NAT.

## Flash
Write `CardputerExtender-ADV.bin` at `0x0`, or put `CardputerExtender-ADV-app.bin` on the SD card for M5Launcher / Bruce.
This replaces Cardputer Remote unless you use a launcher. Build from source with `../build_extender.sh`.

## Use
1. First boot starts a hotspot named `Cardputer-XXXX` with a random password. Press **P** to show it.
2. Press **S**, pick the network to share and type its password. When it connects, devices on the hotspot have internet.

| Key | Does |
|---|---|
| S | Choose the internet network |
| A | Hotspot settings: name, password (empty = open), new random password, max devices (1–10), DNS, brightness, flip screen |
| P | Show / hide the hotspot password |
| D | Connected devices with their IPs |
| R | Reconnect |
| H | Help |

Security: WPA2-Personal (AES/CCMP) with a password, open without one. Settings are saved and the link reconnects by itself.

## Limits
* One radio: the hotspot runs on the same channel as the upstream network. Expect roughly 5–15 Mbit/s.
* Networks with a sign-in page need you to sign in from a device on the hotspot.
* Only 2.4 GHz networks.
