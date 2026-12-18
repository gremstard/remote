// ============================================================================
//  Cardputer Remote for Mac — UI helpers, Wi-Fi setup, menus, help
// ============================================================================
#pragma once

#define D M5Cardputer.Display

void uiFont() { D.setFont(&fonts::Font2); D.setTextSize(1); }
void uiSmall() { D.setFont(&fonts::Font0); D.setTextSize(1); }

// ---------------------------------------------------------------- text fitting (current font)
// Shortens s with ".." so it fits in maxW pixels.
String uiClip(const String& s, int maxW) {
  if (D.textWidth(s) <= maxW) return s;
  String t = s;
  while (t.length() > 1 && D.textWidth(t + "..") > maxW) t.remove(t.length() - 1);
  return t + "..";
}
// Word-wraps s (honouring '\n') into lines no wider than maxW pixels. Long words are split.
std::vector<String> uiWrap(const String& s, int maxW) {
  std::vector<String> out;
  if (maxW < 12) maxW = 12;
  int i = 0, n = s.length();
  while (i <= n) {
    int e = s.indexOf('\n', i); if (e < 0) e = n;
    String para = s.substring(i, e);
    if (!para.length()) out.push_back("");
    while (para.length()) {
      if (D.textWidth(para) <= maxW) { out.push_back(para); break; }
      int cut = 1;                                   // longest prefix that fits
      while (cut < (int)para.length() && D.textWidth(para.substring(0, cut + 1)) <= maxW) cut++;
      int sp = para.lastIndexOf(' ', cut);
      if (sp > 0 && cut < (int)para.length()) { out.push_back(para.substring(0, sp)); para = para.substring(sp + 1); }
      else { out.push_back(para.substring(0, cut)); para = para.substring(cut); }
    }
    i = e + 1;
  }
  return out;
}
// Draws wrapped text from (x, y); stops before maxY. Returns the y after the last line.
int uiDrawWrapped(const String& s, int x, int y, int maxW, int lineH, int maxY) {
  for (auto& l : uiWrap(s, maxW)) {
    if (y + lineH > maxY + 1) break;
    D.drawString(l, x, y);
    y += lineH;
  }
  return y;
}

void uiHeader(const String& title, uint16_t color = C_BLUE) {
  videoVisible = false;
  D.fillScreen(C_BG);
  D.fillRect(0, 0, SCR_W, 20, color);
  uiFont();
  D.setTextColor(C_WHITE);
  D.setTextDatum(middle_center);
  D.drawString(uiClip(title, SCR_W - 8), SCR_W / 2, 10);
  D.setTextDatum(top_left);
}
void uiFooter(const String& text, uint16_t color = C_LGREY) {
  D.fillRect(0, SCR_H - 14, SCR_W, 14, C_BAR);
  uiSmall();
  D.setTextColor(color);
  D.setTextDatum(middle_center);
  D.drawString(uiClip(text, SCR_W - 4), SCR_W / 2, SCR_H - 7);
  D.setTextDatum(top_left);
}
// Centered text, word-wrapped to the screen width. Returns the y below it.
int uiCenter(const String& s, int y, uint16_t color = C_WHITE) {
  uiFont();
  D.setTextColor(color);
  D.setTextDatum(top_center);
  for (auto& l : uiWrap(s, SCR_W - 10)) { if (y + 16 > SCR_H - 14) break; D.drawString(l, SCR_W / 2, y); y += 16; }
  D.setTextDatum(top_left);
  return y;
}
void uiMessage(const String& title, const String& l1, const String& l2 = "", uint16_t color = C_BLUE, const String& footer = "") {
  uiHeader(title, color);
  // Short messages sit at the usual height; long ones flow down and wrap.
  uiFont();
  int lines = uiWrap(l1, SCR_W - 10).size() + (l2.length() ? uiWrap(l2, SCR_W - 10).size() : 0);
  int y = lines <= 2 ? 42 : 26;
  y = uiCenter(l1, y);
  if (l2.length()) uiCenter(l2, y + (lines <= 2 ? 6 : 2), C_LGREY);
  if (footer.length()) uiFooter(footer);
}
void uiBattery(int x, int y) {
  int lvl = M5.Power.getBatteryLevel();
  if (lvl < 0) return;
  uiSmall();
  uint16_t c = lvl > 50 ? C_GREEN : lvl > 20 ? C_YELLOW : C_RED;
  D.drawRect(x, y, 18, 8, C_LGREY);
  D.fillRect(x + 18, y + 2, 2, 4, C_LGREY);
  D.fillRect(x + 1, y + 1, (16 * constrain(lvl, 0, 100)) / 100, 6, c);
}

