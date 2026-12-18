// ============================================================================
//  Cardputer Remote for Mac — protocol handling, video, input layers, screens
// ============================================================================
#pragma once

// ---------------------------------------------------------------- shared state
static uint8_t jpgBuf[MAX_JPG_SIZE];
static uint8_t udpBuf[1540];
bool     chunkGot[MAX_CHUNKS];
uint32_t curFid = 0;
uint8_t  curTotal = 0, gotCount = 0;
uint32_t jpgLen = 0, lastChunkAt = 0;
bool     framePaused = false;
uint32_t fpsWindowStart = 0; int fpsCount = 0; int localFps = 0;

struct MacStatus { int fps = 0, q = 0, kb = 0, rtt = 0, fol = 0; String mon = "1/1", z = "1", app = ""; } mst;

std::vector<String> conLines;
bool conDirty = false, conBusy = false;

enum PairState { PS_OFF, PS_SHOW, PS_CONFIRM, PS_DONE };
PairState pairState = PS_OFF;
String pairCode, pairNonce, pairMacNonce, pairMacName; IPAddress pairFrom;
uint8_t pairKey[32];
int pairBad = 0; bool pairBadShown = true;
uint32_t pairConfirmAt = 0, pairTxAt = 0;
void onPairTry(const String& rest, IPAddress from);
enum ConnState { CS_IDLE, CS_WAIT_CHAL, CS_WAIT_SESS } connState = CS_IDLE;
String chalNonce; IPAddress chalFrom; uint32_t authSentAt = 0;
bool notPaired = false;
String byeReason;

// input state
bool remoteMode = false, arrowMouse = true, airMouse = false, dragLock = false;
bool fnAlone = false, fnChord = false; uint32_t fnDownAt = 0;
bool realFn = false; uint32_t realFnAt = 0;
int8_t btnKey[3] = { -1, -1, -1 };
int repIdx = -1; uint32_t repAt = 0; uint16_t repInterval = 0; uint8_t repLayer = 0;
bool moving = false; uint32_t moveStart = 0, lastMoveSend = 0; float moveAccX = 0, moveAccY = 0;
float gyroBias[3] = { 0, 0, 0 }; uint32_t lastAirAt = 0; float airAccX = 0, airAccY = 0;
uint32_t lastKeyAt = 0; bool dimmed = false;
bool usbExit = false;
enum Overlay { OV_NONE, OV_HELP, OV_QUICK, OV_CONSOLE, OV_SETTINGS, OV_EXIT, OV_FOLLOW } overlayReq = OV_NONE;
bool askedFollow = false;   // first zoom-in of a session asks about cursor tracking

void drawBadge();
void endSession(const String& reason);

// ---------------------------------------------------------------- console buffer
void conAdd(const String& line) {
  const int W = max(10, (SCR_W - 6) / 6);
  String s = line;
  do {
    conLines.push_back(s.substring(0, W));
    s = s.length() > (unsigned)W ? "  " + s.substring(W) : "";
  } while (s.length());
  while (conLines.size() > 160) conLines.erase(conLines.begin());
  conDirty = true;
}

// ---------------------------------------------------------------- text messages
void parseStatus(const String& s) {
  int i = 0;
  while (i < (int)s.length()) {
    int sp = s.indexOf(' ', i); if (sp < 0) sp = s.length();
    String kv = s.substring(i, sp);
    int eq = kv.indexOf('=');
    if (eq > 0) {
      String k = kv.substring(0, eq), v = kv.substring(eq + 1);
      if (k == "fps") mst.fps = v.toInt(); else if (k == "q") mst.q = v.toInt(); else if (k == "kb") mst.kb = v.toInt();
      else if (k == "rtt") mst.rtt = v.toInt(); else if (k == "mon") mst.mon = v; else if (k == "z") mst.z = v;
      else if (k == "fol") mst.fol = v.toInt(); else if (k == "app") { v.replace('_', ' '); mst.app = v; }
    }
    i = sp + 1;
  }
}

void sendAuth() {
  String proof = hmacHex("AUTH" + chalNonce);
  sendRaw(chalFrom, String(MAGIC) + " AUTH " + devId + " " + proof + (connClaude ? " CL" : ""));
  authSentAt = millis();
}

void handleText(const char* buf, IPAddress from) {
  String msg(buf);
  int nl = msg.indexOf('\n');
  String first = nl >= 0 ? msg.substring(0, nl) : msg;
  int a = first.indexOf(' ');
  int b = first.indexOf(' ', a + 1);
  String kind = b > 0 ? first.substring(a + 1, b) : first.substring(a + 1);
  String rest = b > 0 ? msg.substring(b + 1) : "";

  if (kind == "WB") {                        // a computer announcing itself (see sendBroadcast)
    hostBeaconIP = (uint32_t)from; hostBeaconAt = millis();
  } else if (kind == "PAIRTRY") {
    if (!inSession) onPairTry(rest, from);
  } else if (kind == "PAIRDONE") {
    if (pairState == PS_CONFIRM && from == pairFrom) pairState = PS_DONE;
  } else if (kind == "CHAL") {
    if (connState != CS_WAIT_CHAL || !paired) return;
    int s1 = rest.indexOf(' ');
    chalNonce = s1 > 0 ? rest.substring(0, s1) : rest;
    if (s1 > 0) macName = rest.substring(s1 + 1);
    chalFrom = from;
    sendAuth();
    connState = CS_WAIT_SESS;
  } else if (kind == "SESS") {
    if (connState != CS_WAIT_SESS || from != chalFrom) return;
    if (rest.length()) macName = rest;
    sessIP = from; sessNonce = chalNonce; txSeq = 0; txBody = "";
    if ((uint32_t)from != macIP) { macIP = (uint32_t)from; savePairing(); }
    inSession = true; connState = CS_IDLE;
    lastRxFromMac = millis();
  } else if (kind == "ERR") {
    if (rest.startsWith("NOTPAIRED") && connState != CS_IDLE) notPaired = true;
  } else if (inSession && from == sessIP) {
    lastRxFromMac = millis();
    if (kind == "O") {
      char c = rest.length() ? rest[0] : 'Y';
      showOSD(rest.length() > 2 ? rest.substring(2) : "", colorFromCode(c));
    } else if (kind == "R") {
      int i = 0;
      while (i <= (int)rest.length()) {
        int e = rest.indexOf('\n', i); if (e < 0) e = rest.length();
        conAdd(rest.substring(i, e));
        i = e + 1;
      }
    } else if (kind == "RE") {
      conBusy = false; conDirty = true;
    } else if (kind == "ST") {
      parseStatus(rest);
    } else if (kind == "CC") {
      ccOnPacket(rest);
    } else if (kind == "BYE") {
      endSession(rest.length() ? rest : "Computer closed the session");
    }
  }
}

