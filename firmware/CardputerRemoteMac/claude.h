// ============================================================================
//  Cardputer Remote for Mac — CLAUDE mode
//
//  Chat with Claude and drive Claude Code sessions running on the paired Mac,
//  like the Chat and Code tabs of the Claude desktop app. The Mac app runs the
//  `claude` CLI (your normal Claude login; no admin rights needed) and this
//  screen shows the transcript, sends your messages and answers permission prompts.
//
//  Wire: authenticated "CC <rid> <VERB> ..." commands, replies "CPR1 CC <rid>\n<payload>".
//  The transcript is pulled with POLL by byte offset (lost packets are simply re-asked).
// ============================================================================
#pragma once

// ---------------------------------------------------------------- request plumbing
uint32_t ccRid = 0;
uint32_t ccSyncRid = 0, ccPollRid = 0;
bool     ccSyncGot = false, ccPollGot = false;
String   ccSyncReply, ccPollReply;

// Called from handleText() for "CPR1 CC ..." packets.
void ccOnPacket(const String& rest) {
  int nl = rest.indexOf('\n');
  uint32_t rid = (uint32_t)rest.substring(0, nl < 0 ? rest.length() : nl).toInt();
  String payload = nl < 0 ? String("") : rest.substring(nl + 1);
  if (rid && rid == ccSyncRid) { ccSyncReply = payload; ccSyncGot = true; }
  else if (rid && rid == ccPollRid) { ccPollReply = payload; ccPollGot = true; }
}

void ccPump() {
  pumpNet(false);
  if (keysNow) { lastKeyAt = millis(); if (dimmed) { dimmed = false; applyBrightness(); } }
  sessionPeriodic();
}

// Blocking request with retries. Returns false if the Mac didn't answer.
bool ccReq(const String& line, String& out, int tries = 4, uint32_t tmo = 900) {
  for (int t = 0; t < tries && inSession; t++) {
    ccSyncRid = ++ccRid; ccSyncGot = false;
    cmd("CC " + String(ccSyncRid) + " " + line);
    flushTx();
    uint32_t t0 = millis();
    while (millis() - t0 < tmo) {
      ccPump();
      if (ccSyncGot) { out = ccSyncReply; ccSyncRid = 0; return true; }
      delay(2);
    }
  }
  ccSyncRid = 0;
  out = "err No answer from the computer";
  return false;
}
inline bool isOk(const String& r) { return r.startsWith("ok"); }
String errText(const String& r) { return r.startsWith("err ") ? r.substring(4) : r; }

// "k=v" lookup in a space separated header (values have no spaces, except t= which is last).
String kvGet(const String& head, const char* key) {
  String k = String(" ") + key + "=";
  int i = head.indexOf(k);
  if (i < 0) return "";
  i += k.length();
  if (!strcmp(key, "t")) return head.substring(i);
  int e = head.indexOf(' ', i);
  return head.substring(i, e < 0 ? head.length() : e);
}

// ---------------------------------------------------------------- small UI helpers
String ccAge(long s) {
  if (s < 60) return "now";
  if (s < 3600) return String(s / 60) + "m";
  if (s < 86400) return String(s / 3600) + "h";
  return String(s / 86400) + "d";
}
String ccFit(const String& s, int px) {           // truncate to pixel width in the current font
  if (D.textWidth(s) <= px) return s;
  String t = s;
  while (t.length() > 1 && D.textWidth(t + "..") > px) t.remove(t.length() - 1);
  return t + "..";
}
void ccToastScreen(const String& title, const String& l1, uint16_t color, uint32_t ms = 1800) {
  uiMessage(title, l1.substring(0, 30), l1.length() > 30 ? l1.substring(30, 60) : "", color);
  uint32_t t0 = millis();
  while (millis() - t0 < ms) { ccPump(); scanKeys(); if (menuKey() >= 0) break; delay(10); }
  waitRelease();
}
const char* CC_MODELS[]  = { "default", "opus", "sonnet", "haiku", "fable" };
const char* CC_MODES[]   = { "default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions" };
const char* CC_MODE_LABEL[] = { "Ask before acting", "Accept edits", "Plan only", "Auto (classifier)", "Don't ask (deny)", "Bypass (danger)" };
const char* CC_EFFORTS[] = { "default", "low", "medium", "high", "xhigh", "max" };
int ccIndexOf(const char* const* arr, int n, const String& v) { for (int i = 0; i < n; i++) if (v == arr[i]) return i; return 0; }
String ccModeLabel(const String& m) { return CC_MODE_LABEL[ccIndexOf(CC_MODES, 6, m)]; }

// Pick from a short list of strings. Returns index or -1.
int ccPick(const String& title, const char* const* items, int n, int sel, const char* const* labels = nullptr) {
  std::vector<String> v;
  for (int i = 0; i < n; i++) v.push_back(String(i == sel ? "> " : "  ") + (labels ? labels[i] : items[i]));
  return uiList(title, v, sel, C_ACCENT, ccPump, "ENTER choose   ` back");
}

// ---------------------------------------------------------------- help
const char* CC_HELP[] = {
  "#CLAUDE MODE",
  "Chat with Claude, or run Claude Code",
  "on your computer, from the Cardputer.",
  "#LIST (Chat / Code tabs)",
  " TAB       switch Chat <> Code",
  " ; .       move    ENTER open",
  " N         new chat / new session",
  " R         rename   X end session",
  " D         remove from the list",
  " I         Claude Code status",
  " `         back to home",
  "#IN A CONVERSATION",
  " type      compose (Aa = shift)",
  " ENTER     send",
  " fn+ENTER  new line",
  " DEL       erase  fn+DEL fwd erase",
  " fn+, fn+/ move the text cursor",
  " fn+; fn+. scroll up / down",
  " fn+[ fn+] page up / down",
  " fn+G      jump to the end",
  " fn+`      stop Claude (interrupt)",
  " TAB       menu: model, permission",
  "           mode, effort, compact,",
  "           rename, type reply on",
  "           Mac (USB), end session",
  " ` (empty) back to the list",
  " /command  slash commands work,",
  "           e.g. /compact /cost",
  "#PERMISSION PROMPTS",
  " Y/ENTER allow once  A always",
  " N deny   ` decide later",
  " ENTER on an empty line reopens it",
  "#STATUS COLORS",
  " blue = working  orange = needs you",
  " green = done    grey = idle",
  "#MAC SIDE",
  " Needs Claude Code on the computer,",
  " signed in (Cardputer Remote app >",
  " Claude Code > Sign in). No admin.",
};
void ccHelp() { uiPager(CC_HELP, sizeof(CC_HELP) / sizeof(CC_HELP[0]), 0x6180, ccPump); }

// ---------------------------------------------------------------- conversation view state
struct CCLine { uint32_t off; uint16_t len; uint8_t kind; uint8_t flags; };   // flags: 1 first, 2 code, 4 heading
enum : uint8_t { LF_FIRST = 1, LF_CODE = 2, LF_HEAD = 4 };

