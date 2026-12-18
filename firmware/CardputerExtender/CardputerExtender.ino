// Cardputer Wi-Fi Extender (M5Stack Cardputer / Cardputer ADV)
//
// Joins an existing Wi-Fi network ("Internet") and shares it on its own hotspot through NAT
// (lwIP NAPT), like a travel router. Everything is set up from the keyboard:
//   S  choose the Internet network (scan, pick, type password)
//   A  hotspot settings (name, password, max devices, DNS)
//   P  show / hide the hotspot password      D  list connected devices
//   R  reconnect                              H  help
//
// Settings are kept in flash (Preferences "cpext").

#include <M5Cardputer.h>
#include <WiFi.h>
#include <Preferences.h>
#include "esp_wifi.h"
#include "esp_netif.h"
#include "esp_mac.h"

#define FW_VERSION "1.0"
auto& D = M5Cardputer.Display;
M5Canvas cv(&M5Cardputer.Display);
Preferences prefs;

// ---------------------------------------------------------------- colours
#define C_BG     0x0000
#define C_BAR    0x18E3
#define C_WHITE  0xFFFF
#define C_LGREY  0xBDF7
#define C_GREY   0x7BEF
#define C_ACCENT 0xFC60      // orange
#define C_GREEN  0x07E0
#define C_RED    0xF800
#define C_YELLOW 0xFFE0
#define C_CYAN   0x07FF
#define C_BLUE   0x34DF
#define C_SEL    0x2945

// ---------------------------------------------------------------- settings
struct Cfg {
  String staSsid, staPass;
  String apSsid, apPass;
  uint8_t maxClients = 8;
  uint8_t dnsMode = 0;          // 0 = same as the Internet network, 1 = 1.1.1.1, 2 = 8.8.8.8
  uint8_t brightness = 120;
  bool flip = false;
} cfg;

const char* DNS_LABEL[] = { "Same as Internet", "Cloudflare 1.1.1.1", "Google 8.8.8.8" };

String macSuffix() {
  uint8_t m[6]; esp_read_mac(m, ESP_MAC_WIFI_SOFTAP);
  char b[8]; snprintf(b, sizeof b, "%02X%02X", m[4], m[5]);
  return b;
}
String randomPass() {
  const char* a = "abcdefghjkmnpqrstuvwxyz23456789";   // no look-alikes
  String s; for (int i = 0; i < 10; i++) s += a[esp_random() % 31];
  return s;
}
void loadCfg() {
  prefs.begin("cpext", true);
  bool hasPass = prefs.isKey("ap_pass");
  cfg.staSsid = prefs.getString("sta_ssid", "");
  cfg.staPass = prefs.getString("sta_pass", "");
  cfg.apSsid = prefs.getString("ap_ssid", "");
  cfg.apPass = prefs.getString("ap_pass", "");
  cfg.maxClients = prefs.getUChar("ap_max", 8);
  cfg.dnsMode = prefs.getUChar("dns", 0);
  cfg.brightness = prefs.getUChar("bright", 120);
  cfg.flip = prefs.getBool("flip", false);
  prefs.end();
  if (!cfg.apSsid.length()) cfg.apSsid = "Cardputer-" + macSuffix();
  if (cfg.apPass.length() && cfg.apPass.length() < 8) cfg.apPass = "";
  if (!hasPass) cfg.apPass = randomPass();      // first boot: secure by default
}
void saveCfg() {
  prefs.begin("cpext", false);
  prefs.putString("sta_ssid", cfg.staSsid);
  prefs.putString("sta_pass", cfg.staPass);
  prefs.putString("ap_ssid", cfg.apSsid);
  prefs.putString("ap_pass", cfg.apPass);
  prefs.putUChar("ap_max", cfg.maxClients);
  prefs.putUChar("dns", cfg.dnsMode);
  prefs.putUChar("bright", cfg.brightness);
  prefs.putBool("flip", cfg.flip);
  prefs.end();
}