// ---------------------------------------------------------------- video
void resetFrame() { curFid = 0; gotCount = 0; jpgLen = 0; memset(chunkGot, 0, sizeof(chunkGot)); }

// Returns true when a complete frame was processed.
bool handleChunk(int len, bool draw) {
  if (len <= 7) return false;
  uint32_t fid; memcpy(&fid, &udpBuf[1], 4);
  uint8_t total = udpBuf[5], idx = udpBuf[6];
  if (total == 0 || total > MAX_CHUNKS || idx >= total) return false;
  if (fid != curFid) { resetFrame(); curFid = fid; curTotal = total; }
  lastChunkAt = millis();
  if (chunkGot[idx]) return false;
  uint32_t payload = len - 7, off = (uint32_t)idx * CHUNK_SIZE;
  if (off + payload > MAX_JPG_SIZE) return false;
  memcpy(jpgBuf + off, udpBuf + 7, payload);
  chunkGot[idx] = true; gotCount++;
  if (off + payload > jpgLen) jpgLen = off + payload;
  if (gotCount < curTotal) return false;

  if (draw && !framePaused && videoVisible) {
    bool o = osdActive();
    if (o) D.setClipRect(0, 18, SCR_W, SCR_H - 18);
    D.drawJpg(jpgBuf, jpgLen, 0, 0);
    if (o) D.clearClipRect();
    drawBadge();
    fpsCount++;
  }
  cmd("ACK " + String(fid));
  curFid = 0; gotCount = 0;
  uint32_t now = millis();
  if (now - fpsWindowStart >= 1000) { localFps = fpsCount * 1000 / max((uint32_t)1, now - fpsWindowStart); fpsCount = 0; fpsWindowStart = now; }
  return true;
}

void pumpNet(bool draw) {
  int n;
  while ((n = udp.parsePacket()) > 0) {
    IPAddress from = udp.remoteIP();
    if (n > 1536) { udp.flush(); continue; }
    int len = udp.read(udpBuf, sizeof(udpBuf) - 1);
    if (len <= 0) continue;
    if (udpBuf[0] == 0xAA) {
      if (inSession && from == sessIP) { lastRxFromMac = millis(); if (handleChunk(len, draw)) break; }
      continue;
    }
    udpBuf[len] = 0;
    if (len > 5 && !memcmp(udpBuf, "CPR1 ", 5)) handleText((const char*)udpBuf, from);
  }
  if (gotCount && millis() - lastChunkAt > 200) resetFrame();
}

void endSession(const String& reason) {
  if (!inSession) return;
  releaseAllOutputs();
  inSession = false;
  byeReason = reason;
  abortUi = true;
}

void sessionPeriodic() {
  uint32_t now = millis();
  if (inSession) {
    if (now - lastPing > 1000) { cmd("PING"); lastPing = now; }
    if (now - lastRxFromMac > 6000) endSession("Connection lost");
  }
  if (osdWasShown && !osdActive()) {
    osdWasShown = false;
    if (videoVisible) cmd("KF");     // repaint the area under the banner
  }
  if (cfg.dimSecs && !dimmed && now - lastKeyAt > cfg.dimSecs * 1000UL) { dimmed = true; D.setBrightness(10); }
  flushTx();
}

// Network pump used while a menu / overlay is open during a session.
void overlayTick() { pumpNet(false); sessionPeriodic(); }

void drawBadge() {
  if (!cfg.modeBadge || !videoVisible) return;
  char b[5]; int n = 0;
  b[n++] = forceUsb ? 'U' : remoteMode ? 'R' : 'V';
  b[n++] = arrowMouse ? 'M' : 'K';
  if (airMouse) b[n++] = 'A';
  b[n] = 0;
  bool btn = dragLock || btnKey[0] >= 0 || btnKey[1] >= 0 || btnKey[2] >= 0;
  uint16_t bg = realFn ? C_ACCENT : btn ? C_RED : forceUsb ? C_PURPLE : remoteMode ? C_DGREEN : C_BLUE;
  int w = n * 6 + 3;
  uiSmall();
  D.fillRect(SCR_W - w, SCR_H - 9, w, 9, bg);
  D.setTextColor(C_WHITE);
  D.setTextDatum(top_left);
  D.drawString(b, SCR_W - w + 2, SCR_H - 8);
}

// ---------------------------------------------------------------- actions
bool needSession() {
  if (inSession) return true;
  showOSD("WI-FI SESSION ONLY", C_RED);
  return false;
}
void view(const char* c) { if (needSession()) cmd(c); }
void zoomIn() {
  view("Z+");
  if (inSession && !askedFollow) { askedFollow = true; overlayReq = OV_FOLLOW; }
}

void cycleBrightness() {
  int b = cfg.brightness;
  b = b >= 240 ? 48 : b < 96 ? 112 : b < 160 ? 176 : 255;
  cfg.brightness = b; applyBrightness(); saveSettings();
  showOSD("BRIGHTNESS " + String((b * 100) / 255) + "%", C_YELLOW);
}

void showInfo() {
  String s = String(localFps) + "fps";
  if (inSession) s += " Q" + String(mst.q) + " " + String(mst.rtt) + "ms";
  s += " " + String(WiFi.RSSI()) + "dBm";
  int bat = M5.Power.getBatteryLevel();
  if (bat >= 0) s += " " + String(bat) + "%";
  showOSD(s, C_WHITE, 3000);
  if (inSession && mst.app.length()) { /* follow-up line */ }
}

void toggleAir() {
  if (!M5.Imu.isEnabled()) { showOSD("NO IMU ON THIS DEVICE", C_RED); return; }
  airMouse = !airMouse;
  if (airMouse) {
    showOSD("AIR MOUSE: hold still...", C_CYAN, 900);
    float sx = 0, sy = 0, sz = 0; int n = 0;
    uint32_t t0 = millis();
    while (millis() - t0 < 350) {
      if (M5.Imu.update()) { float x, y, z; M5.Imu.getGyro(&x, &y, &z); sx += x; sy += y; sz += z; n++; }
      delay(4);
    }
    if (n) { gyroBias[0] = sx / n; gyroBias[1] = sy / n; gyroBias[2] = sz / n; }
    airAccX = airAccY = 0;
    showOSD("AIR MOUSE: ON (fn+G off)", C_CYAN);
  } else showOSD("AIR MOUSE: OFF", C_YELLOW);
}

