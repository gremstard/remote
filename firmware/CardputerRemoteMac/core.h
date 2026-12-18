// ============================================================================
//  Cardputer Remote for Mac — core: settings, keys, crypto, networking, OSD
// ============================================================================
#pragma once

// ---------------------------------------------------------------- constants
#define FW_VERSION      "1.0"
#define DEVICE_PORT     1234
#define MAC_PORT        1235
#define MAGIC           "CPR1"
#define MAX_JPG_SIZE    65000
#define MAX_CHUNKS      48
#define CHUNK_SIZE      1400
// Logical screen size (240x135 once the rotation is right). Layouts use these so they never
// draw off-screen, whatever orientation the display library ends up in.
#define SCR_W           ((int)M5Cardputer.Display.width())
#define SCR_H           ((int)M5Cardputer.Display.height())

// Colors (RGB565)
#define C_BG        0x0000
#define C_BAR       0x18E3
#define C_ACCENT    0xFC60   // orange
#define C_BLUE      0x041F
#define C_GREEN     0x07E0
#define C_DGREEN    0x0320
#define C_CYAN      0x07FF
#define C_YELLOW    0xFFE0
#define C_RED       0xF800
#define C_GREY      0x8410
#define C_LGREY     0xC618
#define C_WHITE     0xFFFF
#define C_PURPLE    0x780F
#define C_SEL       0x2A69

// ---------------------------------------------------------------- key grid
// Index = row * 14 + col on the Cardputer's 4x14 matrix.
enum : uint8_t {
  K_GRAVE = 0, K_1, K_2, K_3, K_4, K_5, K_6, K_7, K_8, K_9, K_0, K_MINUS, K_EQUAL, K_BKSP,
  K_TAB = 14, K_Q, K_W, K_E, K_R, K_T, K_Y, K_U, K_I, K_O, K_P, K_LBRK, K_RBRK, K_BSLASH,
  K_FN = 28, K_SHIFT, K_A, K_S, K_D, K_F, K_G, K_H, K_J, K_K, K_L, K_SEMI, K_QUOTE, K_ENTER,
  K_CTRL = 42, K_OPT, K_ALT, K_Z, K_X, K_C, K_V, K_B, K_N, K_M, K_COMMA, K_DOT, K_SLASH, K_SPACE
};
#define K_UP     K_SEMI
#define K_DOWN   K_DOT
#define K_LEFT   K_COMMA
#define K_RIGHT  K_SLASH
#define KBIT(i)  (1ULL << (i))
#define MOD_KEYS (KBIT(K_FN) | KBIT(K_SHIFT) | KBIT(K_CTRL) | KBIT(K_OPT) | KBIT(K_ALT))

// USB HID usage for each key position (0 = modifier / none)
static const uint8_t HID_MAP[56] = {
  0x35, 0x1E, 0x1F, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x2D, 0x2E, 0x2A,
  0x2B, 0x14, 0x1A, 0x08, 0x15, 0x17, 0x1C, 0x18, 0x0C, 0x12, 0x13, 0x2F, 0x30, 0x31,
  0x00, 0x00, 0x04, 0x16, 0x07, 0x09, 0x0A, 0x0B, 0x0D, 0x0E, 0x0F, 0x33, 0x34, 0x28,
  0x00, 0x00, 0x00, 0x1D, 0x1B, 0x06, 0x19, 0x05, 0x11, 0x10, 0x36, 0x37, 0x38, 0x2C
};
#define HID_ESC     0x29
#define HID_FWDDEL  0x4C
#define HID_HOME    0x4A
#define HID_PGUP    0x4B
#define HID_END     0x4D
#define HID_PGDN    0x4E
#define HID_RIGHT   0x4F
#define HID_LEFT    0x50
#define HID_DOWN    0x51
#define HID_UPA     0x52
#define HID_F1      0x3A

// Wire modifier bits (shared with the Mac app)
#define M_SHIFT 1
#define M_CTRL  2
#define M_OPT   4
#define M_CMD   8
#define M_FN    16