// ---------------------------------------------------------------- screen
int W() { return D.width(); }
int H() { return D.height(); }
void applyRotation() {
  // Landscape, keyboard at the bottom (some library versions add their own quarter turn).
  D.setRotation(cfg.flip ? 3 : 1);
  if (D.width() < D.height()) D.setRotation(cfg.flip ? 2 : 0);
  cv.deleteSprite();
  cv.setColorDepth(16);
  cv.createSprite(D.width(), D.height());
}
void beep(int f, int ms) { M5Cardputer.Speaker.tone(f, ms); }

String clip(const String& s, int px) {
  if (cv.textWidth(s) <= px) return s;
  String t = s;
  while (t.length() > 1 && cv.textWidth(t + "..") > px) t.remove(t.length() - 1);
  return t + "..";
}
void header(const String& title, uint16_t col) {
  cv.fillSprite(C_BG);
  cv.fillRect(0, 0, W(), 18, col);
  cv.setFont(&fonts::Font2);
  cv.setTextColor(C_BG);
  cv.setTextDatum(middle_left);
  cv.drawString(clip(title, W() - 46), 5, 9);
  // battery
  int lvl = M5Cardputer.Power.getBatteryLevel();
  cv.setFont(&fonts::Font0);
  cv.setTextDatum(middle_right);
  if (lvl >= 0) cv.drawString(String(lvl) + "%", W() - 4, 9);
  cv.setTextDatum(top_left);
}
void footer(const String& s) {
  cv.fillRect(0, H() - 13, W(), 13, C_BAR);
  cv.setFont(&fonts::Font0);
  cv.setTextColor(C_LGREY);
  cv.setTextDatum(middle_center);
  cv.drawString(clip(s, W() - 4), W() / 2, H() - 6);
  cv.setTextDatum(top_left);
}
void push() { cv.pushSprite(0, 0); }

// ---------------------------------------------------------------- keyboard
// Returns one key event: printable char, or a code below.
enum { K_NONE = 0, K_ENTER = 1000, K_DEL, K_TAB, K_UP, K_DOWN, K_LEFT, K_RIGHT, K_ESC };
int readKey() {
  M5Cardputer.update();
  if (!M5Cardputer.Keyboard.isChange() || !M5Cardputer.Keyboard.isPressed()) return K_NONE;
  auto& ks = M5Cardputer.Keyboard.keysState();
  if (ks.enter) return K_ENTER;
  if (ks.del) return K_DEL;
  if (ks.tab) return K_TAB;
  if (ks.word.empty()) return K_NONE;
  char c = ks.word.back();
  if (ks.fn) {
    if (c == ';') return K_UP;
    if (c == '.') return K_DOWN;
    if (c == ',') return K_LEFT;
    if (c == '/') return K_RIGHT;
    if (c == '`') return K_ESC;
  }
  return (unsigned char)c;
}
// Menu navigation: ; . , / also work without fn, ` = back.
int navKey(int k) {
  if (k == ';') return K_UP;
  if (k == '.') return K_DOWN;
  if (k == ',') return K_LEFT;
  if (k == '/') return K_RIGHT;
  if (k == '`' || k == K_DEL) return K_ESC;
  return k;
}

// Single-line text input. TAB or fn+` cancels. Returns false on cancel.
bool textInput(const String& title, const String& prompt, String& value, bool secret, int minLen = 0, int maxLen = 63) {
  String v = value;
  bool show = !secret;
  String err;
  while (true) {
    header(title, C_BLUE);
    cv.setFont(&fonts::Font0);
    cv.setTextColor(C_LGREY);
    cv.drawString(clip(prompt, W() - 8), 4, 24);
    cv.drawRect(3, 38, W() - 6, 22, C_LGREY);
    cv.setFont(&fonts::Font2);
    cv.setTextColor(C_WHITE);
    String shown = v;
    if (!show) { shown = ""; for (size_t i = 0; i < v.length(); i++) shown += (i + 1 == v.length()) ? v[i] : '*'; }
    while (shown.length() && cv.textWidth(shown + "_") > W() - 14) shown.remove(0, 1);
    cv.drawString(shown + "_", 8, 41);
    cv.setFont(&fonts::Font0);
    if (err.length()) { cv.setTextColor(C_RED); cv.drawString(clip(err, W() - 8), 4, 66); }
    else { cv.setTextColor(C_GREY); cv.drawString(String(v.length()) + " chars" + (secret ? "   fn+P show/hide" : ""), 4, 66); }
    footer("ENTER ok   DEL erase   TAB cancel");
    push();
    int k = K_NONE;
    while ((k = readKey()) == K_NONE) delay(10);
    auto& ks = M5Cardputer.Keyboard.keysState();
    if (k == K_TAB || k == K_ESC) return false;
    if (k == K_ENTER) {
      if ((int)v.length() < minLen && !(minLen == 8 && v.length() == 0 && secret && title.startsWith("HOTSPOT"))) {
        err = "At least " + String(minLen) + " characters"; beep(800, 120); continue;
      }
      value = v; return true;
    }
    if (k == K_DEL) { if (v.length()) v.remove(v.length() - 1); err = ""; continue; }
    if (ks.fn && (k == 'p' || k == 'P')) { show = !show; continue; }
    if (k >= 32 && k < 127 && (int)v.length() < maxLen) { v += (char)k; err = ""; }
  }
}