void mouseDown(int b, int idx) {
  if (b == 0 && dragLock) { dragLock = false; outButton(0, false); showOSD("DRAG LOCK OFF", C_YELLOW); return; }
  if (btnKey[b] >= 0) return;
  btnKey[b] = idx;
  outButton(b, true);
}

void setRemote(bool r) {
  remoteMode = r;
  if (inSession) cmd(r ? "MODE R" : "MODE V");
  showOSD(r ? "REMOTE MODE: keys go to computer" : "VIEW MODE: keys control view", r ? C_GREEN : C_CYAN, 2000);
}

int scrollAmt() { return 12 + cfg.scrollSpeed * 9; }

// ---------------------------------------------------------------- key layers
// Each handler returns the auto-repeat interval in ms (0 = no repeat).

void doRealFnKey(int idx, uint8_t mods) {
  uint8_t u = 0;
  switch (idx) {
    case K_UP: u = HID_PGUP; break;
    case K_DOWN: u = HID_PGDN; break;
    case K_LEFT: u = HID_HOME; break;
    case K_RIGHT: u = HID_END; break;
    case K_BKSP: u = HID_FWDDEL; break;
    case K_GRAVE: u = HID_ESC; break;
    case K_MINUS: u = HID_F1 + 10; break;
    case K_EQUAL: u = HID_F1 + 11; break;
    default:
      if (idx >= K_1 && idx <= K_0) u = HID_F1 + (idx - K_1);
  }
  if (u) { outKey(u, mods); showOSD("FN + key", C_YELLOW, 700); return; }
  u = HID_MAP[idx];
  if (!u) return;
  if (inSession) { cmd("K " + String(u) + " " + String(mods | M_FN)); showOSD("GLOBE + " + String(keyChar(idx, false)), C_YELLOW, 900); }
  else showOSD("GLOBE COMBOS NEED WI-FI", C_RED);
}

uint16_t doFnKey(int idx, bool rep) {
  uint8_t mods = currentMods();
  switch (idx) {
    case K_GRAVE: outKey(HID_ESC, mods); return 0;
    case K_UP: case K_DOWN: case K_LEFT: case K_RIGHT:
      if (arrowMouse) return 0;   // continuous motion handled in mouseMotion()
      outKey(idx == K_UP ? HID_UPA : idx == K_DOWN ? HID_DOWN : idx == K_LEFT ? HID_LEFT : HID_RIGHT, mods);
      return 38;
    case K_BKSP: outKey(HID_FWDDEL, mods); return 45;
    case K_ENTER: if (!rep) mouseDown(0, idx); return 0;
    case K_QUOTE: if (!rep) mouseDown(1, idx); return 0;
    case K_BSLASH: if (!rep) mouseDown(2, idx); return 0;
    case K_L:
      dragLock = !dragLock; outButton(0, dragLock);
      showOSD(dragLock ? "DRAG LOCK ON (fn+L / fn+ENTER release)" : "DRAG LOCK OFF", dragLock ? C_RED : C_YELLOW);
      return 0;
    case K_LBRK: outScroll(0, scrollAmt()); return 55;
    case K_RBRK: outScroll(0, -scrollAmt()); return 55;
    case K_EQUAL: zoomIn(); return 170;
    case K_MINUS: view("Z-"); return 170;
    case K_0: view("Z0"); return 0;
    case K_9: view("ZR"); return 0;
    case K_1: view("S"); return 0;
    case K_2: view("COL"); return 0;
    case K_3: view("ASP"); return 0;
    case K_4: view("WIN"); return 0;
    case K_5: view("FPS"); return 0;
    case K_6: outAction("mute"); return 0;
    case K_7: outAction("voldown"); return 140;
    case K_8: outAction("volup"); return 140;
    case K_F: view("F"); return 0;
    case K_M: view("MON"); return 0;
    case K_P: framePaused = !framePaused; showOSD(framePaused ? "FROZEN (fn+P resume)" : "LIVE", framePaused ? C_ACCENT : C_GREEN); return 0;
    case K_B: cycleBrightness(); return 0;
    case K_I: showInfo(); if (inSession) cmd("INFO"); return 0;
    case K_G: toggleAir(); return 0;
    case K_S: view("SHOT"); return 0;
    case K_X: view("CUR"); return 0;
    case K_R: view("KF"); showOSD("REFRESH", C_GREEN, 600); return 0;
    case K_T: outKey(HID_UPA, M_CTRL); showOSD("MISSION CONTROL", C_CYAN); return 0;
    case K_D: outKey(HID_F1 + 10, 0); showOSD("SHOW DESKTOP", C_CYAN); return 0;
    case K_SPACE: outKey(0x2C, M_CMD); showOSD("SPOTLIGHT", C_CYAN); return 0;
    case K_A: outKey(0x2B, M_CMD); return 0;   // cmd+tab tap
    case K_W: if (inSession) { arrowMouse = !arrowMouse; showOSD(arrowMouse ? "ARROWS: MOUSE" : "ARROWS: KEYS", C_CYAN); } return 0;
    case K_Q: overlayReq = OV_QUICK; return 0;
    case K_C: if (needSession()) overlayReq = OV_CONSOLE; return 0;
    case K_K: overlayReq = OV_SETTINGS; return 0;
    case K_H: overlayReq = OV_HELP; return 0;
    case K_TAB:
      if (forceUsb && !inSession) { usbExit = true; return 0; }
      setRemote(!remoteMode); return 0;
    default: beep(700, 20); return 0;
  }
}

uint16_t doRemoteKey(int idx, bool rep) {
  uint8_t u = HID_MAP[idx];
  if (!u) return 0;
  outKey(u, currentMods());
  return 42;
}