// ---------------------------------------------------------------- settings
struct Settings {
  uint8_t version     = 5;
  uint8_t mouseSpeed  = 5;   // 1..10
  uint8_t scrollSpeed = 5;   // 1..10
  uint8_t airSens     = 5;   // 1..10
  uint8_t airHold     = 0;   // 0 flat, 1 upright
  bool    airInvX     = false;
  bool    airInvY     = false;
  bool    keySound    = true;
  uint8_t volume      = 90;  // 0..255
  uint8_t brightness  = 160; // 16..255
  bool    swapOptCmd  = false;
  uint8_t inputRoute  = 0;   // 0 Wi-Fi, 1 Auto (USB when plugged), 2 USB
  bool    autoConnect = true;
  bool    startRemote = false;
  uint8_t dimSecs     = 0;   // 0 off
  bool    modeBadge   = true;
  // Claude mode
  uint8_t ccModel     = 0;   // index into CC_MODELS
  uint8_t ccMode      = 0;   // index into CC_MODES
  uint8_t ccEffort    = 0;   // index into CC_EFFORTS
  bool    bootClaude  = false;
  bool    flipScreen  = false;   // rotate the picture 180 degrees
};
Settings cfg;

Preferences prefs;
String wifiSsid, wifiPass;
bool   paired = false;
uint8_t macKey[32];
String macName = "";
uint32_t macIP = 0;
String devId, devName;

void saveSettings() { prefs.begin("cprm", false); prefs.putBytes("cfg", &cfg, sizeof(cfg)); prefs.end(); }
void loadAll() {
  prefs.begin("cprm", true);
  wifiSsid = prefs.getString("ssid", "");
  wifiPass = prefs.getString("pass", "");
  paired = prefs.getBool("paired", false);
  if (paired && prefs.getBytes("key", macKey, 32) != 32) paired = false;
  macName = prefs.getString("macname", "Mac");
  macIP = prefs.getUInt("macip", 0);
  Settings s;
  if (prefs.getBytesLength("cfg") == sizeof(Settings)) { prefs.getBytes("cfg", &s, sizeof(s)); if (s.version == cfg.version) cfg = s; }
  prefs.end();
}
void saveWifi() { prefs.begin("cprm", false); prefs.putString("ssid", wifiSsid); prefs.putString("pass", wifiPass); prefs.end(); }
void clearWifi() { prefs.begin("cprm", false); prefs.remove("ssid"); prefs.remove("pass"); prefs.end(); wifiSsid = ""; wifiPass = ""; }
void savePairing() {
  prefs.begin("cprm", false);
  prefs.putBool("paired", paired);
  prefs.putBytes("key", macKey, 32);
  prefs.putString("macname", macName);
  prefs.putUInt("macip", macIP);
  prefs.end();
}
void forgetPairing() { paired = false; memset(macKey, 0, 32); macName = ""; macIP = 0; savePairing(); }

// ---------------------------------------------------------------- sound / light
void beep(int f, int ms) { if (cfg.volume > 0) M5Cardputer.Speaker.tone(f, ms); }
void click() { if (cfg.keySound) beep(4000, 8); }
void applyBrightness() { M5Cardputer.Display.setBrightness(cfg.brightness); }

// Landscape, keyboard at the bottom. Newer M5GFX builds give the ADV panel a built-in
// quarter-turn offset, so setRotation(1) alone can come out portrait (sideways). Pick the
// rotation that really gives a wide screen.
void applyRotation() {
  auto& d = M5Cardputer.Display;
  d.setRotation(cfg.flipScreen ? 3 : 1);
  if (d.width() < d.height()) d.setRotation(cfg.flipScreen ? 2 : 0);
}

// ---------------------------------------------------------------- keyboard
uint64_t keysNow = 0, keysPrev = 0;