// Generic scrolling list. Returns selected index or -1 on ESC. `tick` runs every iteration (network pump).
typedef void (*TickFn)();
int uiList(const String& title, const std::vector<String>& items, int sel, uint16_t color, TickFn tick, const String& footer = "ENTER select  ` back") {
  const int rowH = 16, top = 22, rows = max(1, (SCR_H - top - 14) / rowH);
  int topIdx = max(0, sel - rows + 1);
  bool redraw = true;
  waitRelease();
  while (true) {
    if (redraw) {
      uiHeader(title, color);
      uiFont();
      for (int i = 0; i < rows && topIdx + i < (int)items.size(); i++) {
        int idx = topIdx + i, y = top + i * rowH;
        if (idx == sel) D.fillRect(0, y, SCR_W, rowH, C_SEL);
        D.setTextColor(idx == sel ? C_WHITE : C_LGREY);
        D.drawString(uiClip(items[idx], SCR_W - 12), 6, y);
      }
      if (items.size() > (size_t)rows) {
        int h = max(8, (rows * (SCR_H - 36)) / (int)items.size());
        int y = top + ((SCR_H - 36 - h) * sel) / max(1, (int)items.size() - 1);
        D.fillRect(SCR_W - 3, y, 3, h, C_GREY);
      }
      uiFooter(footer);
      redraw = false;
    }
    scanKeys();
    if (tick) { tick(); if (abortUi) return -1; }
    int k = menuKey();
    if (k == K_UP || k == K_W) { sel = (sel - 1 + items.size()) % items.size(); redraw = true; click(); }
    else if (k == K_DOWN || k == K_S) { sel = (sel + 1) % items.size(); redraw = true; click(); }
    else if (k == K_ENTER) { click(); waitRelease(); return sel; }
    else if (k == K_GRAVE || k == K_BKSP) { click(); waitRelease(); return -1; }
    else if (k >= K_1 && k <= K_9 && (k - K_1) < (int)items.size()) { sel = k - K_1; click(); waitRelease(); return sel; }
    if (sel < topIdx) { topIdx = sel; redraw = true; }
    if (sel >= topIdx + rows) { topIdx = sel - rows + 1; redraw = true; }
    delay(8);
  }
}

// Single-line text input. Returns false on ESC.
bool uiTextInput(const String& title, const String& prompt, String& value, bool masked = false) {
  waitRelease();
  bool redraw = true;
  while (true) {
    if (redraw) {
      uiHeader(title, C_PURPLE);
      uiFont();
      D.setTextColor(C_YELLOW);
      D.setTextDatum(top_center);
      D.drawString(uiClip(prompt, SCR_W - 10), SCR_W / 2, 26);
      D.setTextDatum(top_left);
      D.drawRect(6, 54, SCR_W - 12, 24, C_LGREY);
      D.setTextColor(C_WHITE);
      String shown = value;
      if (masked) { shown = ""; for (size_t i = 0; i < value.length(); i++) shown += (i + 1 == value.length()) ? value[i] : '*'; }
      while (shown.length() && D.textWidth(shown + "_") > SCR_W - 24) shown.remove(0, 1);   // keep the end visible
      D.drawString(shown + "_", 11, 58);
      uiFooter("ENTER ok   DEL erase   fn+` cancel");
      redraw = false;
    }
    scanKeys();
    uint64_t e = pressedEdges() & ~MOD_KEYS;
    int k = menuKey();
    if (k == K_ENTER) { waitRelease(); return true; }
    if (k == K_GRAVE && held(K_FN)) { waitRelease(); return false; }
    if (k == K_BKSP) { if (value.length()) value.remove(value.length() - 1); redraw = true; continue; }
    if (e && k >= 0 && k != K_ENTER && k != K_BKSP) {
      char c = keyChar(k, held(K_SHIFT));
      if (k == K_TAB) c = 0;
      if (c && value.length() < 63) { value += c; redraw = true; }
    }
    delay(8);
  }
}