uint16_t doViewKey(int idx, bool rep) {
  switch (idx) {
    case K_EQUAL: zoomIn(); return 170;
    case K_MINUS: view("Z-"); return 170;
    case K_SPACE: view("Z0"); return 0;
    case K_ENTER: view("ZR"); return 0;
    case K_UP: view("U"); return 160;
    case K_DOWN: view("D"); return 160;
    case K_LEFT: view("L"); return 160;
    case K_RIGHT: view("R"); return 160;
    case K_F: view("F"); return 0;
    case K_1: view("S"); return 0;
    case K_2: view("COL"); return 0;
    case K_3: view("ASP"); return 0;
    case K_4: view("WIN"); return 0;
    case K_5: view("FPS"); return 0;
    case K_6: view("CUR"); return 0;
    case K_P: framePaused = !framePaused; showOSD(framePaused ? "STREAM PAUSED" : "STREAM RESUMED", framePaused ? C_ACCENT : C_GREEN); return 0;
    case K_B: cycleBrightness(); return 0;
    case K_M: view("MON"); return 0;
    case K_I: showInfo(); if (inSession) cmd("INFO"); return 0;
    case K_0: cfg.volume = min(255, cfg.volume + 25); M5Cardputer.Speaker.setVolume(cfg.volume); saveSettings(); showOSD("SPEAKER " + String((cfg.volume * 100) / 255) + "%"); return 0;
    case K_9: cfg.volume = max(0, cfg.volume - 25); M5Cardputer.Speaker.setVolume(cfg.volume); saveSettings(); showOSD("SPEAKER " + String((cfg.volume * 100) / 255) + "%"); return 0;
    case K_GRAVE: case K_BKSP: overlayReq = OV_EXIT; return 0;
    case K_TAB: setRemote(true); return 0;
    case K_H: overlayReq = OV_HELP; return 0;
    case K_Q: overlayReq = OV_QUICK; return 0;
    case K_C: overlayReq = OV_CONSOLE; return 0;
    case K_K: overlayReq = OV_SETTINGS; return 0;
    case K_G: toggleAir(); return 0;
    case K_S: view("SHOT"); return 0;
    case K_R: view("KF"); return 0;
    default: return 0;
  }
}

void handleKeyDown(int idx) {
  click();
  if (realFn) { realFn = false; doRealFnKey(idx, currentMods()); return; }
  uint16_t rep; uint8_t layer;
  if (held(K_FN)) { rep = doFnKey(idx, false); layer = 1; }
  else if (remoteMode || forceUsb) { rep = doRemoteKey(idx, false); layer = 0; }
  else { rep = doViewKey(idx, false); layer = 2; }
  if (rep) { repIdx = idx; repLayer = layer; repInterval = rep; repAt = millis() + (rep < 100 ? 420 : 320); }
  else if (repIdx >= 0) repIdx = -1;
}

void handleKeyUp(int idx) {
  for (int b = 0; b < 3; b++) if (btnKey[b] == idx) { outButton(b, false); btnKey[b] = -1; }
  if (idx == repIdx) repIdx = -1;
}

void processInput() {
  uint64_t down = pressedEdges(), up = releasedEdges();
  uint32_t now = millis();
  if (down || up) {
    lastKeyAt = now;
    if (dimmed) { dimmed = false; applyBrightness(); }
  }
  bool fn = held(K_FN);
  outMods(currentMods());

  // fn tap / Aa+fn chord detection
  if (down & KBIT(K_FN)) { fnAlone = true; fnChord = held(K_SHIFT); fnDownAt = now; }
  if (fn && held(K_SHIFT)) fnChord = true;
  if (fn && (down & ~(KBIT(K_FN) | KBIT(K_SHIFT)))) fnAlone = false;
  if (up & KBIT(K_FN)) {
    if (fnAlone && now - fnDownAt < 650) {
      if (fnChord) {
        if (realFn) {
          realFn = false;
          if (inSession) { cmd("G"); showOSD("GLOBE KEY", C_YELLOW); } else showOSD("GLOBE KEY NEEDS WI-FI", C_RED);
        } else {
          realFn = true; realFnAt = now;
          showOSD("REAL FN: next key  (Aa+fn = Globe)", C_ACCENT, 4000);
        }
      } else {
        arrowMouse = !arrowMouse;
        showOSD(arrowMouse ? "ARROWS: MOUSE" : "ARROWS: KEYS", C_CYAN);
      }
    }
    fnAlone = false;
  }
  if (realFn && now - realFnAt > 4000) { realFn = false; showOSD("REAL FN CANCELLED", C_GREY, 800); }

  uint64_t r = up & ~MOD_KEYS;
  while (r) { int i = __builtin_ctzll(r); r &= r - 1; handleKeyUp(i); }
  uint64_t d = down & ~MOD_KEYS;
  while (d) { int i = __builtin_ctzll(d); d &= d - 1; handleKeyDown(i); }

  // auto-repeat
  if (repIdx >= 0) {
    if (!held(repIdx) || (repLayer == 1) != held(K_FN)) repIdx = -1;
    else if (now >= repAt) {
      repAt = now + repInterval;
      if (repLayer == 1) doFnKey(repIdx, true);
      else if (repLayer == 0) doRemoteKey(repIdx, true);
      else doViewKey(repIdx, true);
    }
  }
}

void mouseMotion() {
  bool active = arrowMouse && held(K_FN) && !realFn;
  int dx = active ? (int)held(K_RIGHT) - (int)held(K_LEFT) : 0;
  int dy = active ? (int)held(K_DOWN) - (int)held(K_UP) : 0;
  if (!dx && !dy) { moving = false; return; }
  uint32_t now = millis();
  if (!moving) {
    moving = true; moveStart = now; lastMoveSend = now; moveAccX = moveAccY = 0;
    outMove(dx * 2, dy * 2);      // precise nudge on tap
    return;
  }
  if (now - lastMoveSend < 15) return;
  float dt = (now - lastMoveSend) / 16.0f;
  lastMoveSend = now;
  float t = (now - moveStart) / 1000.0f;
  if (t < 0.12f) return;
  float v = (0.9f + cfg.mouseSpeed * 0.5f) * (1.0f + min(t, 1.4f) * 3.2f);
  if (held(K_SHIFT)) v *= 2.6f;
  if (held(K_CTRL)) v *= 0.3f;
  float k = (dx && dy) ? 0.7071f : 1.0f;
  moveAccX += dx * v * k * dt; moveAccY += dy * v * k * dt;
  int ix = (int)moveAccX, iy = (int)moveAccY;
  moveAccX -= ix; moveAccY -= iy;
  outMove(ix, iy);
}