String ccFolder;            // code session's folder on the computer ("~/adv/proj")
String ccId, ccTitle, ccState = "idle", ccModel = "default", ccPMode = "default", ccEffort = "default", ccKind = "code";
String ccPerm = "-", ccPermShown = "";
int    ccCostCents = 0, ccCtxK = 0;
String ccLog;                 // local copy of the transcript tail
uint32_t ccOff = 0, ccLen = 0;
bool   ccFirstPoll = true, ccSkipToRec = false;
std::vector<CCLine> ccLines;
uint32_t ccWrapFromPos = 0;    // start of the last record (re-wrapped on every append)
bool   ccPollOut = false; uint32_t ccPollSent = 0, ccNextPoll = 0;
bool   ccFollow = true; int ccTop = 0;
String ccInput; int ccCur = 0;
String ccToast; uint16_t ccToastColor = C_YELLOW; uint32_t ccToastUntil = 0;
bool   ccDirty = true;
M5Canvas* ccCv = nullptr;
const int CC_LH = 9, CC_TOP = 11;
#define CC_COLS (max(10, (SCR_W - 6) / 6))   // 6-px font columns that fit the screen
int ccRows() { return (SCR_H - CC_TOP - 21) / CC_LH; }

void ccNote(const String& s, uint16_t c = C_YELLOW, uint32_t ms = 2500) { ccToast = s; ccToastColor = c; ccToastUntil = millis() + ms; ccDirty = true; }

uint8_t ccIndent(uint8_t kind) { return (kind == 'U' || kind == 'T' || kind == 'R') ? 2 : 0; }

void ccPushLine(uint32_t off, uint32_t len, uint8_t kind, uint8_t flags) {
  CCLine l; l.off = off; l.len = (uint16_t)min<uint32_t>(len, 60000); l.kind = kind; l.flags = flags;
  ccLines.push_back(l);
}

// Word-wraps the transcript from byte `pos` (a record start) to the end.
void ccWrapFrom(uint32_t pos) {
  while (!ccLines.empty() && ccLines.back().off >= pos) ccLines.pop_back();
  const char* b = ccLog.c_str();
  uint32_t n = ccLog.length(), i = pos;
  uint8_t prevKind = 0;
  if (!ccLines.empty()) prevKind = ccLines.back().kind;
  while (i < n) {
    if (b[i] != 1) { i++; continue; }
    if (i + 1 >= n) break;
    uint8_t kind = b[i + 1];
    uint32_t s = i + 2, e = s;
    while (e < n && b[e] != 1) e++;
    ccWrapFromPos = i;
    bool sep = !ccLines.empty() && (kind == 'U' || kind == 'A' || kind == 'E' || (kind == 'T' && prevKind != 'T' && prevKind != 'R' && prevKind != 'I'));
    if (sep) ccPushLine(i, 0, ' ', 0);
    bool code = false, first = true;
    uint32_t p = s;
    int cols = CC_COLS - ccIndent(kind);
    while (p <= e) {
      uint32_t q = p; while (q < e && b[q] != '\n') q++;
      uint8_t fl = first ? LF_FIRST : 0;
      uint32_t a = p;
      if (kind == 'A' && q - p >= 3 && !strncmp(b + p, "```", 3)) { code = !code; p = q + 1; if (q >= e) break; continue; }
      if (code) fl |= LF_CODE;
      else if (kind == 'A' && b[a] == '#') { fl |= LF_HEAD; while (a < q && (b[a] == '#' || b[a] == ' ')) a++; }
      int c = (fl & LF_CODE) ? cols - 1 : cols;
      if (a >= q) ccPushLine(a, 0, kind, fl);
      while (a < q) {
        if (q - a <= (uint32_t)c) { ccPushLine(a, q - a, kind, fl); break; }
        uint32_t br = a + c;
        if (!(fl & LF_CODE)) while (br > a && b[br] != ' ') br--;
        if (br == a || (fl & LF_CODE)) { ccPushLine(a, c, kind, fl); a += c; }
        else { ccPushLine(a, br - a, kind, fl); a = br + 1; }
        fl &= ~LF_FIRST;
      }
      first = false;
      p = q + 1;
      if (q >= e) break;
    }
    prevKind = kind;
    i = e;
  }
}

void ccAppend(const String& body) {
  if (!body.length()) return;
  int start = 0;
  if (ccSkipToRec) {
    int k = body.indexOf('\x01');
    if (k < 0) return;
    start = k; ccSkipToRec = false;
  }
  uint32_t before = ccLog.length();
  ccLog += start ? body.substring(start) : body;
  if (ccLog.length() > 22000) {
    // Keep the newest ~15 KB, cut at a record boundary.
    int cut = ccLog.indexOf('\x01', ccLog.length() - 15000);
    if (cut > 0) { ccLog.remove(0, cut); ccLines.clear(); ccWrapFromPos = 0; before = 0; }
  }
  ccWrapFrom(min(ccWrapFromPos, before));
  if (ccFollow) ccTop = max(0, (int)ccLines.size() - ccRows());
  ccDirty = true;
}

void ccResetView(const String& id) {
  ccId = id; ccLog = ""; ccLog.reserve(4096); ccLines.clear(); ccWrapFromPos = 0;
  ccOff = 0; ccLen = 0; ccFirstPoll = true; ccSkipToRec = false;
  ccPollOut = false; ccNextPoll = 0; ccFollow = true; ccTop = 0;
  ccInput = ""; ccCur = 0; ccPerm = "-"; ccPermShown = ""; ccState = "idle"; ccTitle = ""; ccFolder = "";
  ccDirty = true; ccPollRid = 0;
}

// Handles one POLL reply. Returns false if the session is gone.
bool ccOnPoll(const String& p) {
  int nl = p.indexOf('\n');
  String head = nl < 0 ? p : p.substring(0, nl);
  if (!isOk(head)) { ccNote(errText(head), C_RED, 4000); return !head.startsWith("err Session not found"); }
  uint32_t o = kvGet(head, "o").toInt();
  if (o < ccOff) return true;                                      // late reply to an older poll
  ccLen = kvGet(head, "len").toInt();
  String st = kvGet(head, "st");
  if (st != ccState) {
    if (st == "wait") { beep(1800, 60); delay(70); beep(2400, 90); }
    else if (st == "idle" && (ccState == "run" || ccState == "start")) { beep(2600, 40); delay(50); beep(3200, 60); }
    ccState = st; ccDirty = true;
  }
  ccPerm = kvGet(head, "p");
  ccModel = kvGet(head, "m"); ccPMode = kvGet(head, "pm"); ccEffort = kvGet(head, "e"); ccKind = kvGet(head, "k");
  ccCostCents = kvGet(head, "c").toInt(); ccCtxK = kvGet(head, "ctx").toInt();
  String t = kvGet(head, "t"); if (t != ccTitle) { ccTitle = t; ccDirty = true; }
  String f = kvGet(head, "f"); f.replace("\x1f", " "); if (f != ccFolder) { ccFolder = f; ccDirty = true; }
  if (o > ccOff) { ccLog = ""; ccLines.clear(); ccWrapFromPos = 0; ccOff = o; ccSkipToRec = true; }   // Mac trimmed its log
  String body = nl < 0 ? String("") : p.substring(nl + 1);
  if (ccFirstPoll) {
    ccFirstPoll = false;
    if (ccLen > 16000 && ccLen - 16000 > o) { ccOff = ccLen - 16000; ccSkipToRec = true; ccNextPoll = 0; return true; }
  }
  ccOff += body.length();
  ccAppend(body);
  return true;
}