// ---------------------------------------------------------------- Wi-Fi setup
bool connectWifi(const String& ssid, const String& pass, uint32_t timeoutMs) {
  WiFi.mode(WIFI_STA);
  WiFi.begin(ssid.c_str(), pass.c_str());
  uint32_t t0 = millis();
  int dots = 0;
  while (WiFi.status() != WL_CONNECTED && millis() - t0 < timeoutMs) {
    delay(250);
    D.fillRect(0, 90, SCR_W, 16, C_BG);
    String d; for (int i = 0; i < (dots % 4); i++) d += ".";
    uiCenter(d, 90, C_CYAN);
    dots++;
    scanKeys();
    if (held(K_GRAVE) && held(K_FN)) break;
  }
  return WiFi.status() == WL_CONNECTED;
}

bool wifiSetup() {
  while (true) {
    WiFi.disconnect(true, true);
    delay(100);
    WiFi.mode(WIFI_STA);
    uiMessage("WI-FI SETUP", "Scanning networks...", "2.4 GHz only", C_BLUE);
    int n = WiFi.scanNetworks();
    std::vector<String> names, labels;
    for (int i = 0; i < n && names.size() < 30; i++) {
      String s = WiFi.SSID(i);
      if (!s.length()) continue;
      bool dup = false; for (auto& x : names) if (x == s) dup = true;
      if (dup) continue;
      names.push_back(s);
      String bars = WiFi.RSSI(i) > -55 ? "[###]" : WiFi.RSSI(i) > -70 ? "[## ]" : "[#  ]";
      String lab = s.substring(0, 20);
      labels.push_back(bars + " " + lab + (WiFi.encryptionType(i) == WIFI_AUTH_OPEN ? "" : " *"));
    }
    WiFi.scanDelete();
    names.push_back(""); labels.push_back("[ Rescan ]");
    names.push_back("\x01"); labels.push_back("[ Hidden network... ]");
    names.push_back("\x02"); labels.push_back("[ Skip: USB keyboard mode ]");
    int sel = uiList("SELECT WI-FI", labels, 0, C_BLUE, nullptr, "; . move   ENTER select");
    if (sel < 0 || names[sel] == "") continue;
    String ssid = names[sel];
    if (ssid == "\x02") return false;
    if (ssid == "\x01") { ssid = ""; if (!uiTextInput("HIDDEN NETWORK", "Network name (SSID)", ssid)) continue; }
    String pass = "";
    if (!uiTextInput("PASSWORD", ssid.substring(0, 24), pass, false)) continue;
    uiMessage("CONNECTING", ssid, "fn+` to cancel", C_BLUE);
    if (connectWifi(ssid, pass, 15000)) {
      wifiSsid = ssid; wifiPass = pass; saveWifi();
      beep(2000, 80); delay(90); beep(3000, 80);
      return true;
    }
    uiMessage("FAILED", "Could not connect.", "Wrong password or 5 GHz?", C_RED);
    beep(800, 300);
    delay(2200);
  }
}