void airMotion() {
  if (!airMouse) return;
  uint32_t now = millis();
  if (now - lastAirAt < 10) return;
  lastAirAt = now;
  if (!M5.Imu.update()) return;
  float g[3]; M5.Imu.getGyro(&g[0], &g[1], &g[2]);
  for (int i = 0; i < 3; i++) g[i] -= gyroBias[i];
  float yaw = cfg.airHold ? g[1] : g[2];
  float pitch = g[0];
  const float dz = 1.8f;
  yaw = fabsf(yaw) < dz ? 0 : yaw - copysignf(dz, yaw);
  pitch = fabsf(pitch) < dz ? 0 : pitch - copysignf(dz, pitch);
  float s = 0.025f + cfg.airSens * 0.022f;
  float fx = -yaw * s, fy = -pitch * s;
  if (cfg.airInvX) fx = -fx;
  if (cfg.airInvY) fy = -fy;
  airAccX += fx; airAccY += fy;
  int ix = (int)airAccX, iy = (int)airAccY;
  airAccX -= ix; airAccY -= iy;
  outMove(ix, iy);
}

void resetInputState() {
  arrowMouse = true; dragLock = false; realFn = false; fnAlone = false; moving = false; repIdx = -1;
  for (int b = 0; b < 3; b++) btnKey[b] = -1;
  framePaused = false; overlayReq = OV_NONE;
  sentMods = 0xFF;   // force a modifier sync
  lastKeyAt = millis(); dimmed = false;
}

// ---------------------------------------------------------------- overlays
struct QuickItem { const char* label; const char* action; };
const QuickItem QUICK[] = {
  {"Spotlight", "spotlight"}, {"Mission Control", "mission"}, {"App windows", "appexpose"}, {"Show desktop", "desktop"},
  {"Launchpad / Apps", "launchpad"}, {"Notification Center", "notif"}, {"Control Center", "control"},
  {"Emoji & symbols", "emoji"}, {"Dictation", "dictation"}, {"Next app (cmd+tab)", "appswitch"}, {"Next window", "winswitch"},
  {"Play / pause", "play"}, {"Next track", "next"}, {"Previous track", "prev"},
  {"Volume +", "volup"}, {"Volume -", "voldown"}, {"Mute", "mute"},
  {"Brightness +", "brup"}, {"Brightness -", "brdown"}, {"Keyboard light +", "kbup"}, {"Keyboard light -", "kbdown"},
  {"Copy", "copy"}, {"Cut", "cut"}, {"Paste", "paste"}, {"Undo", "undo"}, {"Redo", "redo"}, {"Select all", "selall"},
  {"Find", "find"}, {"Save", "save"}, {"New tab", "newtab"}, {"Reopen closed tab", "reopentab"}, {"Close tab/window", "closetab"},
  {"Next tab", "nexttab"}, {"Previous tab", "prevtab"}, {"Reload", "refresh"}, {"Full screen", "fullscreen"},
  {"Minimize", "minimize"}, {"Hide app", "hideapp"}, {"Quit app", "quitapp"}, {"Force quit...", "forcequit"},
  {"Tile window left", "tileleft"}, {"Tile window right", "tileright"}, {"Fill screen", "tilefill"},
  {"App zoom +", "zoomin"}, {"App zoom -", "zoomout"}, {"App zoom reset", "zoomreset"},
  {"macOS Zoom on/off", "syszoom"}, {"macOS Zoom +", "syszoomin"}, {"macOS Zoom -", "syszoomout"},
  {"Screenshot (full)", "shot"}, {"Screenshot (area)", "shotsel"}, {"Screenshot tool", "shotui"},
  {"Lock screen", "lock"}, {"Display sleep", "dsleep"}, {"Sleep computer", "sleep"}, {"VoiceOver on/off", "voiceover"},
  {"> VIEW / REMOTE mode", "#mode"}, {"> Arrows mouse / keys", "#arrows"}, {"> Air mouse on/off", "#air"},
  {"> Settings", "#settings"}, {"> Help / keymap", "#help"}, {"> Disconnect", "#bye"},
};
const int QUICK_N = sizeof(QUICK) / sizeof(QUICK[0]);
int quickSel = 0;

void runQuick() {
  std::vector<String> items;
  for (int i = 0; i < QUICK_N; i++) items.push_back(QUICK[i].label);
  int s = uiList("QUICK ACTIONS", items, quickSel, C_DGREEN, overlayTick);
  if (s < 0) return;
  quickSel = s;
  const char* a = QUICK[s].action;
  if (a[0] != '#') { outAction(a); return; }
  if (!strcmp(a, "#mode")) setRemote(!remoteMode);
  else if (!strcmp(a, "#arrows")) { arrowMouse = !arrowMouse; showOSD(arrowMouse ? "ARROWS: MOUSE" : "ARROWS: KEYS", C_CYAN); }
  else if (!strcmp(a, "#air")) toggleAir();
  else if (!strcmp(a, "#settings")) uiSettings(overlayTick, false);
  else if (!strcmp(a, "#help")) uiHelp(overlayTick);
  else if (!strcmp(a, "#bye")) { if (inSession) { cmd("BYE"); flushTx(); endSession("Disconnected"); } else usbExit = true; }
}

std::vector<String> conHistory;