// ---------------------------------------------------------------- drawing
void ccDrawLine(M5Canvas& cv, const CCLine& l, int y) {
  if (l.kind == ' ') return;
  uint8_t ind = ccIndent(l.kind);
  uint16_t col = C_WHITE;
  switch (l.kind) {
    case 'U': col = C_CYAN; break;
    case 'T': col = C_YELLOW; break;
    case 'R': col = C_GREY; break;
    case 'I': col = C_GREY; break;
    case 'E': col = C_RED; break;
  }
  if (l.flags & LF_CODE) { col = C_GREEN; cv.fillRect(0, y - 1, SCR_W - 3, CC_LH, 0x0841); }
  if (l.flags & LF_HEAD) col = C_ACCENT;
  if (l.flags & LF_FIRST) {
    if (l.kind == 'U') { cv.setTextColor(C_ACCENT); cv.drawString(">", 2, y); }
    if (l.kind == 'T') { cv.setTextColor(C_YELLOW); cv.drawString("*", 2, y); }
  }
  char buf[64]; int n = 0;
  const char* s = ccLog.c_str() + l.off;
  bool code = l.flags & LF_CODE;
  for (int i = 0; i < l.len && n < 62; i++) {
    char c = s[i];
    if (!code && l.kind == 'A') {
      if (c == '*' && i + 1 < l.len && s[i + 1] == '*') { i++; continue; }
      if (c == '`') continue;
    }
    buf[n++] = (c >= 32 && c < 127) ? c : ' ';
  }
  buf[n] = 0;
  cv.setTextColor(col);
  cv.drawString(buf, 2 + (ind + (code ? 1 : 0)) * 6, y);
}

uint16_t ccStateColor(const String& st) {
  if (st == "wait") return C_ACCENT;
  if (st == "run" || st == "start") return C_BLUE;
  if (st == "ext") return C_PURPLE;
  return C_BAR;
}
String ccStateLabel(const String& st) {
  if (st == "wait") return "NEEDS YOU";
  if (st == "run") return "working";
  if (st == "start") return "starting";
  return "";
}

void ccWrapText(const String& text, std::vector<String>& out, int cols);
String ccBaseName(const String& p) { int i = p.lastIndexOf('/'); return (i >= 0 && i + 1 < (int)p.length()) ? p.substring(i + 1) : p; }
String ccClip(const String& t) { int c = CC_COLS; return (int)t.length() <= c ? t : t.substring(0, c - 2) + ".."; }
void ccDraw() {
  if (!ccCv) return;
  M5Canvas& cv = *ccCv;
  cv.fillSprite(C_BG);
  cv.setFont(&fonts::Font0); cv.setTextSize(1); cv.setTextDatum(top_left);
  // top bar
  uint16_t bar = ccStateColor(ccState);
  cv.fillRect(0, 0, SCR_W, 10, bar);
  String right = ccStateLabel(ccState);
  if (ccState == "run" || ccState == "start") { const char* sp = "|/-\\"; right += " "; right += sp[(millis() / 150) % 4]; }
  if (!right.length()) right = (ccModel == "default" ? String("") : ccModel + " ") + (ccCostCents ? "$" + String(ccCostCents / 100.0, 2) : String(""));
  cv.setTextColor(C_WHITE);
  int rw = cv.textWidth(right);
  cv.drawString(right, SCR_W - rw - 2, 1);
  String title = ccTitle.length() ? ccTitle : String("Claude");
  int maxw = SCR_W - rw - 8;
  while (title.length() > 1 && cv.textWidth(title) > maxw) title.remove(title.length() - 1);
  cv.drawString(title, 2, 1);
  // transcript
  int rows = ccRows();
  if (ccFollow) ccTop = max(0, (int)ccLines.size() - rows);
  for (int r = 0; r < rows; r++) {
    int idx = ccTop + r;
    if (idx < 0 || idx >= (int)ccLines.size()) break;
    ccDrawLine(cv, ccLines[idx], CC_TOP + r * CC_LH);
  }
  if ((int)ccLines.size() > rows) {
    int h = max(6, rows * (rows * CC_LH) / (int)ccLines.size());
    int y = CC_TOP + ((rows * CC_LH - h) * ccTop) / max(1, (int)ccLines.size() - rows);
    cv.fillRect(SCR_W - 2, y, 2, h, C_GREY);
  }
  if (!ccFollow) { cv.setTextColor(C_BG, C_YELLOW); cv.drawString(" more v ", SCR_W - 50, CC_TOP + rows * CC_LH - 9); }
  // composer
  int cy = SCR_H - 20;
  cv.drawFastHLine(0, cy - 1, SCR_W, ccState == "wait" ? C_ACCENT : C_GREY);
  if (millis() < ccToastUntil) {
    cv.setTextColor(ccToastColor);
    { std::vector<String> tl; ccWrapText(ccToast, tl, CC_COLS);
      for (int r = 0; r < 2 && r < (int)tl.size(); r++) cv.drawString(tl[r], 2, cy + 1 + r * 10); }
  } else if (!ccInput.length()) {
    cv.setTextColor(C_GREY);
    if (ccPerm != "-" && ccPerm.length()) { cv.setTextColor(C_ACCENT); cv.drawString(ccClip("Claude needs approval: press ENTER"), 2, cy + 1); }
    else cv.drawString(ccClip(ccState == "run" ? "Claude is working... (fn+` stops)" : (ccKind == "chat" ? String("Message Claude...") : ccFolder.length() ? "Ask Claude Code in " + ccBaseName(ccFolder) : String("Ask Claude Code..."))), 2, cy + 1);
    cv.drawString(ccClip("TAB menu  fn+;/. scroll  ` back"), 2, cy + 10);
    if ((millis() / 500) % 2) cv.fillRect(2, cy + 1, 1, 8, C_WHITE);
  } else {
    // wrap the input in 39-col chunks (and at newlines); show the two lines around the cursor
    std::vector<int> starts; starts.push_back(0);
    int col = 0;
    for (int i = 0; i < (int)ccInput.length(); i++) {
      if (ccInput[i] == '\n') { starts.push_back(i + 1); col = 0; continue; }
      if (++col >= CC_COLS) { starts.push_back(i + 1); col = 0; }
    }
    int cl = 0;
    for (int i = 0; i < (int)starts.size(); i++) if (starts[i] <= ccCur) cl = i;
    int first = max(0, cl - 1);
    for (int r = 0; r < 2 && first + r < (int)starts.size(); r++) {
      int a = starts[first + r], b = (first + r + 1 < (int)starts.size()) ? starts[first + r + 1] : ccInput.length();
      String seg = ccInput.substring(a, b); seg.replace("\n", "");
      cv.setTextColor(C_WHITE);
      cv.drawString(seg, 2, cy + 1 + r * 10);
      if (first + r == cl && (millis() / 400) % 2 == 0) cv.fillRect(2 + (ccCur - a) * 6, cy + r * 10, 1, 9, C_ACCENT);
    }
    if (ccInput.length() > 850) { cv.setTextColor(C_RED); cv.drawString(String(900 - (int)ccInput.length()), SCR_W - 20, cy + 10); }
  }
  cv.pushSprite(0, 0);
}

// ---------------------------------------------------------------- permission prompt / questions
// Wrapped, scrollable text box. Returns key that closed it.
void ccWrapText(const String& text, std::vector<String>& out, int cols) {
  int i = 0;
  while (i <= (int)text.length()) {
    int e = text.indexOf('\n', i); if (e < 0) e = text.length();
    String line = text.substring(i, e);
    if (!line.length()) out.push_back("");
    while (line.length()) {
      if ((int)line.length() <= cols) { out.push_back(line); break; }
      int br = line.lastIndexOf(' ', cols);
      if (br <= 0) br = cols;
      out.push_back(line.substring(0, br));
      line = line.substring(br == cols ? br : br + 1);
    }
    i = e + 1;
  }
}

