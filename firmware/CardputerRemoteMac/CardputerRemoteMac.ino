/*
 * Cardputer Remote for Mac  —  M5Stack Cardputer ADV (and original Cardputer)
 *
 * Wireless Mac screen viewer + full keyboard / mouse remote.
 * Companion app: "Cardputer Remote.app" (menu bar app, see ../../mac).
 *
 * Inspired by "WiFi Remote Display ADV" by Engineer Zeloksa (Windows/Python),
 * re-implemented for macOS with a native app, pairing, and remote control.
 *
 * Build: board "M5Cardputer" (esp32:esp32:m5stack_cardputer), USB Mode = USB-OTG (TinyUSB).
 */
#include <M5Cardputer.h>
#include <WiFi.h>
#include <WiFiUdp.h>
#include <Preferences.h>
#include <USB.h>
#include <USBHIDKeyboard.h>
#include <USBHIDMouse.h>
#include <USBHIDConsumerControl.h>
#include <vector>
#include "mbedtls/md.h"

#include "core.h"
#include "ui.h"
#include "session.h"
#include "claude.h"

bool autoConnectPending = false;
bool bootClaudePending = false;

void splash() {
  D.fillScreen(C_BG);
  const int cx = SCR_W / 2;
  D.fillRoundRect(10, 18, SCR_W - 20, 70, 10, C_ACCENT);
  D.setFont(&fonts::Font4);
  D.setTextColor(C_BG);
  D.setTextDatum(middle_center);
  D.drawString("Cardputer", cx, 42);
  D.setFont(&fonts::Font2);
  D.drawString("REMOTE for Mac + PC", cx, 70);
  D.setTextColor(C_GREY);
  D.drawString(uiClip(String("v") + FW_VERSION + "  " + devName, SCR_W - 6), cx, 108);
  D.setTextDatum(top_left);
}

bool ensureWifi() {
  if (WiFi.status() == WL_CONNECTED) return true;
  if (wifiSsid.length()) {
    uiMessage("WI-FI", "Connecting to", wifiSsid, C_BLUE, "fn+` skip");
    if (connectWifi(wifiSsid, wifiPass, 12000)) return true;
  }
  while (!wifiSetup()) runUsbMode();   // "Skip" -> USB mode, then back to setup
  return true;
}

void afterSession() {
  // Offer a quick reconnect.
  String reason = byeReason.length() ? byeReason : "Session ended";
  uiMessage("DISCONNECTED", reason.substring(0, 28), "", C_ACCENT, "ENTER reconnect   ` home");
  beep(1000, 200);
  waitRelease();
  uint32_t t0 = millis();
  while (millis() - t0 < 20000) {
    scanKeys();
    int k = menuKey();
    if (k == K_ENTER) { waitRelease(); if (runConnect()) { runSession(); afterSession(); } return; }
    if (k >= 0) { waitRelease(); return; }
    pumpNet(false);
    delay(10);
  }
}

void setup() {
  auto c = M5.config();
  M5Cardputer.begin(c, true);
  setCpuFrequencyMhz(240);
  loadAll();
  applyRotation();
  applyBrightness();
  M5Cardputer.Speaker.setVolume(cfg.volume);

  osd.setColorDepth(16);
  osd.createSprite(SCR_W, 18);
  osd.setFont(&fonts::Font2);

  // USB HID (keyboard + mouse + media keys)
  USB.onEvent(usbEvent);
  USB.productName("Cardputer Remote");
  USB.manufacturerName("M5Stack");
  UsbKb.begin();
  UsbMouse.begin();
  UsbMedia.begin();
  USB.begin();

  WiFi.mode(WIFI_STA);
  uint8_t mac[6]; WiFi.macAddress(mac);
  char id[13]; snprintf(id, sizeof(id), "%02X%02X%02X%02X%02X%02X", mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);
  devId = id;
  devName = "Cardputer-" + devId.substring(8);

  splash();
  beep(2600, 50);
  delay(900);

  ensureWifi();
  WiFi.setSleep(false);
  udp.begin(DEVICE_PORT);
  autoConnectPending = paired && cfg.autoConnect && !cfg.bootClaude;
  bootClaudePending = paired && cfg.bootClaude;
}

void loop() {
  ensureWifi();

  if (bootClaudePending) { bootClaudePending = false; runClaude(); return; }

  if (autoConnectPending) {
    autoConnectPending = false;
    if (runConnect()) { runSession(); afterSession(); }
    return;
  }

  if (requestForget) { requestForget = false; forgetPairing(); uiMessage("FORGOTTEN", "Pairing removed.", "", C_ACCENT); delay(1200); }
  if (requestWifiReset) {
    requestWifiReset = false;
    clearWifi();
    WiFi.disconnect(true, true);
    delay(200);
    ensureWifi();
    WiFi.setSleep(false);
    udp.stop(); udp.begin(DEVICE_PORT);
  }
  if (requestPairNew) { requestPairNew = false; if (runPairRequest() && runConnect()) { runSession(); afterSession(); } return; }

  switch (runHome()) {
    case H_CONNECT: if (runConnect()) { runSession(); afterSession(); } break;
    case H_PAIR: if (runPairRequest() && runConnect()) { runSession(); afterSession(); } break;
    case H_USB: runUsbMode(); break;
    case H_LAUNCH:
      launchMacAppViaUsb();
      if (paired) { delay(1500); if (runConnect()) { runSession(); afterSession(); } }
      break;
    case H_SETTINGS: uiSettings(nullptr, true); break;
    case H_HELP: uiHelp(nullptr); break;
    case H_WIFI: requestWifiReset = true; break;
    case H_CLAUDE: runClaude(); break;
    default: break;
  }
}