void runConsole() {
  String input;
  int hist = -1, scroll = 0;
  const int rows = max(1, (SCR_H - 18) / 9);
  if (conLines.empty()) { conAdd("Console - type 'help'"); conAdd("fn+` close  fn+; fn+. history"); }
  conDirty = true;
  waitRelease();
  while (inSession) {
    if (conDirty) {
      conDirty = false;
      videoVisible = false;
      D.fillScreen(C_BG);
      uiSmall();
      int n = conLines.size();
      int start = max(0, n - rows - scroll);
      for (int i = 0; i < rows && start + i < n; i++) {
        const String& l = conLines[start + i];
        D.setTextColor(l.startsWith("> ") ? C_CYAN : C_WHITE);
        D.drawString(l, 2, i * 9 + 1);
      }
      D.fillRect(0, SCR_H - 16, SCR_W, 16, C_BAR);
      D.setTextColor(conBusy ? C_ACCENT : C_GREEN);
      int vis = max(4, (SCR_W - 30) / 6);
      String shown = (int)input.length() > vis ? input.substring(input.length() - vis) : input;
      D.drawString(String(conBusy ? "~ " : "> ") + shown + "_", 2, SCR_H - 12);
      if (scroll) { D.setTextColor(C_YELLOW); D.drawString("^" + String(scroll), SCR_W - 30, SCR_H - 12); }
    }
    scanKeys();
    overlayTick();
    if (!inSession) break;
    int k = menuKey();
    if (k < 0) { delay(6); continue; }
    bool fn = held(K_FN);
    if (fn && (k == K_GRAVE || k == K_C)) break;
    if (fn && k == K_UP) {
      if (!conHistory.empty()) { hist = hist < 0 ? conHistory.size() - 1 : max(0, hist - 1); input = conHistory[hist]; conDirty = true; }
      continue;
    }
    if (fn && k == K_DOWN) {
      if (hist >= 0 && hist < (int)conHistory.size() - 1) { hist++; input = conHistory[hist]; } else { hist = -1; input = ""; }
      conDirty = true; continue;
    }
    if (fn && k == K_LEFT) { scroll = min((int)conLines.size() - rows, scroll + rows - 1); if (scroll < 0) scroll = 0; conDirty = true; continue; }
    if (fn && k == K_RIGHT) { scroll = max(0, scroll - rows + 1); conDirty = true; continue; }
    if (k == K_ENTER) {
      input.trim();
      if (input == "clear" || input == "cls") { conLines.clear(); input = ""; conDirty = true; continue; }
      if (input == "exit" || input == "close") break;
      if (input.length()) {
        conAdd("> " + input);
        cmd("X " + input);
        flushTx();
        conHistory.push_back(input);
        if (conHistory.size() > 30) conHistory.erase(conHistory.begin());
        conBusy = true;
      }
      input = ""; hist = -1; scroll = 0; conDirty = true;
      continue;
    }
    if (k == K_BKSP) { if (input.length()) input.remove(input.length() - 1); conDirty = true; continue; }
    if (k == K_TAB) { input += "  "; conDirty = true; continue; }
    char c = keyChar(k, held(K_SHIFT));
    if (c && input.length() < 200) { input += c; conDirty = true; }
  }
  waitRelease();
}

void runOverlay() {
  Overlay o = overlayReq;
  overlayReq = OV_NONE;
  releaseAllOutputs();
  if (inSession) { cmd("M 0"); cmd("VID 0"); flushTx(); }
  videoVisible = false;
  abortUi = false;
  switch (o) {
    case OV_HELP: uiHelp(inSession ? overlayTick : nullptr); break;
    case OV_QUICK: runQuick(); break;
    case OV_CONSOLE: runConsole(); break;
    case OV_SETTINGS: uiSettings(inSession ? overlayTick : nullptr, false); break;
    case OV_EXIT:
      if (uiConfirm("END SESSION?", "Disconnect from", macName, C_RED, overlayTick)) {
        if (inSession) { cmd("BYE"); flushTx(); }
        endSession("Disconnected");
      }
      break;
    case OV_FOLLOW: {
      bool yes = uiConfirm("FOLLOW CURSOR?", "Track the mouse / text caret", "when zoomed in?  (F toggles)", C_PURPLE, overlayTick);
      if (inSession) cmd(yes ? "F1" : "F0");
      break;
    }
    default: break;
  }
  waitRelease();
  keysPrev = keysNow;
  resetInputState();
  sentMods = 0;
  if (inSession) {
    D.fillScreen(C_BG);
    videoVisible = true;
    cmd("VID 1"); cmd("KF"); flushTx();
  } else if (forceUsb) {
    videoVisible = true;
  }
}

// ---------------------------------------------------------------- session screen
void runSession() {
  resetInputState();
  remoteMode = cfg.startRemote;
  airMouse = false;
  conLines.clear(); conBusy = false;
  askedFollow = false;
  mst = MacStatus();
  resetFrame();
  videoVisible = true;
  abortUi = false;
  D.fillScreen(C_BG);
  uiCenter("Waiting for video...", 60, C_GREY);
  cmd(remoteMode ? "MODE R" : "MODE V");
  cmd("VID 1"); cmd("KF");
  flushTx();
  lastPing = millis();
  beep(2000, 60); delay(70); beep(3000, 60);
  showOSD("CONNECTED: " + macName + "  (H = help)", C_GREEN, 2500);
  waitRelease();
  while (inSession) {
    scanKeys();
    processInput();
    if (overlayReq != OV_NONE) runOverlay();
    if (!inSession) break;
    mouseMotion();
    airMotion();
    pumpNet(true);
    sessionPeriodic();
  }
  releaseAllOutputs();
  airMouse = false;
  videoVisible = false;
  applyBrightness();
}

// ---------------------------------------------------------------- USB keyboard / mouse mode
void drawUsbScreen() {
  uiHeader("USB KEYBOARD + MOUSE", C_PURPLE);
  uiFont();
  D.setTextColor(usbMounted ? C_GREEN : C_ACCENT);
  D.drawString(uiClip(usbMounted ? "Connected to computer" : "Plug USB-C into the computer", SCR_W - 12), 6, 24);
  uiSmall();
  D.setTextColor(C_LGREY);
  uiDrawWrapped("Keys type on the computer (Aa=Shift, ctrl/opt/alt = Control/Option/Cmd).\n"
                "fn tap: arrows MOUSE <> KEYS\nfn+;.,/ move  fn+ENTER/' click\n"
                "fn+[ ] scroll  fn+` Esc  fn+G air\nfn+6/7/8 mute/vol  fn+H help", 6, 44, SCR_W - 10, 11, SCR_H - 16);
  uiFooter("fn+TAB exit USB mode");
  videoVisible = true;   // allow OSD banners on this screen
}

void runUsbMode() {
  forceUsb = true; usbExit = false;
  resetInputState();
  remoteMode = true; airMouse = false;
  bool lastMounted = usbMounted;
  drawUsbScreen();
  waitRelease();
  while (!usbExit) {
    scanKeys();
    processInput();
    if (overlayReq == OV_HELP || overlayReq == OV_SETTINGS || overlayReq == OV_QUICK) {
      Overlay o = overlayReq; overlayReq = OV_NONE;
      if (o == OV_HELP) uiHelp(nullptr); else if (o == OV_SETTINGS) uiSettings(nullptr, false); else runQuick();
      waitRelease(); keysPrev = keysNow; resetInputState(); remoteMode = true;
      drawUsbScreen();
    } else overlayReq = OV_NONE;
    mouseMotion();
    airMotion();
    if (usbMounted != lastMounted) { lastMounted = usbMounted; drawUsbScreen(); }
    if (WiFi.status() == WL_CONNECTED) pumpNet(false);   // drain socket
    if (cfg.dimSecs && !dimmed && millis() - lastKeyAt > cfg.dimSecs * 1000UL) { dimmed = true; D.setBrightness(10); }
    delay(2);
  }
  releaseAllOutputs();
  forceUsb = false; airMouse = false;
  videoVisible = false;
  applyBrightness();
  waitRelease();
}