// ---------------------------------------------------------------- help text
const char* HELP_TEXT[] = {
  "#CARDPUTER REMOTE " FW_VERSION " - KEYMAP",
  "Two modes. TAB / fn+TAB switches.",
  "#VIEW MODE (keys control the view)",
  " = -     zoom in / out (to 24x)",
  " SPACE   zoom reset 1x",
  " ENTER   READ ZOOM at text caret",
  " ; . , / pan up/down/left/right",
  " F       follow: off/mouse/caret",
  " 1 sharp 2 color 3 aspect",
  " 4 window-focus 5 fps 6 cursor",
  " P pause  B brightness  M monitor",
  " I info   0/9 speaker vol",
  " ` or DEL  exit (asks first)",
  "#REMOTE MODE (keys type on computer)",
  " All keys type. Aa=Shift",
  " ctrl=Control opt=Option alt=Cmd",
  " (Windows PC: opt=Win alt=Alt)",
  " (swap opt/cmd in settings)",
  " Hold modifiers: cmd+TAB works",
  "#FN LAYER (both modes)",
  " fn tap      arrows: MOUSE<>KEYS",
  " fn+;.,/     mouse move / arrows",
  "  +Aa fast/select  +ctrl slow",
  " fn+ENTER    left click (hold=drag)",
  " fn+'        right click",
  " fn+\\        middle click",
  " fn+L        drag lock on/off",
  " fn+[ ]      scroll up / down",
  "  (+Aa = scroll sideways)",
  " fn+`        Escape",
  " fn+DEL      forward delete",
  " fn+SPACE    Spotlight   fn+A cmd+Tab",
  " fn+= - 0 9  zoom in/out/reset/read",
  " fn+1..5     sharp/color/asp/win/fps",
  " fn+6 7 8    mute / vol- / vol+",
  " fn+F M P B I  follow/mon/pause/",
  "             bright/info",
  " fn+G air mouse (gyro)",
  " fn+S screenshot to Desktop",
  " fn+X cursor  fn+R refresh",
  " fn+T Mission Control fn+D desktop",
  " fn+Q quick actions menu",
  " fn+C command console",
  " fn+K settings   fn+H this help",
  " fn+TAB  VIEW <> REMOTE",
  "#REAL FN / GLOBE KEY",
  " Aa+fn tap   arm real fn (1 key)",
  "  then ;.,/  PgUp PgDn Home End",
  "  then 1..0 - =  F1..F12",
  "  then DEL   forward delete",
  "  then F/E/A/C/N/Q  Globe combos",
  " Aa+fn twice Globe key itself",
  "#CONSOLE (fn+C)",
  " type 'help' for all commands:",
  " open quit apps url search vol",
  " type keys clip copy say lock",
  " shot dark battery calc sh ...",
  " fn+; fn+. history  fn+, fn+/ scroll",
  "#USB MODE",
  " Works as a USB keyboard+mouse",
  " with the same keymap, no Wi-Fi.",
  " fn+TAB exits USB mode.",
  "#CLAUDE MODE (home: C)",
  " Chat with Claude and run Claude",
  " Code sessions on the computer. TAB",
  " switches Chat/Code; H there for",
  " its own keys.",
};
const int HELP_LINES = sizeof(HELP_TEXT) / sizeof(HELP_TEXT[0]);