uint64_t readKeys() {
  uint64_t m = 0;
  for (auto& p : M5Cardputer.Keyboard.keyList()) {
    if (p.x >= 0 && p.x < 14 && p.y >= 0 && p.y < 4) m |= KBIT(p.y * 14 + p.x);
  }
  return m;
}
void scanKeys() { M5Cardputer.update(); keysPrev = keysNow; keysNow = readKeys(); }
inline bool held(uint8_t k) { return keysNow & KBIT(k); }
inline uint64_t pressedEdges() { return keysNow & ~keysPrev; }
inline uint64_t releasedEdges() { return keysPrev & ~keysNow; }
void waitRelease() { do { scanKeys(); delay(5); } while (keysNow); }

char keyChar(uint8_t idx, bool shift) {
  Point2D_t p; p.x = idx % 14; p.y = idx / 14;
  auto v = M5Cardputer.Keyboard.getKeyValue(p);
  char c = shift ? v.value_second : v.value_first;
  return (c >= 32 && c < 127) ? c : 0;
}

uint8_t currentMods() {
  uint8_t m = 0;
  if (held(K_SHIFT)) m |= M_SHIFT;
  if (held(K_CTRL))  m |= M_CTRL;
  if (held(K_OPT))   m |= cfg.swapOptCmd ? M_CMD : M_OPT;
  if (held(K_ALT))   m |= cfg.swapOptCmd ? M_OPT : M_CMD;
  return m;
}

// Simple "one key event" reader for menus: returns key index of a new press (with nav auto-repeat), or -1.
int  menuRepeatKey = -1;
uint32_t menuRepeatAt = 0;
int menuKey() {
  uint64_t e = pressedEdges() & ~MOD_KEYS;
  if (e) {
    int k = __builtin_ctzll(e);
    menuRepeatKey = k; menuRepeatAt = millis() + 380;
    return k;
  }
  if (menuRepeatKey >= 0) {
    if (!held(menuRepeatKey)) menuRepeatKey = -1;
    else if (millis() >= menuRepeatAt && (menuRepeatKey == K_UP || menuRepeatKey == K_DOWN || menuRepeatKey == K_LEFT ||
                                          menuRepeatKey == K_RIGHT || menuRepeatKey == K_BKSP)) {
      menuRepeatAt = millis() + 70;
      return menuRepeatKey;
    }
  }
  return -1;
}
inline bool isEscKey(int k) { return k == K_GRAVE || (k == K_BKSP && false); }

// ---------------------------------------------------------------- crypto
void hmacSha256(const uint8_t* key, size_t klen, const uint8_t* msg, size_t mlen, uint8_t out[32]) {
  mbedtls_md_context_t ctx;
  mbedtls_md_init(&ctx);
  mbedtls_md_setup(&ctx, mbedtls_md_info_from_type(MBEDTLS_MD_SHA256), 1);
  mbedtls_md_hmac_starts(&ctx, key, klen);
  mbedtls_md_hmac_update(&ctx, msg, mlen);
  mbedtls_md_hmac_finish(&ctx, out);
  mbedtls_md_free(&ctx);
}
String hmacHex(const String& msg, int bytes = 32) {
  uint8_t out[32];
  hmacSha256(macKey, 32, (const uint8_t*)msg.c_str(), msg.length(), out);
  String s; s.reserve(bytes * 2);
  const char* hx = "0123456789abcdef";
  for (int i = 0; i < bytes; i++) { s += hx[out[i] >> 4]; s += hx[out[i] & 15]; }
  return s;
}
bool parseHexKey(const String& hex, uint8_t out[32]) {
  if (hex.length() != 64) return false;
  for (int i = 0; i < 32; i++) {
    char b[3] = { hex[i * 2], hex[i * 2 + 1], 0 };
    char* end; long v = strtol(b, &end, 16);
    if (*end) return false;
    out[i] = (uint8_t)v;
  }
  return true;
}

// ---------------------------------------------------------------- networking
WiFiUDP udp;
IPAddress sessIP;
bool     inSession = false;
String   sessNonce;
uint32_t txSeq = 0;
String   txBody;
uint32_t lastRxFromMac = 0;
uint32_t lastPing = 0;