// ---------------------------------------------------------------- pairing & connecting
void sendBeacon() {
  static uint32_t last = 0;
  if (millis() - last < 1000) return;
  last = millis();
  sendBroadcast(String(MAGIC) + " HI " + devId + " " + (paired ? "1 " : "0 ") + devName);
}

// ---------------------------------------------------------------- pairing
// The Cardputer shows a 6-digit code; the user types it into the Mac app. Both sides derive the
// key as HMAC(code, "CPRKEY" + devNonce + macNonce) and prove it to each other, so neither the
// code nor the key is ever sent. The Cardputer saves the pairing only once the Mac says it saved too.
void pairNewCode() {
  pairCode = String(100000 + esp_random() % 900000);
  pairNonce = "";
  for (int i = 0; i < 6; i++) { char b[9]; snprintf(b, sizeof b, "%08x", (unsigned)esp_random()); pairNonce += String(b).substring(0, 4); }
  pairState = PS_SHOW; pairBad = 0;
}
String hexOf(const uint8_t* d, int n) {
  String s; const char* hx = "0123456789abcdef";
  for (int i = 0; i < n; i++) { s += hx[d[i] >> 4]; s += hx[d[i] & 15]; }
  return s;
}
String hmacHexWith(const uint8_t* key, const String& msg) {
  uint8_t out[32]; hmacSha256(key, 32, (const uint8_t*)msg.c_str(), msg.length(), out);
  return hexOf(out, 32);
}
// Called from handleText for "PAIRTRY <devid> <macNonce> <proof> <macName>".
void onPairTry(const String& rest, IPAddress from) {
  if (pairState == PS_OFF || pairState == PS_DONE) return;
  int a = rest.indexOf(' '), b = rest.indexOf(' ', a + 1), c = rest.indexOf(' ', b + 1);
  if (a < 0 || b < 0) return;
  if (rest.substring(0, a) != devId) return;
  String macNonce = rest.substring(a + 1, b);
  String proof = c > 0 ? rest.substring(b + 1, c) : rest.substring(b + 1);
  String name = c > 0 ? rest.substring(c + 1) : String("Mac");
  if (pairState == PS_CONFIRM && macNonce == pairMacNonce) return;      // duplicate copy
  uint8_t key[32];
  String m = "CPRKEY" + pairNonce + macNonce;
  hmacSha256((const uint8_t*)pairCode.c_str(), pairCode.length(), (const uint8_t*)m.c_str(), m.length(), key);
  if (hmacHexWith(key, "PAIRMAC" + devId + macNonce) != proof) {
    sendRaw(from, String(MAGIC) + " PAIRBAD " + devId);
    pairBad++; pairBadShown = false;
    return;
  }
  memcpy(pairKey, key, 32);
  pairMacNonce = macNonce; pairMacName = name; pairFrom = from;
  pairState = PS_CONFIRM; pairConfirmAt = millis(); pairTxAt = 0;
}

void drawPairCode(const String& note, uint16_t noteColor) {
  uiHeader("PAIR WITH A MAC", C_PURPLE);
  uiFont(); D.setTextColor(C_LGREY); D.setTextDatum(top_center);
  D.drawString(uiClip("In Cardputer Remote on the computer,", SCR_W - 8), SCR_W / 2, 22);
  D.drawString(uiClip("type this code:", SCR_W - 8), SCR_W / 2, 38);
  D.setFont(&fonts::Font4); D.setTextColor(C_YELLOW);
  String spaced = pairCode.substring(0, 3) + " " + pairCode.substring(3);
  D.drawString(spaced, SCR_W / 2, 58);
  uiFont(); D.setTextColor(noteColor);
  if (note.length()) D.drawString(uiClip(note, SCR_W - 8), SCR_W / 2, 92);
  D.setTextDatum(top_left);
  uiFooter("` cancel   (same Wi-Fi network)");
}

// Returns true if paired.
bool runPairRequest() {
  pairNewCode();
  drawPairCode("", C_GREY);
  uint32_t lastReq = 0, shownFor = 0;
  waitRelease();
  bool ok = false;
  while (true) {
    scanKeys();
    int k = menuKey();
    if ((k == K_GRAVE || k == K_BKSP) && pairState != PS_CONFIRM) { waitRelease(); break; }
    if (millis() - lastReq > 700 && pairState == PS_SHOW) {
      sendBroadcast(String(MAGIC) + " PAIRREQ2 " + devId + " " + pairNonce + " " + devName);
      lastReq = millis();
    }
    sendBeacon();
    pumpNet(false);
    if (pairState == PS_SHOW && pairBad && !pairBadShown) {
      pairBadShown = true;
      if (pairBad >= 5) { pairNewCode(); beep(800, 200); drawPairCode("Too many wrong codes: new code", C_RED); }
      else { beep(800, 150); drawPairCode("Wrong code typed on the computer", C_RED); }
    }
    if (pairState == PS_CONFIRM) {
      if (shownFor != pairConfirmAt) { shownFor = pairConfirmAt; uiMessage("PAIRING", "Code accepted.", "Saving on the computer...", C_PURPLE); }
      if (millis() - pairTxAt > 300) {
        sendRaw(pairFrom, String(MAGIC) + " PAIROK " + devId + " " + hmacHexWith(pairKey, "PAIRDEV" + devId + pairMacNonce));
        pairTxAt = millis();
      }
      if (millis() - pairConfirmAt > 6000) { pairState = PS_SHOW; beep(800, 200); drawPairCode("The computer didn't confirm. Try again.", C_RED); }
    }
    if (pairState == PS_DONE) {
      memcpy(macKey, pairKey, 32);
      paired = true; macName = pairMacName; macIP = (uint32_t)pairFrom;
      savePairing();
      uiMessage("PAIRED", "Paired with", macName, C_DGREEN);
      beep(2000, 80); delay(90); beep(3000, 120);
      delay(1500);
      waitRelease();
      ok = true;
      break;
    }
    delay(10);
  }
  pairState = PS_OFF;
  return ok;
}