// Scrollable list. Returns the index, or -1 on back.
typedef void (*TickFn)();
int listPick(const String& title, const std::vector<String>& items, int sel, uint16_t col, const String& foot, TickFn tick = nullptr) {
  const int rowH = 16, top = 21;
  int rows = max(1, (H() - top - 14) / rowH);
  int first = 0;
  uint32_t lastDraw = 0;
  bool dirty = true;
  while (true) {
    if (sel < first) first = sel;
    if (sel >= first + rows) first = sel - rows + 1;
    if (dirty || millis() - lastDraw > 1000) {
      header(title, col);
      cv.setFont(&fonts::Font2);
      for (int r = 0; r < rows && first + r < (int)items.size(); r++) {
        int i = first + r, y = top + r * rowH;
        if (i == sel) cv.fillRect(0, y, W(), rowH, C_SEL);
        cv.setTextColor(i == sel ? C_WHITE : C_LGREY);
        cv.drawString(clip(items[i], W() - 12), 5, y);
      }
      if ((int)items.size() > rows) {
        int h = max(6, rows * rows * rowH / (int)items.size());
        int y = top + (rows * rowH - h) * sel / max(1, (int)items.size() - 1);
        cv.fillRect(W() - 3, y, 3, h, C_GREY);
      }
      footer(foot);
      push();
      lastDraw = millis(); dirty = false;
    }
    if (tick) tick();
    int k = navKey(readKey());
    if (k == K_UP && sel > 0) { sel--; dirty = true; }
    else if (k == K_DOWN && sel < (int)items.size() - 1) { sel++; dirty = true; }
    else if (k == K_LEFT) { sel = max(0, sel - rows); dirty = true; }
    else if (k == K_RIGHT) { sel = min((int)items.size() - 1, sel + rows); dirty = true; }
    else if (k == K_ENTER) return sel;
    else if (k == K_ESC || k == K_TAB) return -1;
    delay(10);
  }
}

void toast(const String& title, const String& l1, const String& l2, uint16_t col, int ms = 1600) {
  header(title, col);
  cv.setFont(&fonts::Font2);
  cv.setTextColor(C_WHITE);
  cv.setTextDatum(top_center);
  cv.drawString(clip(l1, W() - 8), W() / 2, 44);
  cv.setTextColor(C_LGREY);
  cv.drawString(clip(l2, W() - 8), W() / 2, 64);
  cv.setTextDatum(top_left);
  push();
  delay(ms);
}

// ---------------------------------------------------------------- networking
IPAddress apIP(192, 168, 4, 1), apMask(255, 255, 255, 0), apLease(192, 168, 4, 2);
volatile bool staGotIP = false, staEvent = false, apStarted = false;
volatile uint8_t lastDiscReason = 0;
bool natOn = false;
uint32_t staSince = 0;

IPAddress dnsForClients() {
  if (cfg.dnsMode == 1) return IPAddress(1, 1, 1, 1);
  if (cfg.dnsMode == 2) return IPAddress(8, 8, 8, 8);
  IPAddress d = WiFi.STA.dnsIP(0);
  return (d == IPAddress(0, 0, 0, 0)) ? IPAddress(8, 8, 8, 8) : d;
}