// Asks the Mac for the pending prompt and shows it. Returns true if answered.
bool ccAnswerQuestion(const String& rid, const String& detail);
bool ccPermissionPrompt() {
  String r;
  if (!ccReq("PGET " + ccId, r) || !isOk(r)) { ccPermShown = ccPerm; return false; }
  int nl = r.indexOf('\n');
  String head = r.substring(0, nl < 0 ? r.length() : nl);
  String detail = nl < 0 ? String("") : r.substring(nl + 1);
  // head: ok <rid> <P|Q> <tool>
  int a = head.indexOf(' '), b = head.indexOf(' ', a + 1), c = head.indexOf(' ', b + 1);
  String rid = head.substring(a + 1, b), typ = head.substring(b + 1, c), tool = head.substring(c + 1);
  ccPermShown = rid;
  if (typ == "Q") return ccAnswerQuestion(rid, detail);

  std::vector<String> lines;
  ccWrapText(detail, lines, CC_COLS);
  int top = 0; const int rows = max(1, (SCR_H - 15 - 13) / 9);
  bool redraw = true;
  waitRelease();
  while (true) {
    if (redraw) {
      D.fillScreen(C_BG);
      D.fillRect(0, 0, SCR_W, 12, C_ACCENT);
      uiSmall();
      D.setTextColor(C_BG);
      D.drawString(uiClip("Allow " + tool + "?", SCR_W - 50), 3, 2);
      D.setTextColor(C_WHITE);
      for (int i = 0; i < rows && top + i < (int)lines.size(); i++) {
        const String& l = lines[top + i];
        D.setTextColor(l.startsWith("- ") ? C_RED : l.startsWith("+ ") ? C_GREEN : C_WHITE);
        D.drawString(l, 2, 15 + i * 9);
      }
      if ((int)lines.size() > rows) { D.setTextColor(C_GREY); String pg = String(top + 1) + "/" + lines.size(); D.drawString(pg, SCR_W - D.textWidth(pg) - 3, 2); }
      D.fillRect(0, SCR_H - 12, SCR_W, 12, C_BAR);
      { const char* lab[] = { "Y allow", "A always", "N deny", "` later" };
        const uint16_t col[] = { C_GREEN, C_CYAN, C_RED, C_LGREY };
        int step = SCR_W / 4;
        for (int b = 0; b < 4; b++) { D.setTextColor(col[b]); D.drawString(uiClip(lab[b], step - 4), 3 + b * step, SCR_H - 10); } }
      redraw = false;
    }
    scanKeys(); ccPump();
    if (!inSession) return false;
    // Prompt withdrawn (answered on the Mac, interrupted...)?
    if (ccPollGot) { ccPollGot = false; ccPollOut = false; ccOnPoll(ccPollReply); if (ccPerm != rid) return false; }
    if (!ccPollOut && millis() > ccNextPoll) {
      ccPollRid = ++ccRid; cmd("CC " + String(ccPollRid) + " POLL " + ccId + " " + String(ccOff)); flushTx();
      ccPollOut = true; ccPollSent = millis(); ccNextPoll = millis() + 1000;
    }
    if (ccPollOut && millis() - ccPollSent > 1200) ccPollOut = false;
    int k = menuKey();
    String verb = "";
    if (k == K_Y || k == K_ENTER) verb = "allow";
    else if (k == K_A) verb = "always";
    else if (k == K_N) verb = "deny";
    else if (k == K_GRAVE) { waitRelease(); return false; }
    else if (k == K_UP && top > 0) { top--; redraw = true; }
    else if (k == K_DOWN && top < (int)lines.size() - rows) { top++; redraw = true; }
    else if (k == K_LEFT) { top = max(0, top - rows); redraw = true; }
    else if (k == K_RIGHT || k == K_SPACE) { top = max(0, min((int)lines.size() - rows, top + rows)); redraw = true; }
    if (verb.length()) {
      click(); waitRelease();
      String rr;
      ccReq("PERM " + ccId + " " + rid + " " + verb, rr);
      if (!isOk(rr)) ccNote(errText(rr), C_RED);
      else ccNote(verb == "deny" ? "Denied" : verb == "always" ? "Always allowed" : "Allowed", verb == "deny" ? C_RED : C_GREEN, 1200);
      ccNextPoll = 0; ccPerm = "-";
      return true;
    }
    delay(8);
  }
}

bool ccAnswerQuestion(const String& rid, const String& detail) {
  // detail: Q:<question>\n[M:1\n]O:<label - desc>\n...  (repeated per question)
  struct Q { String text; bool multi = false; std::vector<String> opts; };
  std::vector<Q> qs;
  int i = 0;
  while (i < (int)detail.length()) {
    int e = detail.indexOf('\n', i); if (e < 0) e = detail.length();
    String l = detail.substring(i, e);
    if (l.startsWith("Q:")) { Q q; q.text = l.substring(2); qs.push_back(q); }
    else if (l.startsWith("M:") && qs.size()) qs.back().multi = true;
    else if (l.startsWith("O:") && qs.size()) qs.back().opts.push_back(l.substring(2));
    i = e + 1;
  }
  if (qs.empty()) return false;
  String answer = "";
  for (size_t qi = 0; qi < qs.size(); qi++) {
    Q& q = qs[qi];
    std::vector<String> qlines; ccWrapText(q.text, qlines, CC_COLS);
    int nq = min(4, (int)qlines.size());
    int nopt = q.opts.size() + 1;                       // + "Type an answer"
    std::vector<bool> chosen(nopt, false);
    int sel = 0; bool redraw = true;
    waitRelease();
    while (true) {
      if (redraw) {
        D.fillScreen(C_BG);
        D.fillRect(0, 0, SCR_W, 11, C_ACCENT);
        uiSmall(); D.setTextColor(C_BG);
        D.drawString(String("Claude asks") + (qs.size() > 1 ? " (" + String(qi + 1) + "/" + qs.size() + ")" : String("")), 3, 2);
        D.setTextColor(C_YELLOW);
        for (int k = 0; k < nq; k++) D.drawString(qlines[k], 2, 14 + k * 9);
        int y0 = 16 + nq * 9;
        int rowsAvail = (SCR_H - 12 - y0) / 10;
        int first = max(0, sel - rowsAvail + 1);
        for (int k = 0; k < rowsAvail && first + k < nopt; k++) {
          int idx = first + k, y = y0 + k * 10;
          if (idx == sel) D.fillRect(0, y - 1, SCR_W, 10, C_SEL);
          String lab = idx < (int)q.opts.size() ? q.opts[idx] : String("[ Type an answer... ]");
          String box = q.multi && idx < (int)q.opts.size() ? (chosen[idx] ? "[x] " : "[ ] ") : String(idx + 1) + ". ";
          D.setTextColor(idx == sel ? C_WHITE : C_LGREY);
          D.drawString(uiClip(box + lab, SCR_W - 4), 2, y);
        }
        D.fillRect(0, SCR_H - 11, SCR_W, 11, C_BAR);
        D.setTextColor(C_LGREY);
        D.drawString(q.multi ? "SPACE tick  ENTER done  ` later" : "; . move  ENTER choose  ` later", 3, SCR_H - 9);
        redraw = false;
      }
      scanKeys(); ccPump();
      if (!inSession) return false;
      int k = menuKey();
      if (k == K_UP) { sel = (sel - 1 + nopt) % nopt; redraw = true; }
      else if (k == K_DOWN) { sel = (sel + 1) % nopt; redraw = true; }
      else if (k == K_GRAVE) { waitRelease(); return false; }
      else if (k >= K_1 && k <= K_9 && k - K_1 < nopt) { sel = k - K_1; redraw = true; if (!q.multi) k = K_ENTER; }
      if (k == K_SPACE && q.multi && sel < (int)q.opts.size()) { chosen[sel] = !chosen[sel]; redraw = true; }
      if (k == K_ENTER) {
        click();
        if (sel == nopt - 1) {
          String t = "";
          if (!uiTextInput("YOUR ANSWER", q.text.substring(0, 28), t) || !t.length()) { redraw = true; continue; }
          String rr; ccReq("PERM " + ccId + " " + rid + " answer t:" + t, rr);
          ccNextPoll = 0; ccPerm = "-";
          return isOk(rr);
        }
        String part = "";
        if (q.multi) { for (int o = 0; o < (int)q.opts.size(); o++) if (chosen[o]) part += (part.length() ? "," : "") + String(o); if (!part.length()) part = String(sel); }
        else part = String(sel);
        answer += (qi ? ";" : "") + part;
        waitRelease();
        break;
      }
      delay(8);
    }
  }
  String rr; ccReq("PERM " + ccId + " " + rid + " answer " + answer, rr);
  if (!isOk(rr)) ccNote(errText(rr), C_RED);
  ccNextPoll = 0; ccPerm = "-";
  return isOk(rr);
}