void sendRaw(IPAddress ip, const String& s) {
  udp.beginPacket(ip, MAC_PORT);
  udp.write((const uint8_t*)s.c_str(), s.length());
  udp.endPacket();
}
uint32_t hostBeaconIP = 0;          // last computer that sent us a "WB" beacon
uint32_t hostBeaconAt = 0;
// Broadcasts are also sent straight to the paired computer and to the last computer that
// announced itself: Windows Firewall (without admin) blocks incoming broadcasts, but lets
// through direct replies to a computer that talked to us first.
void sendBroadcast(const String& s) {
  sendRaw(WiFi.broadcastIP(), s);
  if (macIP) sendRaw(IPAddress(macIP), s);
  if (hostBeaconIP && hostBeaconIP != macIP && millis() - hostBeaconAt < 15000) sendRaw(IPAddress(hostBeaconIP), s);
}

// Queue an authenticated command line; flushed by flushTx().
void flushTx() {
  if (!inSession || txBody.length() == 0) return;
  txSeq++;
  String mac = hmacHex(sessNonce + ":" + String(txSeq) + ":" + txBody, 8);
  String pkt = String(MAGIC) + " C " + devId + " " + String(txSeq) + " " + mac + "\n" + txBody;
  sendRaw(sessIP, pkt);
  txBody = "";
}
void cmd(const String& line) {
  if (!inSession) return;
  if (txBody.length() + line.length() > 1100) flushTx();
  if (txBody.length()) txBody += '\n';
  txBody += line;
}

// ---------------------------------------------------------------- OSD (top banner)
M5Canvas osd(&M5Cardputer.Display);
String   osdText;
uint16_t osdColor = C_YELLOW;
uint32_t osdUntil = 0;
bool     osdWasShown = false;
bool     videoVisible = false;     // true when the live video owns the screen
bool     abortUi = false;          // set when the session drops while a menu is open
bool     connClaude = false;       // next AUTH asks for a Claude-only session (no screen capture)
void ccOnPacket(const String& rest);

uint16_t colorFromCode(char c) {
  switch (c) {
    case 'G': return C_GREEN; case 'C': return C_CYAN; case 'O': return C_ACCENT;
    case 'R': return C_RED;   case 'W': return C_WHITE; default: return C_YELLOW;
  }
}
void drawOSD() {
  osd.fillSprite(0x1082);
  osd.setTextColor(osdColor);
  osd.setTextDatum(middle_center);
  String t = osdText;
  while (t.length() > 1 && osd.textWidth(t) > osd.width() - 4) t.remove(t.length() - 1);
  osd.drawString(t, osd.width() / 2, 9);
  osd.pushSprite(0, 0);
}
void showOSD(const String& t, uint16_t color = C_YELLOW, uint32_t ms = 1600) {
  osdText = t; osdColor = color; osdUntil = millis() + ms; osdWasShown = true;
  if (videoVisible) drawOSD();
}
inline bool osdActive() { return millis() < osdUntil; }

// ---------------------------------------------------------------- USB HID
USBHIDKeyboard UsbKb;
USBHIDMouse UsbMouse;
USBHIDConsumerControl UsbMedia;
volatile bool usbMounted = false;

static void usbEvent(void* arg, esp_event_base_t base, int32_t id, void* data) {
  if (base == ARDUINO_USB_EVENTS) {
    if (id == ARDUINO_USB_STARTED_EVENT || id == ARDUINO_USB_RESUME_EVENT) usbMounted = true;
    if (id == ARDUINO_USB_STOPPED_EVENT || id == ARDUINO_USB_SUSPEND_EVENT) usbMounted = false;
  }
}
bool forceUsb = false;     // USB keyboard/mouse mode (no Wi-Fi session)
bool useUsb() {
  if (forceUsb) return true;
  if (!inSession) return usbMounted;
  if (cfg.inputRoute == 2) return usbMounted || !inSession;
  if (cfg.inputRoute == 1) return usbMounted;
  return false;
}