// Tell the hotspot's DHCP server which DNS server to hand out.
void applyApDns() {
  esp_netif_t* ap = WiFi.AP.netif();
  if (!ap) return;
  IPAddress d = dnsForClients();
  esp_netif_dns_info_t dns = {};
  dns.ip.type = ESP_IPADDR_TYPE_V4;
  dns.ip.u_addr.ip4.addr = (uint32_t)d;
  esp_netif_dhcps_stop(ap);
  esp_netif_set_dns_info(ap, ESP_NETIF_DNS_MAIN, &dns);
  uint8_t offer = 0x02;   // OFFER_DNS
  esp_netif_dhcps_option(ap, ESP_NETIF_OP_SET, ESP_NETIF_DOMAIN_NAME_SERVER, &offer, sizeof(offer));
  esp_netif_dhcps_start(ap);
}

void onNet(arduino_event_id_t e, arduino_event_info_t info) {
  switch (e) {
    case ARDUINO_EVENT_WIFI_STA_GOT_IP: staGotIP = true; staEvent = true; break;
    case ARDUINO_EVENT_WIFI_STA_LOST_IP: staGotIP = false; staEvent = true; break;
    case ARDUINO_EVENT_WIFI_STA_DISCONNECTED:
      staGotIP = false; staEvent = true; lastDiscReason = info.wifi_sta_disconnected.reason; break;
    case ARDUINO_EVENT_WIFI_AP_START: apStarted = true; break;
    case ARDUINO_EVENT_WIFI_AP_STOP: apStarted = false; break;
    default: break;
  }
}

void startHotspot() {
  WiFi.AP.begin();
  WiFi.AP.config(apIP, apIP, apMask, apLease, IPAddress(8, 8, 8, 8));
  WiFi.AP.create(cfg.apSsid.c_str(), cfg.apPass.length() ? cfg.apPass.c_str() : nullptr, 1, 0, cfg.maxClients);
  WiFi.AP.waitStatusBits(ESP_NETIF_STARTED_BIT, 2000);
  natOn = false;
}
void connectInternet() {
  WiFi.STA.disconnect();
  staGotIP = false; lastDiscReason = 0;
  if (!cfg.staSsid.length()) return;
  WiFi.begin(cfg.staSsid.c_str(), cfg.staPass.length() ? cfg.staPass.c_str() : nullptr);
  staSince = millis();
}
// Called from loop: turn NAT on/off with the upstream link.
void netTick() {
  if (!staEvent) return;
  staEvent = false;
  if (staGotIP) {
    if (!natOn) natOn = WiFi.AP.enableNAPT(true);
    applyApDns();
    beep(2600, 60);
  } else if (natOn) {
    WiFi.AP.enableNAPT(false);
    natOn = false;
  }
}

String reasonText(uint8_t r) {
  switch (r) {
    case 0: return "";
    case 2: case 15: case 202: case 204: return "wrong password?";
    case 201: return "network not found";
    case 203: return "rejected (MAC filter?)";
    case 8: return "left the network";
    default: return "error " + String(r);
  }
}

struct ClientRow { String mac, ip; int rssi; };
std::vector<ClientRow> clients() {
  std::vector<ClientRow> out;
  wifi_sta_list_t list = {};
  if (esp_wifi_ap_get_sta_list(&list) != ESP_OK) return out;
  esp_netif_pair_mac_ip_t pairs[ESP_WIFI_MAX_CONN_NUM] = {};
  for (int i = 0; i < list.num; i++) memcpy(pairs[i].mac, list.sta[i].mac, 6);
  esp_netif_t* ap = WiFi.AP.netif();
  if (ap && list.num) esp_netif_dhcps_get_clients_by_mac(ap, list.num, pairs);
  for (int i = 0; i < list.num; i++) {
    char m[18]; const uint8_t* a = list.sta[i].mac;
    snprintf(m, sizeof m, "%02X:%02X:%02X:%02X:%02X:%02X", a[0], a[1], a[2], a[3], a[4], a[5]);
    ClientRow r; r.mac = m; r.rssi = list.sta[i].rssi;
    r.ip = pairs[i].ip.addr ? IPAddress(pairs[i].ip.addr).toString() : String("(no IP yet)");
    out.push_back(r);
  }
  return out;
}