// ---------------------------------------------------------------- session menu (TAB)
String ccLastReply() {
  int i = ccLog.lastIndexOf("\x01" "A");
  if (i < 0) return "";
  int e = ccLog.indexOf('\x01', i + 2);
  return ccLog.substring(i + 2, e < 0 ? ccLog.length() : e);
}

// Returns false to leave the conversation.
bool ccMenu() {
  while (true) {
    std::vector<String> it; std::vector<int> act;
    if (ccKind == "code" && ccFolder.length()) { it.push_back("Folder: " + ccBaseName(ccFolder)); act.push_back(12); }
    it.push_back("Model:  " + ccModel); act.push_back(1);
    if (ccKind == "code") { it.push_back("Mode:   " + ccModeLabel(ccPMode)); act.push_back(2); }
    it.push_back("Effort: " + ccEffort); act.push_back(3);
    if (ccState == "run" || ccState == "wait") { it.push_back("Stop Claude"); act.push_back(4); }
    if (ccPerm != "-" && ccPerm.length()) { it.push_back("Answer the pending prompt"); act.push_back(11); }
    it.push_back("Compact conversation"); act.push_back(5);
    it.push_back("Rename"); act.push_back(6);
    it.push_back("Type last reply via USB"); act.push_back(7);
    it.push_back("End session (frees memory)"); act.push_back(8);
    it.push_back(String("Usage: $") + String(ccCostCents / 100.0, 2) + "  ctx " + ccCtxK + "k"); act.push_back(0);
    it.push_back("Help"); act.push_back(9);
    it.push_back("Back to the list"); act.push_back(10);
    int s = uiList("CLAUDE MENU", it, 0, C_ACCENT, ccPump, "ENTER choose   ` close");
    if (s < 0 || !inSession) return inSession;
    String r;
    switch (act[s]) {
      case 1: {
        int m = ccPick("MODEL", CC_MODELS, 5, ccIndexOf(CC_MODELS, 5, ccModel));
        if (m >= 0) { ccReq("MODEL " + ccId + " " + CC_MODELS[m], r); if (isOk(r)) { ccModel = CC_MODELS[m]; cfg.ccModel = m; saveSettings(); } else ccNote(errText(r), C_RED); }
        break;
      }
      case 2: {
        int m = ccPick("PERMISSION MODE", CC_MODES, 6, ccIndexOf(CC_MODES, 6, ccPMode), CC_MODE_LABEL);
        if (m >= 0) { ccReq("PMODE " + ccId + " " + CC_MODES[m], r); if (isOk(r)) { ccPMode = CC_MODES[m]; if (m < 5) { cfg.ccMode = m; saveSettings(); } } else ccToastScreen("CAN'T", errText(r), C_RED, 2500); }
        break;
      }
      case 3: {
        int m = ccPick("EFFORT", CC_EFFORTS, 6, ccIndexOf(CC_EFFORTS, 6, ccEffort));
        if (m >= 0) { ccReq("EFFORT " + ccId + " " + CC_EFFORTS[m], r); if (isOk(r)) { ccEffort = CC_EFFORTS[m]; cfg.ccEffort = m; saveSettings(); } }
        break;
      }
      case 4: ccReq("STOP " + ccId, r); ccNextPoll = 0; return true;
      case 5: ccReq("SEND " + ccId + " /compact", r); ccNextPoll = 0; return true;
      case 6: {
        String t = ccTitle;
        if (uiTextInput("RENAME", "New name", t) && t.length()) { ccReq("NAME " + ccId + " " + t, r); ccTitle = t; }
        break;
      }
      case 7: {
        String t = ccLastReply();
        if (!t.length()) { ccToastScreen("NOTHING YET", "No reply from Claude yet.", C_GREY); break; }
        if (!usbMounted) { ccToastScreen("USB NOT CONNECTED", "Plug into the computer with USB-C.", C_RED, 2500); break; }
        uiMessage("TYPING VIA USB", "Put the computer's cursor where", "the text should go. ` stops", C_BLUE);
        delay(1500);
        for (int i = 0; i < (int)t.length(); i++) {
          scanKeys(); if (held(K_GRAVE)) break;
          UsbKb.write((uint8_t)t[i]);
          if (i % 32 == 0) ccPump();
        }
        waitRelease();
        break;
      }
      case 8: ccReq("END " + ccId, r); return false;
      case 9: ccHelp(); break;
      case 10: return false;
      case 11: ccPermissionPrompt(); return true;
      case 12:
        uiMessage("PROJECT FOLDER", ccFolder, "Claude Code works in this folder.", C_ACCENT, "any key");
        waitRelease(); while (true) { scanKeys(); ccPump(); if (menuKey() >= 0) break; delay(10); } waitRelease();
        break;
      default: break;
    }
    if (act[s] != 0) return true;
  }
}

// ---------------------------------------------------------------- conversation screen
int ccRepKey = -1; uint32_t ccRepAt = 0;
int ccNextKey() {
  uint64_t e = pressedEdges() & ~MOD_KEYS;
  if (e) {
    int k = __builtin_ctzll(e);
    ccRepKey = (k == K_ENTER || k == K_TAB || k == K_GRAVE) ? -1 : k;
    ccRepAt = millis() + 420;
    lastKeyAt = millis();
    return k;
  }
  if (ccRepKey >= 0) {
    if (!held(ccRepKey)) ccRepKey = -1;
    else if (millis() >= ccRepAt) { ccRepAt = millis() + 55; return ccRepKey; }
  }
  return -1;
}

String ccEscape(const String& s) {
  String o; o.reserve(s.length() + 8);
  for (char c : s) { if (c == '\\') o += "\\\\"; else if (c == '\n') o += "\\n"; else o += c; }
  return o;
}

void ccSend() {
  String text = ccInput; text.trim();
  if (!text.length()) return;
  String r, esc = ccEscape(ccInput);
  if (esc.length() > 1250) { ccNote("Message too long (lots of \\ or new lines)", C_RED, 3000); return; }
  ccNote("Sending...", C_GREY, 800); ccDraw();
  if (ccReq("SEND " + ccId + " " + esc, r) && isOk(r)) {
    ccInput = ""; ccCur = 0; ccFollow = true; ccNextPoll = 0; ccToastUntil = 0;
    if (ccState == "idle") ccState = "start";
  } else {
    ccNote(errText(r), C_RED, 4000);
    beep(700, 150);
  }
  ccDirty = true;
}