// Scrollable text pager. Lines starting with '#' are section headings. Long lines wrap
// (continuations are indented) so nothing runs off the screen.
void uiPager(const char* const* text, int count, uint16_t headBg, TickFn tick) {
  uiSmall();
  std::vector<String> lines; std::vector<bool> head;
  for (int i = 0; i < count; i++) {
    bool h = text[i][0] == '#';
    String s = h ? String(text[i] + 1) : String(text[i]);
    auto w = uiWrap(s, SCR_W - 4);
    for (size_t j = 0; j < w.size(); j++) { lines.push_back(j ? "  " + w[j] : w[j]); head.push_back(h); }
  }
  const int N = lines.size();
  const int rows = max(1, (SCR_H - 9) / 9);
  int top = 0;
  bool redraw = true;
  waitRelease();
  while (true) {
    if (redraw) {
      videoVisible = false;
      D.fillScreen(C_BG);
      uiSmall();
      for (int i = 0; i < rows && top + i < N; i++) {
        if (head[top + i]) { D.fillRect(0, i * 9, SCR_W, 9, headBg); D.setTextColor(C_YELLOW); }
        else D.setTextColor(C_WHITE);
        D.drawString(lines[top + i], 2, i * 9 + 1);
      }
      D.fillRect(0, SCR_H - 9, SCR_W, 9, C_BAR);
      D.setTextColor(C_LGREY);
      D.drawString(uiClip(String("; . scroll   ` close   ") + (top + 1) + "/" + N, SCR_W - 4), 2, SCR_H - 8);
      redraw = false;
    }
    scanKeys();
    if (tick) { tick(); if (abortUi) return; }
    int k = menuKey();
    if (k == K_UP && top > 0) { top--; redraw = true; }
    else if (k == K_DOWN && top < N - rows) { top++; redraw = true; }
    else if (k == K_LEFT) { top = max(0, top - rows); redraw = true; }
    else if (k == K_RIGHT || k == K_SPACE) { top = max(0, min(N - rows, top + rows)); redraw = true; }
    else if (k == K_GRAVE || k == K_BKSP || k == K_ENTER || k == K_H) { waitRelease(); return; }
    delay(8);
  }
}
void uiHelp(TickFn tick) { uiPager(HELP_TEXT, HELP_LINES, C_DGREEN, tick); }

// ---------------------------------------------------------------- settings
bool requestForget = false, requestWifiReset = false, requestPairNew = false;