bool runConnect() {
  if (!paired) return false;
  connState = CS_WAIT_CHAL; notPaired = false;
  uiMessage("CONNECTING", "to " + macName.substring(0, 24), "Is Cardputer Remote running?", C_BLUE, "` cancel");
  uint32_t t0 = millis(), last = 0;
  waitRelease();
  while (millis() - t0 < 12000) {
    scanKeys();
    int k = menuKey();
    if (k == K_GRAVE || k == K_BKSP) { connState = CS_IDLE; waitRelease(); return false; }
    if (connState == CS_WAIT_CHAL && millis() - last > 600) { sendBroadcast(String(MAGIC) + " CONN " + devId); last = millis(); }
    if (connState == CS_WAIT_SESS && millis() - authSentAt > 1500) { connState = CS_WAIT_CHAL; last = 0; }
    pumpNet(false);
    if (inSession) return true;
    if (notPaired) {
      connState = CS_IDLE;
      uiMessage("NOT PAIRED", "The computer doesn't know", "this Cardputer. Pair again.", C_RED);
      forgetPairing();
      delay(2500);
      return false;
    }
    D.fillRect(0, 100, SCR_W, 16, C_BG);
    uiCenter(String((12000 - (millis() - t0)) / 1000) + "s", 100, C_GREY);
    delay(10);
  }
  connState = CS_IDLE;
  uiMessage("COMPUTER NOT FOUND", "Start Cardputer Remote", "on the computer.", C_RED, "any key");
  beep(800, 250);
  uint32_t t = millis();
  while (millis() - t < 6000) { scanKeys(); if (menuKey() >= 0) break; delay(10); }
  waitRelease();
  return false;
}

void launchMacAppViaUsb() {
  if (!usbMounted) {
    uiMessage("USB NOT CONNECTED", "Plug the Cardputer into", "the computer with USB-C first.", C_RED, "any key");
    uint32_t t = millis();
    while (millis() - t < 5000) { scanKeys(); if (menuKey() >= 0) break; delay(10); }
    waitRelease();
    return;
  }
  uiMessage("LAUNCHING", "Opening Spotlight on Mac...", "Don't touch the Mac keyboard", C_ACCENT);
  UsbKb.releaseAll();
  UsbKb.pressRaw(0xE3); UsbKb.pressRaw(0x2C); delay(60); UsbKb.releaseAll();
  delay(700);
  UsbKb.print("Cardputer Remote");
  delay(900);
  UsbKb.pressRaw(0x28); delay(30); UsbKb.releaseAll();
  uiMessage("LAUNCHED", "Cardputer Remote should", "now be running on the Mac.", C_DGREEN);
  delay(2500);
}

// ---------------------------------------------------------------- home screen
enum HomeAction { H_NONE, H_CONNECT, H_PAIR, H_USB, H_LAUNCH, H_SETTINGS, H_HELP, H_WIFI, H_CLAUDE };

int homeTop = 0;
void drawHome(int sel, const std::vector<String>& items) {
  videoVisible = false;
  D.fillScreen(C_BG);
  D.fillRect(0, 0, SCR_W, 20, C_ACCENT);
  uiFont();
  D.setTextColor(C_BG);
  D.setTextDatum(middle_left);
  D.drawString("CARDPUTER REMOTE", 5, 10);
  D.setTextDatum(top_left);
  uiBattery(SCR_W - 24, 6);
  uiSmall();
  D.setTextColor(C_LGREY);
  String st = WiFi.status() == WL_CONNECTED ? WiFi.localIP().toString() : String("no Wi-Fi");
  st += paired ? "  To: " + macName.substring(0, 18) : "  not paired";
  D.drawString(uiClip(st, SCR_W - 8), 4, 23);
  uiFont();
  int rows = max(1, (SCR_H - 34 - 14) / 16);
  if (sel < homeTop) homeTop = sel;
  if (sel >= homeTop + rows) homeTop = sel - rows + 1;
  for (int r = 0; r < rows && homeTop + r < (int)items.size(); r++) {
    int i = homeTop + r, y = 34 + r * 16;
    if (i == sel) D.fillRect(0, y, SCR_W, 16, C_SEL);
    D.setTextColor(i == sel ? C_WHITE : C_LGREY);
    D.drawString(uiClip(items[i], SCR_W - 14), 8, y);
  }
  if ((int)items.size() > rows) {
    int h = max(8, rows * (rows * 16) / (int)items.size());
    int y = 34 + ((rows * 16 - h) * sel) / max(1, (int)items.size() - 1);
    D.fillRect(SCR_W - 3, y, 3, h, C_GREY);
  }
  uiFooter("; . select  ENTER go  C Claude  H help");
}

HomeAction runHome() {
  static int sel = 0;
  std::vector<String> items;
  std::vector<HomeAction> acts;
  if (paired) { items.push_back("Connect to " + macName.substring(0, 16)); acts.push_back(H_CONNECT); }
  else { items.push_back("Pair with a computer"); acts.push_back(H_PAIR); }
  if (paired) { items.push_back("Claude: chat + code"); acts.push_back(H_CLAUDE); }
  items.push_back("USB keyboard + mouse"); acts.push_back(H_USB);
  items.push_back("Open Mac app (USB, Mac only)"); acts.push_back(H_LAUNCH);
  items.push_back("Settings"); acts.push_back(H_SETTINGS);
  items.push_back("Help / keymap"); acts.push_back(H_HELP);
  items.push_back("Wi-Fi: " + wifiSsid.substring(0, 18)); acts.push_back(H_WIFI);
  if (sel >= (int)items.size()) sel = 0;
  drawHome(sel, items);
  waitRelease();
  uint32_t lastBattery = millis();
  while (true) {
    scanKeys();
    int k = menuKey();
    if (k == K_UP || k == K_W) { sel = (sel - 1 + items.size()) % items.size(); click(); drawHome(sel, items); }
    else if (k == K_DOWN || k == K_S) { sel = (sel + 1) % items.size(); click(); drawHome(sel, items); }
    else if (k == K_ENTER) { click(); waitRelease(); return acts[sel]; }
    else if (k == K_G) { waitRelease(); return paired ? H_CONNECT : H_PAIR; }
    else if (k == K_H) { waitRelease(); return H_HELP; }
    else if (k == K_U) { waitRelease(); return H_USB; }
    else if (k == K_C && paired) { waitRelease(); return H_CLAUDE; }
    if (WiFi.status() == WL_CONNECTED) { sendBeacon(); pumpNet(false); }
    if (millis() - lastBattery > 15000) { lastBattery = millis(); uiBattery(SCR_W - 24, 6); }
    delay(10);
  }
}