// Opens a conversation. Returns when the user goes back to the list.
void ccView(const String& id) {
  ccResetView(id);
  ccCv = new M5Canvas(&D);
  ccCv->setColorDepth(8);
  if (!ccCv->createSprite(SCR_W, SCR_H)) { delete ccCv; ccCv = nullptr; ccToastScreen("LOW MEMORY", "Can't open the view.", C_RED); return; }
  waitRelease();
  uint32_t lastDraw = 0;
  while (true) {
    ccPump();
    if (!inSession) break;
    scanKeys();
    // --- polling
    if (ccPollGot) {
      ccPollGot = false; ccPollOut = false;
      if (!ccOnPoll(ccPollReply)) { ccToastScreen("GONE", "This session no longer exists.", C_RED); break; }
      bool behind = ccOff < ccLen;
      ccNextPoll = millis() + (behind ? 0 : (ccState == "run" || ccState == "start") ? 120 : ccState == "wait" ? 600 : 1500);
    }
    if (!ccPollOut && millis() >= ccNextPoll) {
      ccPollRid = ++ccRid;
      cmd("CC " + String(ccPollRid) + " POLL " + ccId + " " + String(ccOff));
      flushTx();
      ccPollOut = true; ccPollSent = millis();
    }
    if (ccPollOut && millis() - ccPollSent > 900) ccPollOut = false;       // lost: ask again
    // --- a new permission prompt pops up once by itself
    if (ccPerm != "-" && ccPerm.length() && ccPerm != ccPermShown) {
      ccPermissionPrompt();
      ccDirty = true; waitRelease();
    }
    // --- keys
    int k = ccNextKey();
    if (k >= 0) {
      bool fn = held(K_FN), sh = held(K_SHIFT);
      int rows = ccRows();
      if (fn) {
        switch (k) {
          case K_UP: ccFollow = false; ccTop = max(0, ccTop - 3); break;
          case K_DOWN: ccTop = min(max(0, (int)ccLines.size() - rows), ccTop + 3); if (ccTop >= (int)ccLines.size() - rows) ccFollow = true; break;
          case K_LBRK: ccFollow = false; ccTop = max(0, ccTop - (rows - 1)); break;
          case K_RBRK: ccTop = min(max(0, (int)ccLines.size() - rows), ccTop + rows - 1); if (ccTop >= (int)ccLines.size() - rows) ccFollow = true; break;
          case K_G: ccFollow = true; break;
          case K_LEFT: if (ccCur > 0) ccCur--; break;
          case K_RIGHT: if (ccCur < (int)ccInput.length()) ccCur++; break;
          case K_ENTER: if (ccInput.length() < 900) { ccInput = ccInput.substring(0, ccCur) + "\n" + ccInput.substring(ccCur); ccCur++; } break;
          case K_BKSP: if (ccCur < (int)ccInput.length()) ccInput.remove(ccCur, 1); break;
          case K_GRAVE: {
            if (ccState == "run" || ccState == "wait" || ccState == "start") { String r; ccReq("STOP " + ccId, r); ccNote("Stopping...", C_ACCENT, 1500); ccNextPoll = 0; }
            break;
          }
          case K_H: ccHelp(); break;
          default: break;
        }
        ccDirty = true;
      } else if (k == K_TAB) {
        click();
        if (!ccMenu()) break;
        waitRelease(); ccDirty = true;
      } else if (k == K_ENTER) {
        if (ccInput.length()) ccSend();
        else if (ccPerm != "-" && ccPerm.length()) { ccPermShown = ""; }
        else ccFollow = true;
        ccDirty = true;
      } else if (k == K_BKSP) {
        if (ccCur > 0) { ccInput.remove(ccCur - 1, 1); ccCur--; }
        ccDirty = true;
      } else if (k == K_GRAVE && !ccInput.length()) {
        waitRelease(); break;
      } else {
        char c = keyChar(k, sh);
        if (c && ccInput.length() < 900) { ccInput = ccInput.substring(0, ccCur) + c + ccInput.substring(ccCur); ccCur++; click(); }
        ccDirty = true;
      }
    }
    // spinner / cursor blink
    uint32_t now = millis();
    if (ccDirty || now - lastDraw > ((ccState == "run" || ccState == "start") ? 150 : 400)) {
      ccDraw(); ccDirty = false; lastDraw = now;
    }
    delay(4);
  }
  ccCv->deleteSprite(); delete ccCv; ccCv = nullptr;
  ccLines.clear(); ccLines.shrink_to_fit(); ccLog = "";
}

// ---------------------------------------------------------------- new session flow
bool ccBrowse(String& path) {
  String cur = path.length() ? path : String("~");
  while (true) {
    std::vector<String> names; int total = 0; String shown = cur;
    for (int off = 0; off < 200; ) {
      String r;
      if (!ccReq("DIR " + String(off) + " " + cur, r) || !isOk(r)) { ccToastScreen("CAN'T OPEN", errText(r), C_RED); if (cur == "~") return false; cur = "~"; names.clear(); off = 0; continue; }
      int nl = r.indexOf('\n');
      String head = r.substring(0, nl < 0 ? r.length() : nl);
      total = kvGet(head, "total").toInt();
      String pth = head.substring(head.indexOf(" path=") + 6);
      shown = pth;
      int got = 0;
      while (nl >= 0) { int e = r.indexOf('\n', nl + 1); names.push_back(r.substring(nl + 1, e < 0 ? r.length() : e)); nl = e; got++; }
      off += got;
      if (!got || off >= total || off >= 120) break;
    }
    std::vector<String> items;
    items.push_back("[ Use this folder ]");
    items.push_back("[ .. up ]");
    for (auto& n : names) items.push_back(n + "/");
    int s = uiList(shown.length() > 26 ? ".." + shown.substring(shown.length() - 24) : shown, items, 0, C_BLUE, ccPump, "ENTER open   ` back");
    if (s < 0) return false;
    if (s == 0) { path = shown; return true; }
    if (s == 1) {
      int sl = shown.lastIndexOf('/');
      if (shown == "~" ) cur = "/Users";
      else if (sl <= 0) cur = "/";
      else cur = shown.substring(0, sl);
      continue;
    }
    cur = shown + (shown.endsWith("/") ? "" : "/") + names[s - 2];
  }
}

bool ccPickFolder(String& out) {
  std::vector<String> folders;
  String r;
  for (int off = 0; off < 40; ) {
    if (!ccReq("FOLD " + String(off), r) || !isOk(r)) break;
    int total = kvGet(r.substring(0, r.indexOf('\n') < 0 ? r.length() : r.indexOf('\n')), "total").toInt();
    int nl = r.indexOf('\n'), got = 0;
    while (nl >= 0) { int e = r.indexOf('\n', nl + 1); folders.push_back(r.substring(nl + 1, e < 0 ? r.length() : e)); nl = e; got++; }
    off += got;
    if (!got || off >= total) break;
  }
  std::vector<String> items;
  items.push_back("[ Browse the computer... ]");
  for (auto& f : folders) items.push_back(f.length() > 27 ? ".." + f.substring(f.length() - 25) : f);
  int s = uiList("NEW SESSION: FOLDER", items, folders.size() ? 1 : 0, C_ACCENT, ccPump, "ENTER pick   ` back");
  if (s < 0) return false;
  if (s == 0) return ccBrowse(out);
  out = folders[s - 1];
  return true;
}