void uiSettings(TickFn tick, bool fromHome) {
  const char* routes[] = {"Wi-Fi", "Auto (USB if plugged)", "USB cable"};
  const int dims[] = {0, 15, 30, 60, 120};
  int sel = 0;
  while (true) {
    std::vector<String> it;
    it.push_back("Mouse speed     < " + String(cfg.mouseSpeed) + " >");
    it.push_back("Scroll speed    < " + String(cfg.scrollSpeed) + " >");
    it.push_back("Air mouse sens  < " + String(cfg.airSens) + " >");
    it.push_back(String("Air mouse hold  < ") + (cfg.airHold ? "upright" : "flat") + " >");
    it.push_back(String("Air invert X    < ") + (cfg.airInvX ? "on" : "off") + " >");
    it.push_back(String("Air invert Y    < ") + (cfg.airInvY ? "on" : "off") + " >");
    it.push_back(String("Key click sound < ") + (cfg.keySound ? "on" : "off") + " >");
    it.push_back("Speaker volume  < " + String((cfg.volume * 100) / 255) + "% >");
    it.push_back("Brightness      < " + String((cfg.brightness * 100) / 255) + "% >");
    it.push_back(String("opt/alt keys    < ") + (cfg.swapOptCmd ? "Cmd/Option" : "Option/Cmd") + " >");
    it.push_back(String("Input via       < ") + routes[cfg.inputRoute] + " >");
    it.push_back(String("Auto-connect    < ") + (cfg.autoConnect ? "on" : "off") + " >");
    it.push_back(String("Start in        < ") + (cfg.startRemote ? "REMOTE" : "VIEW") + " >");
    it.push_back("Dim screen after< " + (cfg.dimSecs ? String(cfg.dimSecs) + "s" : String("never")) + " >");
    it.push_back(String("Mode badge      < ") + (cfg.modeBadge ? "on" : "off") + " >");
    it.push_back(String("At startup      < ") + (cfg.bootClaude ? "Claude" : "Remote") + " >");
    it.push_back(String("Flip screen     < ") + (cfg.flipScreen ? "on" : "off") + " >");
    if (fromHome) {
      it.push_back("Pair with another computer");
      it.push_back("Forget paired computer");
      it.push_back("Change Wi-Fi network");
    }
    it.push_back("Device: " + devName);

    // inline list with left/right adjust
    const int rowH = 16, top = 22, rows = max(1, (SCR_H - top - 14) / rowH);
    int topIdx = max(0, sel - rows + 1);
    uiHeader("SETTINGS", C_PURPLE);
    uiFont();
    for (int i = 0; i < rows && topIdx + i < (int)it.size(); i++) {
      int idx = topIdx + i, y = top + i * rowH;
      if (idx == sel) D.fillRect(0, y, SCR_W, rowH, C_SEL);
      D.setTextColor(idx == sel ? C_WHITE : C_LGREY);
      D.drawString(uiClip(it[idx], SCR_W - 8), 4, y);
    }
    uiFooter(", / change   ENTER toggle   ` save");
    waitRelease();
    int k = -1;
    while (k < 0) { scanKeys(); if (tick) { tick(); if (abortUi) { saveSettings(); return; } } k = menuKey(); delay(8); }
    int dir = (k == K_RIGHT || k == K_ENTER) ? 1 : (k == K_LEFT) ? -1 : 0;
    if (k == K_UP) { sel = (sel - 1 + it.size()) % it.size(); continue; }
    if (k == K_DOWN) { sel = (sel + 1) % it.size(); continue; }
    if (k == K_GRAVE || k == K_BKSP) { saveSettings(); applyBrightness(); M5Cardputer.Speaker.setVolume(cfg.volume); return; }
    if (!dir) continue;
    click();
    switch (sel) {
      case 0: cfg.mouseSpeed = constrain(cfg.mouseSpeed + dir, 1, 10); break;
      case 1: cfg.scrollSpeed = constrain(cfg.scrollSpeed + dir, 1, 10); break;
      case 2: cfg.airSens = constrain(cfg.airSens + dir, 1, 10); break;
      case 3: cfg.airHold ^= 1; break;
      case 4: cfg.airInvX = !cfg.airInvX; break;
      case 5: cfg.airInvY = !cfg.airInvY; break;
      case 6: cfg.keySound = !cfg.keySound; break;
      case 7: cfg.volume = constrain((int)cfg.volume + dir * 25, 0, 255); M5Cardputer.Speaker.setVolume(cfg.volume); beep(2500, 40); break;
      case 8: cfg.brightness = constrain((int)cfg.brightness + dir * 24, 16, 255); applyBrightness(); break;
      case 9: cfg.swapOptCmd = !cfg.swapOptCmd; break;
      case 10: cfg.inputRoute = (cfg.inputRoute + 3 + dir) % 3; break;
      case 11: cfg.autoConnect = !cfg.autoConnect; break;
      case 12: cfg.startRemote = !cfg.startRemote; break;
      case 13: { int i = 0; for (int j = 0; j < 5; j++) if (dims[j] == cfg.dimSecs) i = j; cfg.dimSecs = dims[(i + 5 + dir) % 5]; } break;
      case 14: cfg.modeBadge = !cfg.modeBadge; break;
      case 15: cfg.bootClaude = !cfg.bootClaude; break;
      case 16:
        cfg.flipScreen = !cfg.flipScreen;
        applyRotation();
        if (osd.width() != SCR_W) { osd.deleteSprite(); osd.createSprite(SCR_W, 18); osd.setFont(&fonts::Font2); }
        break;
      default:
        if (fromHome && k == K_ENTER) {
          if (sel == 17) { requestPairNew = true; saveSettings(); return; }
          if (sel == 18) { requestForget = true; saveSettings(); return; }
          if (sel == 19) { requestWifiReset = true; saveSettings(); return; }
        }
        break;
    }
  }
}

// Yes/no prompt. Returns true on ENTER.
bool uiConfirm(const String& title, const String& l1, const String& l2, uint16_t color, TickFn tick) {
  uiMessage(title, l1, l2, color, "ENTER yes    ` no");
  waitRelease();
  while (true) {
    scanKeys();
    if (tick) { tick(); if (abortUi) return false; }
    int k = menuKey();
    if (k == K_ENTER || k == K_Y) { waitRelease(); return true; }
    if (k == K_GRAVE || k == K_BKSP || k == K_N) { waitRelease(); return false; }
    delay(8);
  }
}