uint8_t usbHeldMods = 0;
uint8_t hidModCode(uint8_t bit) {
  switch (bit) { case M_CTRL: return 0xE0; case M_SHIFT: return 0xE1; case M_OPT: return 0xE2; case M_CMD: return 0xE3; }
  return 0;
}
void usbSetMods(uint8_t m) {
  for (uint8_t bit = 1; bit <= M_CMD; bit <<= 1) {
    bool want = m & bit, have = usbHeldMods & bit;
    if (want && !have) UsbKb.pressRaw(hidModCode(bit));
    if (!want && have) UsbKb.releaseRaw(hidModCode(bit));
  }
  usbHeldMods = m & 0x0F;
}
void usbKeyTap(uint8_t usage, uint8_t mods) {
  uint8_t extra = (mods & 0x0F) & ~usbHeldMods;
  for (uint8_t bit = 1; bit <= M_CMD; bit <<= 1) if (extra & bit) UsbKb.pressRaw(hidModCode(bit));
  UsbKb.pressRaw(usage);
  delay(4);
  UsbKb.releaseRaw(usage);
  for (uint8_t bit = 1; bit <= M_CMD; bit <<= 1) if (extra & bit) UsbKb.releaseRaw(hidModCode(bit));
}

// ---------------------------------------------------------------- unified output
uint8_t sentMods = 0;

void outMods(uint8_t m) {
  if (m == sentMods) return;
  sentMods = m;
  if (useUsb()) usbSetMods(m); else cmd("M " + String(m));
}
void outKey(uint8_t usage, uint8_t mods) {
  if (!usage) return;
  if (useUsb() && !(mods & M_FN)) usbKeyTap(usage, mods);
  else cmd("K " + String(usage) + " " + String(mods));
}
void outMove(int dx, int dy) {
  if (!dx && !dy) return;
  if (useUsb()) {
    while (dx || dy) {
      int sx = constrain(dx, -127, 127), sy = constrain(dy, -127, 127);
      UsbMouse.move(sx, sy); dx -= sx; dy -= sy;
    }
  } else cmd("MM " + String(dx) + " " + String(dy));
}
void outButton(int b, bool down) {
  if (useUsb()) {
    uint8_t ub = b == 0 ? MOUSE_LEFT : b == 1 ? MOUSE_RIGHT : MOUSE_MIDDLE;
    if (down) UsbMouse.press(ub); else UsbMouse.release(ub);
  } else cmd("MB " + String(b) + " " + String(down ? 1 : 0));
}
void outScroll(int dx, int dy) {
  if (useUsb()) {
    int w = constrain(dy / 20, -127, 127), pan = constrain(dx / 20, -127, 127);
    if (!w && dy) w = dy > 0 ? 1 : -1;
    if (!pan && dx) pan = dx > 0 ? 1 : -1;
    UsbMouse.move(0, 0, w, pan);
  } else cmd("SC " + String(dx) + " " + String(dy));
}
// Media / system action. Over USB only the consumer-control ones work.
void outAction(const char* name) {
  if (useUsb() || !inSession) {
    struct { const char* n; uint16_t u; } map[] = {
      {"volup", CONSUMER_CONTROL_VOLUME_INCREMENT}, {"voldown", CONSUMER_CONTROL_VOLUME_DECREMENT},
      {"mute", CONSUMER_CONTROL_MUTE}, {"play", CONSUMER_CONTROL_PLAY_PAUSE},
      {"next", CONSUMER_CONTROL_SCAN_NEXT}, {"prev", CONSUMER_CONTROL_SCAN_PREVIOUS},
      {"brup", CONSUMER_CONTROL_BRIGHTNESS_INCREMENT}, {"brdown", CONSUMER_CONTROL_BRIGHTNESS_DECREMENT},
    };
    for (auto& m : map) if (!strcmp(m.n, name)) { UsbMedia.press(m.u); delay(8); UsbMedia.release(); return; }
    if (!inSession) { showOSD("NEEDS WI-FI SESSION", C_RED); return; }
  }
  cmd(String("A ") + name);
}
void releaseAllOutputs() {
  if (usbMounted) { UsbKb.releaseAll(); UsbMouse.release(MOUSE_ALL); }
  usbHeldMods = 0;
  sentMods = 0;
}