// Model / mode / effort before starting. Returns false on cancel.
bool ccOptions(bool code, const String& folder) {
  int sel = code ? 3 : 2;
  while (true) {
    std::vector<String> it;
    it.push_back(String("Model    < ") + CC_MODELS[cfg.ccModel] + " >");
    it.push_back(String("Effort   < ") + CC_EFFORTS[cfg.ccEffort] + " >");
    if (code) it.push_back(String("Mode     < ") + CC_MODE_LABEL[cfg.ccMode] + " >");
    it.push_back(code ? "[ Start session ]" : "[ Start chat ]");
    const int rowH = 16, top = 22 + (code ? 10 : 0), rows = max(1, (SCR_H - top - 14) / rowH);
    uiHeader(code ? "NEW CODE SESSION" : "NEW CHAT", C_ACCENT);
    if (code) {
      uiSmall(); D.setTextColor(C_LGREY);
      String f = folder; while (f.length() > 1 && D.textWidth(f) > SCR_W - 6) f.remove(0, 1);   // keep the end of the path
      D.drawString(f, 3, 23);
    }
    uiFont();
    int first = max(0, sel - rows + 1);
    for (int r = 0; r < rows && first + r < (int)it.size(); r++) {
      int i = first + r, y = top + r * rowH;
      if (i == sel) D.fillRect(0, y, SCR_W, rowH, C_SEL);
      D.setTextColor(i == sel ? C_WHITE : C_LGREY);
      D.drawString(uiClip(it[i], SCR_W - 10), 6, y);
    }
    uiFooter(", / change   ENTER start   ` back");
    waitRelease();
    int k = -1;
    while (k < 0) { scanKeys(); ccPump(); if (!inSession) return false; k = menuKey(); delay(8); }
    int n = it.size();
    if (k == K_UP) { sel = (sel - 1 + n) % n; continue; }
    if (k == K_DOWN) { sel = (sel + 1) % n; continue; }
    if (k == K_GRAVE || k == K_BKSP) return false;
    if (k == K_ENTER && sel == n - 1) { saveSettings(); return true; }
    int d = (k == K_RIGHT || k == K_ENTER) ? 1 : (k == K_LEFT ? -1 : 0);
    if (!d) continue;
    click();
    if (sel == 0) cfg.ccModel = (cfg.ccModel + 5 + d) % 5;
    else if (sel == 1) cfg.ccEffort = (cfg.ccEffort + 6 + d) % 6;
    else if (sel == 2 && code) cfg.ccMode = (cfg.ccMode + 5 + d) % 5;      // bypass only from the in-session menu
  }
}

// Creates a session and opens it.
void ccNew(bool code) {
  String folder = "";
  if (code && !ccPickFolder(folder)) return;
  if (!ccOptions(code, folder)) return;
  String r;
  String line = String("NEW ") + (code ? "code " : "chat ") + CC_MODELS[cfg.ccModel] + " " + (code ? CC_MODES[cfg.ccMode] : "default") + " " + CC_EFFORTS[cfg.ccEffort];
  if (code) line += " " + folder;
  if (!ccReq(line, r) || !isOk(r)) { ccToastScreen("COULDN'T START", errText(r), C_RED, 3000); return; }
  ccView(r.substring(3));
}

// ---------------------------------------------------------------- list (home of Claude mode)
struct CCRow { String id, state, title, folder; long age; };
std::vector<CCRow> ccRowsList; int ccTotal = 0;
bool ccTabCode = false;

bool ccFetch(int off, bool replace) {
  String r;
  if (!ccReq(String("LIST ") + (ccTabCode ? "code " : "chat ") + off, r, 3) || !isOk(r)) return false;
  int nl = r.indexOf('\n');
  ccTotal = kvGet(r.substring(0, nl < 0 ? r.length() : nl), "total").toInt();
  if (replace) ccRowsList.resize(min((int)ccRowsList.size(), off));
  int idx = off;
  while (nl >= 0) {
    int e = r.indexOf('\n', nl + 1);
    String l = r.substring(nl + 1, e < 0 ? r.length() : e);
    nl = e;
    int t1 = l.indexOf('\t'), t2 = l.indexOf('\t', t1 + 1), t3 = l.indexOf('\t', t2 + 1), t4 = l.indexOf('\t', t3 + 1);
    if (t1 < 0 || t2 < 0 || t3 < 0) continue;
    CCRow row; row.id = l.substring(0, t1); row.state = l.substring(t1 + 1, t2); row.age = l.substring(t2 + 1, t3).toInt();
    row.title = l.substring(t3 + 1, t4 < 0 ? l.length() : t4); row.folder = t4 < 0 ? String("") : l.substring(t4 + 1);
    if (idx < (int)ccRowsList.size()) ccRowsList[idx] = row; else ccRowsList.push_back(row);
    idx++;
  }
  if ((int)ccRowsList.size() > ccTotal) ccRowsList.resize(ccTotal);
  return true;
}

int ccListRows() { return max(1, (SCR_H - 20 - 14) / 16); }
void ccDrawList(int sel, int topIdx) {
  D.fillScreen(C_BG);
  D.fillRect(0, 0, SCR_W, 18, C_ACCENT);
  uiFont();
  D.setTextColor(C_BG); D.setTextDatum(middle_left);
  D.drawString("Claude", 5, 9);
  // tabs
  int x = D.textWidth("Claude") + 14;
  const char* tabs[] = { "Chat", "Code" };
  for (int i = 0; i < 2; i++) {
    bool on = (i == 1) == ccTabCode;
    int w = D.textWidth(tabs[i]) + 12;
    if (on) D.fillRoundRect(x, 2, w, 14, 4, C_BG);
    D.setTextColor(on ? C_ACCENT : C_BG);
    D.drawString(tabs[i], x + 6, 9);
    x += w + 4;
  }
  D.setTextDatum(top_left);
  uiBattery(SCR_W - 24, 5);
  const int rowH = 16, top = 20, rows = ccListRows();
  int n = ccRowsList.size() + 1;
  for (int i = 0; i < rows && topIdx + i < n; i++) {
    int idx = topIdx + i, y = top + i * rowH;
    if (idx == sel) D.fillRect(0, y, SCR_W, rowH, C_SEL);
    uiFont();
    if (idx == 0) {
      D.setTextColor(C_ACCENT);
      D.drawString(ccTabCode ? "+ New code session" : "+ New chat", 6, y);
      continue;
    }
    const CCRow& r = ccRowsList[idx - 1];
    uint16_t dot = r.state == "wait" ? C_ACCENT : (r.state == "run" || r.state == "start") ? C_BLUE : r.state == "ext" ? C_PURPLE : C_GREY;
    D.fillCircle(6, y + 8, 3, dot);
    uiSmall();
    String right = ccAge(r.age);
    if (ccTabCode && r.folder.length() && SCR_W >= 200) { String b = ccBaseName(r.folder); if (b.length() > 12) b = b.substring(0, 11) + "."; right = b + " " + right; }
    int rw = D.textWidth(right);
    D.setTextColor(C_GREY);
    D.drawString(right, SCR_W - rw - 5, y + 5);
    uiFont();
    D.setTextColor(idx == sel ? C_WHITE : C_LGREY);
    D.drawString(ccFit(r.title, SCR_W - rw - 24), 14, y);
  }
  if (n > rows) {
    int h = max(8, (rows * (SCR_H - 34)) / max(n, ccTotal + 1));
    int y = top + ((SCR_H - 34 - h) * sel) / max(1, n - 1);
    D.fillRect(SCR_W - 3, y, 3, h, C_GREY);
  }
  // Code tab: the footer shows the selected session's folder.
  if (ccTabCode && sel > 0 && sel - 1 < (int)ccRowsList.size() && ccRowsList[sel - 1].folder.length()) {
    String f = ccRowsList[sel - 1].folder;
    D.fillRect(0, SCR_H - 14, SCR_W, 14, C_BAR);
    uiSmall(); D.setTextColor(C_YELLOW);
    String shown = "in " + f;
    while (shown.length() > 4 && D.textWidth(shown) > SCR_W - 6) shown = "in .." + shown.substring(6);
    D.drawString(shown, 3, SCR_H - 10);
  } else uiFooter(SCR_W >= 200 ? "TAB Chat/Code  N new  R name  H help" : "TAB tabs  N new  H help");
}