// ---------------------------------------------------------------- screens
bool showPass = false;

String bars(int rssi) {
  int n = rssi >= -55 ? 4 : rssi >= -65 ? 3 : rssi >= -75 ? 2 : rssi >= -85 ? 1 : 0;
  String s; for (int i = 0; i < 4; i++) s += i < n ? '|' : '.';
  return s;
}

void drawHome() {
  bool up = staGotIP && WiFi.STA.connected();
  header("WI-FI EXTENDER", up ? C_GREEN : (cfg.staSsid.length() ? C_ACCENT : C_GREY));
  cv.setFont(&fonts::Font0);
  int y = 22;
  // Internet side
  cv.setTextColor(C_YELLOW); cv.drawString("INTERNET", 4, y);
  cv.setTextColor(C_WHITE);
  if (!cfg.staSsid.length()) {
    cv.drawString("not set - press S to choose a network", 58, y);
  } else {
    String st;
    if (up) st = cfg.staSsid + "  " + bars(WiFi.RSSI()) + " " + String(WiFi.RSSI()) + "dBm";
    else st = cfg.staSsid + "  connecting...";
    cv.drawString(clip(st, W() - 62), 58, y);
  }
  y += 10;
  cv.setTextColor(C_GREY);
  if (up) cv.drawString(clip("IP " + WiFi.STA.localIP().toString() + "  ch " + String(WiFi.channel()) + "  NAT " + (natOn ? "on" : "off"), W() - 62), 58, y);
  else if (cfg.staSsid.length()) {
    String r = reasonText(lastDiscReason);
    cv.setTextColor(r.length() ? C_RED : C_GREY);
    cv.drawString(clip(r.length() ? r : String("waiting for an IP address"), W() - 62), 58, y);
  }
  y += 14;
  // Hotspot side
  cv.setTextColor(C_YELLOW); cv.drawString("HOTSPOT", 4, y);
  cv.setTextColor(C_WHITE);
  cv.setFont(&fonts::Font2);
  cv.drawString(clip(cfg.apSsid, W() - 62), 58, y - 4);
  y += 14;
  cv.setFont(&fonts::Font0);
  cv.setTextColor(C_LGREY);
  String pw = !cfg.apPass.length() ? String("(open, no password)") : showPass ? cfg.apPass : String("******** (P shows)");
  cv.drawString("pass", 4, y);
  cv.setTextColor(showPass || !cfg.apPass.length() ? C_CYAN : C_GREY);
  cv.drawString(clip(pw, W() - 62), 58, y);
  y += 10;
  auto cl = clients();
  cv.setTextColor(C_LGREY);
  cv.drawString("devices", 4, y);
  cv.setTextColor(cl.empty() ? C_GREY : C_GREEN);
  cv.drawString(String(cl.size()) + " / " + String(cfg.maxClients) + "   gateway " + apIP.toString(), 58, y);
  y += 12;
  // a couple of connected devices
  cv.setTextColor(C_GREY);
  for (size_t i = 0; i < cl.size() && y < H() - 22; i++, y += 9) cv.drawString(clip(cl[i].ip + "  " + cl[i].mac, W() - 62), 58, y);
  if (!up && cfg.staSsid.length() && cl.size()) {
    cv.setTextColor(C_ACCENT);
    cv.drawString(clip("No Internet yet: devices are connected but offline", W() - 8), 4, H() - 24);
  }
  footer("S network  A hotspot  P pass  D devices  H help");
  push();
}

void scanAndChoose() {
  header("SCANNING...", C_BLUE);
  cv.setFont(&fonts::Font2); cv.setTextColor(C_LGREY);
  cv.drawString("Looking for Wi-Fi networks", 6, 40);
  push();
  int n = WiFi.scanNetworks(false, true);
  if (n <= 0) { toast("NO NETWORKS", "Nothing found nearby.", "Try again (S).", C_RED); return; }
  // sort by signal, drop duplicates and our own hotspot
  std::vector<int> idx;
  for (int i = 0; i < n; i++) {
    String s = WiFi.SSID(i);
    if (s == cfg.apSsid) continue;
    bool dup = false;
    for (int j : idx) if (WiFi.SSID(j) == s && s.length()) { dup = true; break; }
    if (!dup) idx.push_back(i);
  }
  std::sort(idx.begin(), idx.end(), [](int a, int b) { return WiFi.RSSI(a) > WiFi.RSSI(b); });
  std::vector<String> items; std::vector<String> ssids; std::vector<bool> secured;
  for (int i : idx) {
    String s = WiFi.SSID(i);
    bool sec = WiFi.encryptionType(i) != WIFI_AUTH_OPEN;
    items.push_back(bars(WiFi.RSSI(i)) + " " + (s.length() ? s : String("(hidden)")) + (sec ? "" : "  [open]"));
    ssids.push_back(s); secured.push_back(sec);
  }
  items.push_back("[ Type a network name... ]");
  WiFi.scanDelete();
  int pick = listPick("CHOOSE INTERNET WI-FI", items, 0, C_BLUE, "; . move  ENTER pick  ` back");
  if (pick < 0) return;
  String ssid, pass;
  bool sec = true;
  if (pick == (int)ssids.size() || !ssids[pick].length()) {
    if (!textInput("NETWORK NAME", "Name (SSID) of the network:", ssid, false, 1, 32)) return;
  } else { ssid = ssids[pick]; sec = secured[pick]; }
  if (sec) {
    pass = (ssid == cfg.staSsid) ? cfg.staPass : String("");
    if (!textInput("PASSWORD", "Password for " + ssid + ":", pass, true, 0, 63)) return;
  }
  cfg.staSsid = ssid; cfg.staPass = pass;
  saveCfg();
  connectInternet();
  // wait up to 15 s showing progress
  uint32_t t0 = millis();
  while (millis() - t0 < 15000 && !staGotIP) {
    header("CONNECTING", C_ACCENT);
    cv.setFont(&fonts::Font2); cv.setTextColor(C_WHITE);
    cv.drawString(clip(ssid, W() - 10), 6, 36);
    cv.setTextColor(C_GREY);
    cv.drawString(String((15000 - (millis() - t0)) / 1000) + "s", 6, 58);
    String r = reasonText(lastDiscReason);
    if (r.length()) { cv.setTextColor(C_RED); cv.drawString(clip(r, W() - 10), 6, 78); }
    footer("any key: continue in background");
    push();
    netTick();
    if (readKey() != K_NONE) return;
    delay(100);
  }
  netTick();
  if (staGotIP) toast("CONNECTED", "Internet: " + ssid, "Sharing it on " + cfg.apSsid, C_GREEN);
  else toast("NOT CONNECTED YET", reasonText(lastDiscReason).length() ? reasonText(lastDiscReason) : String("Still trying..."), "It keeps retrying in the background.", C_ACCENT, 2200);
}

void restartHotspot() {
  toast("RESTARTING HOTSPOT", "Devices reconnect with", "the new settings.", C_BLUE, 600);
  WiFi.AP.enableNAPT(false); natOn = false;
  WiFi.AP.end();
  delay(200);
  startHotspot();
  if (staGotIP) { natOn = WiFi.AP.enableNAPT(true); applyApDns(); }
}

void hotspotMenu() {
  int sel = 0;
  while (true) {
    std::vector<String> it;
    it.push_back("Name:      " + cfg.apSsid);
    it.push_back("Password:  " + (cfg.apPass.length() ? (showPass ? cfg.apPass : String("********")) : String("(open)")));
    it.push_back("New random password");
    it.push_back("Max devices:  < " + String(cfg.maxClients) + " >");
    it.push_back("DNS:  < " + String(DNS_LABEL[cfg.dnsMode]) + " >");
    it.push_back("Brightness:  < " + String(cfg.brightness * 100 / 255) + "% >");
    it.push_back(String("Flip screen:  < ") + (cfg.flip ? "on" : "off") + " >");
    sel = listPick("HOTSPOT SETTINGS", it, sel, C_ACCENT, "ENTER edit  , / change  ` back");
    if (sel < 0) return;
    bool restart = false;
    switch (sel) {
      case 0: { String s = cfg.apSsid; if (textInput("HOTSPOT NAME", "Name others will see:", s, false, 1, 32)) { cfg.apSsid = s; restart = true; } break; }
      case 1: { String s = cfg.apPass; if (textInput("HOTSPOT PASSWORD", "8+ characters, or empty for an OPEN hotspot:", s, true, 8, 63)) { cfg.apPass = s; restart = true; } break; }
      case 2: cfg.apPass = randomPass(); showPass = true; restart = true; break;
      case 3: cfg.maxClients = cfg.maxClients >= 10 ? 1 : cfg.maxClients + 1; restart = true; break;
      case 4: cfg.dnsMode = (cfg.dnsMode + 1) % 3; if (staGotIP) applyApDns(); break;
      case 5: cfg.brightness = cfg.brightness >= 240 ? 40 : cfg.brightness + 40; D.setBrightness(cfg.brightness); break;
      case 6: cfg.flip = !cfg.flip; applyRotation(); break;
    }
    saveCfg();
    if (restart) restartHotspot();
  }
}