// Opens a row (handles sessions busy in the desktop app / terminal).
void ccOpenRow(const CCRow& row) {
  String r;
  bool fork = row.state == "ext";
  if (fork && !uiConfirm("OPEN ON THE COMPUTER TOO", "This session is in use on", "the computer. Continue a copy?", C_PURPLE, ccPump)) return;
  if (!ccReq("OPEN " + row.id + (fork ? " 1" : " 0"), r)) { ccToastScreen("NO ANSWER", errText(r), C_RED); return; }
  if (r == "err busy") {
    if (!uiConfirm("OPEN ON THE COMPUTER TOO", "This session is in use on", "the computer. Continue a copy?", C_PURPLE, ccPump)) return;
    ccReq("OPEN " + row.id + " 1", r);
  }
  if (!isOk(r)) { ccToastScreen("CAN'T OPEN", errText(r), C_RED); return; }
  ccView(r.substring(3));
}

bool ccCheckMac() {
  String r;
  if (!ccReq("INFO", r)) { ccToastScreen("NO ANSWER", "The computer app didn't reply.", C_RED); return false; }
  if (!isOk(r)) { ccToastScreen("OLD COMPUTER APP", "Update Cardputer Remote there.", C_RED, 3000); return false; }
  if (kvGet(r, "cli") == "0") {
    uiMessage("NO CLAUDE CODE", "Install Claude Code on the computer", "(claude.com/code, no admin)", C_RED, "any key");
    waitRelease(); while (true) { scanKeys(); ccPump(); if (menuKey() >= 0) break; delay(10); }
    waitRelease();
    return false;
  }
  if (kvGet(r, "login") == "0") {
    uiMessage("SIGN IN ON THE COMPUTER", "App > Claude Code >", "Sign in... then come back", C_ACCENT, "ENTER continue anyway   ` back");
    waitRelease();
    while (true) { scanKeys(); ccPump(); int k = menuKey(); if (k == K_ENTER) break; if (k == K_GRAVE || k == K_BKSP) { waitRelease(); return false; } delay(10); }
    waitRelease();
  }
  return true;
}

void ccShowInfo() {
  String r;
  ccReq("INFO", r);
  String ver = kvGet(r, "ver"), login = kvGet(r, "login"), live = kvGet(r, "live");
  uiHeader("CLAUDE CODE ON " + macName.substring(0, 14), C_ACCENT);
  uiFont();
  D.setTextColor(C_WHITE);
  D.drawString(uiClip("Version: " + ver, SCR_W - 12), 8, 28);
  D.setTextColor(login == "1" ? C_GREEN : login == "0" ? C_RED : C_YELLOW);
  D.drawString(uiClip(login == "1" ? "Signed in" : login == "0" ? "NOT signed in" : "Sign-in: checking...", SCR_W - 12), 8, 46);
  D.setTextColor(C_WHITE);
  D.drawString(uiClip("Running sessions: " + live, SCR_W - 12), 8, 64);
  D.drawString(uiClip(String("Bypass mode: ") + (kvGet(r, "bypass") == "1" ? "allowed" : "off"), SCR_W - 12), 8, 82);
  uiFooter("any key");
  waitRelease();
  while (true) { scanKeys(); ccPump(); if (menuKey() >= 0) break; delay(10); }
  waitRelease();
}

void ccList() {
  int sel = 0, topIdx = 0;
  ccRowsList.clear(); ccTotal = 0;
  ccFetch(0, true);
  bool redraw = true;
  uint32_t lastRefresh = millis();
  waitRelease();
  while (true) {
    if (!inSession) return;
    int n = ccRowsList.size() + 1;
    if (sel >= n) sel = n - 1;
    if (sel < topIdx) topIdx = sel;
    if (sel >= topIdx + ccListRows()) topIdx = sel - ccListRows() + 1;
    if (redraw) { ccDrawList(sel, topIdx); redraw = false; }
    scanKeys(); ccPump();
    int k = menuKey();
    if (k == K_UP) { sel = (sel - 1 + n) % n; redraw = true; click(); }
    else if (k == K_DOWN) {
      sel = (sel + 1) % n; redraw = true; click();
      if (sel >= n - 2 && (int)ccRowsList.size() < ccTotal) ccFetch(ccRowsList.size(), false);
    }
    else if (k == K_TAB) { ccTabCode = !ccTabCode; sel = 0; topIdx = 0; ccRowsList.clear(); ccFetch(0, true); redraw = true; click(); }
    else if (k == K_ENTER || k == K_N) {
      click(); waitRelease();
      if (sel == 0 || k == K_N) ccNew(ccTabCode); else ccOpenRow(ccRowsList[sel - 1]);
      if (!inSession) return;
      ccFetch(0, true); sel = min(sel, (int)ccRowsList.size()); redraw = true; waitRelease();
    }
    else if (k == K_R && sel > 0) {
      String t = ccRowsList[sel - 1].title, r;
      if (uiTextInput("RENAME", "New name", t) && t.length()) { ccReq("NAME " + ccRowsList[sel - 1].id + " " + t, r); ccRowsList[sel - 1].title = t; }
      redraw = true;
    }
    else if (k == K_X && sel > 0) { String r; ccReq("END " + ccRowsList[sel - 1].id, r); ccFetch(0, true); redraw = true; }
    else if ((k == K_D || k == K_BKSP) && sel > 0) {
      if (uiConfirm("REMOVE?", ccRowsList[sel - 1].title.substring(0, 26), "Hides it here (files stay)", C_RED, ccPump)) {
        String r; ccReq("HIDE " + ccRowsList[sel - 1].id, r); ccRowsList.erase(ccRowsList.begin() + (sel - 1)); ccTotal--; sel = max(0, sel - 1);
      }
      redraw = true;
    }
    else if (k == K_I) { ccShowInfo(); redraw = true; }
    else if (k == K_H) { ccHelp(); redraw = true; }
    else if (k == K_GRAVE) { waitRelease(); return; }
    if (millis() - lastRefresh > 4000) {
      lastRefresh = millis();
      int keep = ccRowsList.size();
      if (ccFetch(0, false)) { while ((int)ccRowsList.size() < keep && (int)ccRowsList.size() < ccTotal) if (!ccFetch(ccRowsList.size(), false)) break; }
      redraw = true;
    }
    delay(8);
  }
}

// ---------------------------------------------------------------- entry point

void runClaude() {
  abortUi = false;
  if (!paired) {
    uiMessage("PAIR FIRST", "Claude mode runs through", "your paired computer.", C_ACCENT, "any key");
    waitRelease(); while (true) { scanKeys(); if (menuKey() >= 0) break; delay(10); }
    waitRelease();
    return;
  }
  connClaude = true;
  bool ok = runConnect();
  connClaude = false;
  if (!ok) return;
  if (ccCheckMac()) {
    while (true) {
      ccList();
      if (inSession) break;
      // connection dropped: offer to reconnect
      if (!uiConfirm("CONNECTION LOST", "Lost the computer.", "Reconnect?", C_RED, nullptr)) break;
      connClaude = true; ok = runConnect(); connClaude = false;
      if (!ok) break;
    }
  }
  if (inSession) { cmd("BYE"); flushTx(); delay(30); inSession = false; }
  abortUi = false;
}