void devicesScreen() {
  while (true) {
    auto cl = clients();
    std::vector<String> it;
    for (auto& c : cl) it.push_back(c.ip + "  " + String(c.rssi) + "dBm");
    if (it.empty()) it.push_back("(no devices connected)");
    int k = listPick("DEVICES ON HOTSPOT (" + String(cl.size()) + ")", it, 0, C_GREEN, "ENTER details  ` back");
    if (k < 0) return;
    if (k < (int)cl.size()) toast("DEVICE", cl[k].ip, cl[k].mac, C_GREEN, 2500);
  }
}

const char* HELP[] = {
  "Shares a Wi-Fi network on the",
  "Cardputer's own hotspot (NAT).",
  "",
  "S  choose the Internet Wi-Fi",
  "A  hotspot name/password/DNS",
  "P  show/hide hotspot password",
  "D  connected devices",
  "R  reconnect to the Internet",
  "",
  "Lists: ; . move  ENTER pick",
  "       ` or DEL back",
  "Typing: ENTER ok  TAB cancel",
  "        fn+P show password",
  "",
  "Up to 10 devices. Speed is",
  "roughly 5-15 Mbit/s. The hotspot",
  "uses the Internet network's",
  "channel automatically.",
  "Settings are saved in flash.",
  "v" FW_VERSION,
};
void helpScreen() {
  std::vector<String> it;
  for (auto l : HELP) it.push_back(l);
  listPick("HELP", it, 0, C_BLUE, "; . scroll   ` back");
}

// ---------------------------------------------------------------- main
void setup() {
  auto c = M5.config();
  M5Cardputer.begin(c, true);
  setCpuFrequencyMhz(240);
  loadCfg();
  saveCfg();                       // stores the generated hotspot password on first boot
  applyRotation();
  D.setBrightness(cfg.brightness);
  M5Cardputer.Speaker.setVolume(60);

  header("WI-FI EXTENDER", C_BLUE);
  cv.setFont(&fonts::Font2); cv.setTextColor(C_LGREY);
  cv.drawString("Starting hotspot...", 6, 40);
  push();

  Network.onEvent(onNet);
  WiFi.mode(WIFI_AP_STA);
  WiFi.setSleep(false);
  WiFi.setAutoReconnect(true);
  startHotspot();
  esp_wifi_set_max_tx_power(80);   // 20 dBm
  connectInternet();
}

void loop() {
  static uint32_t lastDraw = 0, lastRetry = 0;
  netTick();
  // If the link stays down, retry now and then (auto-reconnect covers most drops).
  if (cfg.staSsid.length() && !staGotIP && millis() - lastRetry > 30000 && millis() - staSince > 20000) {
    lastRetry = millis();
    connectInternet();
  }
  if (millis() - lastDraw > 1000) { drawHome(); lastDraw = millis(); }
  int k = readKey();
  if (k == K_NONE) { delay(10); return; }
  switch (k) {
    case 's': case 'S': scanAndChoose(); break;
    case 'a': case 'A': hotspotMenu(); break;
    case 'p': case 'P': showPass = !showPass; break;
    case 'd': case 'D': devicesScreen(); break;
    case 'r': case 'R': connectInternet(); toast("RECONNECTING", cfg.staSsid, "", C_ACCENT, 700); break;
    case 'h': case 'H': helpScreen(); break;
  }
  lastDraw = 0;
}
