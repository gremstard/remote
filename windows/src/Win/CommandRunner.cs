using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32;
using static CardputerRemote.Win.Native;

namespace CardputerRemote.Win;

/// Console commands typed on the Cardputer ("X <line>") and named quick actions ("A <name>"),
/// ported from CommandRunner.swift with Windows equivalents. Reply lines are ASCII.
public sealed class WinCommandRunner : ICommandRunner
{
    private readonly WinInputInjector _inj;
    private readonly string _screenshotDir;
    public Func<bool> AllowShell { get; set; } = () => false;
    public Func<string, string?>? EngineCommand { get; set; }
    /// Shows a Windows notification (set by the tray UI).
    public Action<string, string>? Notify { get; set; }

    public WinCommandRunner(WinInputInjector injector, string screenshotDir)
    {
        _inj = injector;
        _screenshotDir = screenshotDir;
    }

    public const string HelpText = """
    APPS & WINDOWS
     apps            open apps
     open <app|path> launch / open
     switch <app>    bring app to front
     quit <app>      close app  (kill = force)
     hide <app>      minimize app
     url <address>   open a web page
     search <words>  web search
     find <name>     file search (home)
    SOUND & MEDIA
     vol [0-100|+|-] volume   mute / unmute
     play pause next prev
     say <text>      speak on the PC
    KEYS & TEXT
     type <text>     type text on the PC
     keys <combo>    e.g. keys ctrl+shift+t
                     (win+d, alt+f4 ...)
     clip            show PC clipboard
     copy <text>     set PC clipboard
     paste           paste (ctrl+v)
    SYSTEM
     lock  sleep  dsleep (display off)
     dark [on|off]   dark mode
     shot            screenshot to Desktop
     notify <text>   Windows notification
     battery ip wifi uptime date
     cpu mem disk top host whoami
     calc <expr>     calculator
     ls <dir>  cat <file>
     sh <command>    cmd.exe (enable in app)
    VIEW
     zoom <1-24>  mon <n>  fps <n>
     color <n>    sharp <0-2>
    """;

    // ------------------------------------------------------------------ console

    public void Run(string line, Action<List<string>> reply)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return;
        var sp = trimmed.IndexOf(' ');
        string cmd = (sp < 0 ? trimmed : trimmed[..sp]).ToLowerInvariant();
        string arg = sp < 0 ? "" : trimmed[(sp + 1)..].Trim();

        void Reply(IEnumerable<string> lines) => reply(lines.SelectMany(l => (l ?? "").Replace("\r", "").Split('\n')).Select(Clean).ToList());
        void Ok(string s) => Reply(new[] { s });
        void Bg(Func<IEnumerable<string>> work, int maxLines = 60) => Task.Run(() =>
        {
            List<string> lines;
            try { lines = work().ToList(); }
            catch (Exception e) { lines = new() { "error: " + e.Message }; }
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
            if (lines.Count > maxLines) lines = lines.Take(maxLines).Append($"... ({lines.Count - maxLines} more lines)").ToList();
            Reply(lines.Count == 0 ? new[] { "(no output)" } : lines);
        });

        // View commands handled by the engine (zoom, mon, fps, color, sharp...).
        if (EngineCommand?.Invoke(trimmed) is { } er) { Ok(er); return; }

        switch (cmd)
        {
            case "help": case "?":
                Reply(HelpText.Split('\n')); break;
            case "apps":
                Bg(() =>
                {
                    var fgPid = PidOf(GetForegroundWindow());
                    return AppWindows().GroupBy(w => w.Name).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(g => (g.Any(w => w.Pid == fgPid) ? "> " : "  ") + g.Key);
                }, 80);
                break;
            case "open": case "launch": case "run":
                if (arg.Length == 0) { Ok("usage: open <app or path>"); break; }
                Bg(() => new[] { OpenApp(arg) });
                break;
            case "switch": case "focus": case "front":
                Bg(() => new[] { FindApp(arg) is { } w ? (Activate(w.Hwnd) ? "switched to " : "could not focus ") + w.Name : "not running: " + arg });
                break;
            case "quit": case "close":
                Bg(() =>
                {
                    var wins = FindAppWindows(arg);
                    if (wins.Count == 0) return new[] { "not running: " + arg };
                    foreach (var w in wins) PostMessage(w.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return new[] { "quit " + wins[0].Name };
                });
                break;
            case "kill":
                Bg(() =>
                {
                    var wins = FindAppWindows(arg);
                    if (wins.Count == 0) return new[] { "not running: " + arg };
                    int n = 0;
                    foreach (var pid in wins.Select(w => w.Pid).Distinct())
                        try { using var p = Process.GetProcessById((int)pid); p.Kill(); n++; } catch { }
                    return new[] { n > 0 ? "killed " + wins[0].Name : "could not kill " + wins[0].Name + " (admin app?)" };
                });
                break;
            case "hide": case "min": case "minimize":
                Bg(() =>
                {
                    var wins = FindAppWindows(arg);
                    if (wins.Count == 0) return new[] { "not running: " + arg };
                    foreach (var w in wins) ShowWindow(w.Hwnd, SW_MINIMIZE);
                    return new[] { "hidden " + wins[0].Name };
                });
                break;
            case "url": case "web": case "go":
            {
                if (arg.Length == 0) { Ok("usage: url <address>"); break; }
                var s = arg.Contains("://") ? arg : "https://" + arg;
                if (Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")) { ShellOpen(u.AbsoluteUri); Ok("opening " + s); }
                else Ok("bad url");
                break;
            }
            case "search": case "google":
                ShellOpen("https://www.google.com/search?q=" + Uri.EscapeDataString(arg)); Ok("searching: " + arg); break;
            case "find":
                if (arg.Length == 0) { Ok("usage: find <name>"); break; }
                Bg(() => FindFiles(arg), 41);
                break;
            case "vol": case "volume":
                if (arg.Length == 0) Bg(() => new[] { $"volume {AudioVolume.Get()}%" + (AudioVolume.GetMute() ? " (muted)" : "") });
                else if (arg is "+" or "up") { _inj.MediaKey(WinInputInjector.Media.VolUp); Ok("volume up"); }
                else if (arg is "-" or "down") { _inj.MediaKey(WinInputInjector.Media.VolDown); Ok("volume down"); }
                else if (int.TryParse(arg.TrimEnd('%'), out var v)) { v = Math.Clamp(v, 0, 100); Bg(() => { AudioVolume.Set(v); return new[] { $"volume {v}%" }; }); }
                else Ok("usage: vol [0-100|+|-]");
                break;
            case "mute": Bg(() => { AudioVolume.SetMute(true); return new[] { "muted" }; }); break;
            case "unmute": Bg(() => { AudioVolume.SetMute(false); return new[] { "unmuted" }; }); break;
            case "play": case "pause": case "pp": _inj.MediaKey(WinInputInjector.Media.Play); Ok("play/pause"); break;
            case "next": _inj.MediaKey(WinInputInjector.Media.Next); Ok("next track"); break;
            case "prev": case "previous": _inj.MediaKey(WinInputInjector.Media.Prev); Ok("previous track"); break;
            case "say":
                if (arg.Length == 0) { Ok("usage: say <text>"); break; }
                Bg(() =>
                {
                    // Text goes through an environment variable, never through the command line.
                    RunProcess("powershell.exe", "-NoProfile -NonInteractive -Command \"Add-Type -AssemblyName System.Speech; (New-Object System.Speech.Synthesis.SpeechSynthesizer).Speak($env:CPR_SAY)\"",
                        60, new() { ["CPR_SAY"] = arg });
                    return new[] { "said" };
                });
                break;
            case "type": _inj.TypeText(arg); Ok($"typed {arg.Length} chars"); break;
            case "enter": _inj.Combo("enter"); Ok("enter"); break;
            case "keys": case "key": case "combo": Ok(_inj.Combo(arg) ? "pressed " + arg : "unknown combo: " + arg); break;
            case "clip": case "clipboard":
                Bg(() =>
                {
                    var s = Sta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
                    return s == null ? new[] { "(clipboard has no text)" } : s.Replace("\r", "").Split('\n').Take(80);
                }, 80);
                break;
            case "copy":
                Bg(() => { Sta(() => { if (arg.Length == 0) Clipboard.Clear(); else Clipboard.SetText(arg); return 0; }); return new[] { "copied to clipboard" }; });
                break;
            case "paste": _inj.Combo("ctrl+v"); Ok("pasted"); break;
            case "lock": Ok(LockWorkStation() ? "locked" : "lock failed"); break;
            case "sleep":
                Ok("sleeping");
                Task.Run(async () => { await Task.Delay(1500); SetSuspendState(false, false, false); });
                break;
            case "dsleep": case "displaysleep": case "screenoff":
                Ok("display off");
                Task.Run(async () => { await Task.Delay(800); DisplayOff(); });
                break;
            case "dark":
                Bg(() => new[] { SetDarkMode(arg.ToLowerInvariant()) });
                break;
            case "notify":
                Notify?.Invoke("Cardputer", arg.Length == 0 ? "Hello from the Cardputer" : arg);
                Ok(Notify != null ? "notification sent" : "notifications unavailable");
                break;
            case "shortcut": case "shortcuts":
                Ok("Shortcuts are macOS only. Try: open <app>, keys <combo>, sh <cmd>"); break;
            case "battery": case "batt": Ok(Battery()); break;
            case "ip": Bg(IpInfo); break;
            case "wifi":
                Bg(() =>
                {
                    var outp = RunProcess("netsh.exe", "wlan show interfaces", 10);
                    var keep = outp.Split('\n').Select(l => l.Trim())
                        .Where(l => l.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Signal", StringComparison.OrdinalIgnoreCase)
                                 || l.StartsWith("Channel", StringComparison.OrdinalIgnoreCase) || l.StartsWith("State", StringComparison.OrdinalIgnoreCase)
                                 || l.StartsWith("Receive rate", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Radio type", StringComparison.OrdinalIgnoreCase))
                        .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"\s+:\s+", ": "));
                    var list = keep.ToList();
                    return list.Count > 0 ? list : new() { "no Wi-Fi interface" };
                });
                break;
            case "uptime":
            {
                var t = TimeSpan.FromMilliseconds(Environment.TickCount64);
                Ok($"up {(int)t.TotalDays} days, {t.Hours:00}:{t.Minutes:00}");
                break;
            }
            case "date": case "time": Ok(DateTime.Now.ToString("dddd, MMMM d, yyyy HH:mm:ss", CultureInfo.InvariantCulture)); break;
            case "cpu": Bg(Cpu); break;
            case "mem": Ok(Mem()); break;
            case "disk": case "df": Bg(Disks); break;
            case "top": case "ps": Bg(Top); break;
            case "host": case "hostname": Ok(Environment.MachineName); break;
            case "whoami": Ok(Environment.UserDomainName + "\\" + Environment.UserName); break;
            case "calc": case "=":
                try { Ok(arg + " = " + Calc.Format(Calc.Eval(arg))); } catch (Exception e) { Ok("calc error: " + e.Message); }
                break;
            case "ls": case "dir": Bg(() => List(arg), 80); break;
            case "cat": case "type-file":
                Bg(() =>
                {
                    var p = ExpandPath(arg);
                    if (!File.Exists(p)) return new[] { "no such file: " + arg };
                    using var fs = File.OpenRead(p);
                    var buf = new byte[6000];
                    int n = fs.Read(buf, 0, buf.Length);
                    return Encoding.UTF8.GetString(buf, 0, n).Split('\n');
                }, 120);
                break;
            case "sh": case "$": case "!": case "cmd":
                if (!AllowShell()) { Ok("shell disabled: enable 'Allow shell commands' in the PC app"); break; }
                if (arg.Length == 0) { Ok("usage: sh <command>"); break; }
                // chcp 65001 makes most console programs print UTF-8.
                Bg(() => RunProcess("cmd.exe", "/d /s /c \"chcp 65001 >nul & " + arg + "\"", 20).Split('\n'), 120);
                break;
            case "shot": case "screenshot":
                Bg(() => new[] { Screenshot() });
                break;
            default:
                Ok($"unknown command '{cmd}'. type help");
                break;
        }
    }

    // ------------------------------------------------------------------ quick actions

    /// Returns an OSD string to show on the Cardputer, or null if unknown.
    public string? Action(string name)
    {
        var i = _inj;
        switch (name.Trim().ToLowerInvariant())
        {
            case "spotlight": i.Combo("win+s"); return "SEARCH";
            case "mission": i.Combo("win+tab"); return "TASK VIEW";
            case "appexpose": i.Combo("ctrl+alt+tab"); return "APP SWITCHER";
            case "desktop": i.Combo("win+d"); return "SHOW DESKTOP";
            case "launchpad": i.GlobeTap(); return "START MENU";
            case "notif": i.Combo("win+n"); return "NOTIFICATIONS";
            case "control": i.Combo("win+a"); return "QUICK SETTINGS";
            case "emoji": i.Combo("win+."); return "EMOJI & SYMBOLS";
            case "dictation": i.Combo("win+h"); return "VOICE TYPING";
            case "globe": i.GlobeTap(); return "START (WIN)";
            case "shot": i.Combo("win+printscreen"); return "SCREENSHOT (PICTURES)";
            case "shotsel": i.Combo("win+shift+s"); return "SELECT AREA";
            case "shotui":
                if (!ShellOpen("ms-screenclip:")) i.Combo("win+shift+s");
                return "SNIPPING TOOL";
            case "lock": LockWorkStation(); return "LOCK SCREEN";
            case "dsleep": Task.Run(async () => { await Task.Delay(800); DisplayOff(); }); return "DISPLAY SLEEP";
            case "sleep": Task.Run(async () => { await Task.Delay(1500); SetSuspendState(false, false, false); }); return "SLEEP";
            case "play": i.MediaKey(WinInputInjector.Media.Play); return "PLAY / PAUSE";
            case "next": i.MediaKey(WinInputInjector.Media.Next); return "NEXT TRACK";
            case "prev": i.MediaKey(WinInputInjector.Media.Prev); return "PREVIOUS TRACK";
            case "volup": i.MediaKey(WinInputInjector.Media.VolUp); return "VOLUME +";
            case "voldown": i.MediaKey(WinInputInjector.Media.VolDown); return "VOLUME -";
            case "mute": i.MediaKey(WinInputInjector.Media.Mute); return "MUTE";
            case "brup": Task.Run(() => Brightness(+10)); return "BRIGHTNESS +";
            case "brdown": Task.Run(() => Brightness(-10)); return "BRIGHTNESS -";
            case "kbup": case "kbdown": return "KEYBOARD LIGHT: N/A ON PC";
            case "copy": i.Combo("ctrl+c"); return "COPY";
            case "cut": i.Combo("ctrl+x"); return "CUT";
            case "paste": i.Combo("ctrl+v"); return "PASTE";
            case "undo": i.Combo("ctrl+z"); return "UNDO";
            case "redo": i.Combo("ctrl+y"); return "REDO";
            case "selall": i.Combo("ctrl+a"); return "SELECT ALL";
            case "find": i.Combo("ctrl+f"); return "FIND";
            case "save": i.Combo("ctrl+s"); return "SAVE";
            case "newtab": i.Combo("ctrl+t"); return "NEW TAB";
            case "reopentab": i.Combo("ctrl+shift+t"); return "REOPEN TAB";
            case "closetab": i.Combo("ctrl+w"); return "CLOSE";
            case "nexttab": i.Combo("ctrl+tab"); return "NEXT TAB";
            case "prevtab": i.Combo("ctrl+shift+tab"); return "PREV TAB";
            case "refresh": i.Combo("f5"); return "RELOAD";
            case "quitapp": i.Combo("alt+f4"); return "CLOSE APP";
            case "hideapp": case "minimize":
            {
                var h = GetForegroundWindow();
                if (h != IntPtr.Zero) ShowWindow(h, SW_MINIMIZE);
                return "MINIMIZE";
            }
            case "fullscreen": i.Combo("f11"); return "FULL SCREEN";
            case "forcequit": i.Combo("ctrl+shift+esc"); return "TASK MANAGER";
            case "appswitch": i.Combo("alt+tab"); return "NEXT APP";
            case "winswitch": i.Combo("alt+esc"); return "NEXT WINDOW";
            case "prefs": i.Combo("ctrl+,"); return "SETTINGS";
            case "zoomin": i.Combo("ctrl+="); return "APP ZOOM +";
            case "zoomout": i.Combo("ctrl+-"); return "APP ZOOM -";
            case "zoomreset": i.Combo("ctrl+0"); return "APP ZOOM RESET";
            case "syszoom":
                if (Process.GetProcessesByName("Magnify").Length > 0) { i.Combo("win+esc"); return "MAGNIFIER OFF"; }
                i.Combo("win+="); return "MAGNIFIER ON";
            case "syszoomin": i.Combo("win+="); return "MAGNIFIER +";
            case "syszoomout": i.Combo("win+-"); return "MAGNIFIER -";
            case "tileleft": i.Combo("win+left"); return "SNAP LEFT";
            case "tileright": i.Combo("win+right"); return "SNAP RIGHT";
            case "tilefill": i.Combo("win+up"); return "MAXIMIZE";
            case "voiceover": i.Combo("ctrl+win+enter"); return "NARRATOR";
            default: return null;
        }
    }

    // ------------------------------------------------------------------ helpers: text / processes

    private static string Clean(string s)
    {
        s = Engine.Ascii(s.Replace('\t', ' ').TrimEnd());
        return s.Length > 200 ? s[..200] : s;
    }

    internal static string RunProcess(string exe, string args, int timeoutSec, Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        using var p = Process.Start(psi);
        if (p == null) return "failed to start " + exe;
        p.StandardInput.Close();
        var sb = new StringBuilder();
        var lk = new object();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (lk) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (lk) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutSec * 1000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            lock (lk) sb.AppendLine($"(timed out after {timeoutSec}s)");
        }
        else p.WaitForExit();
        lock (lk) return sb.ToString();
    }

    internal static bool ShellOpen(string target)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return true; }
        catch { return false; }
    }

    private static T Sta<T>(Func<T> f)
    {
        T result = default!;
        Exception? err = null;
        var t = new Thread(() => { try { result = f(); } catch (Exception e) { err = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (!t.Join(5000)) throw new TimeoutException("clipboard busy");
        if (err != null) throw err;
        return result;
    }

    private static string ExpandPath(string p)
    {
        p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (p == "~") return home;
        if (p.StartsWith("~/") || p.StartsWith("~\\")) p = Path.Combine(home, p[2..]);
        if (!Path.IsPathRooted(p)) p = Path.Combine(home, p);
        return p;
    }

    private static string Tilde(string p)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return p.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? "~" + p[home.Length..] : p;
    }

    // ------------------------------------------------------------------ helpers: apps / windows

    private sealed record AppWindow(IntPtr Hwnd, uint Pid, string Name, string Title);

    private static uint PidOf(IntPtr hwnd) { GetWindowThreadProcessId(hwnd, out var pid); return pid; }

    /// Visible, un-owned, non-tool top-level windows with a title (what the taskbar shows).
    private static List<AppWindow> AppWindows()
    {
        var list = new List<(IntPtr h, uint pid, string title)>();
        uint self = (uint)Environment.ProcessId;
        EnumWindowsProc cb = (h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
            if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            uint pid = PidOf(h);
            if (pid == self) return true;
            var cls = WinFocusTracker.ClassName(h);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return true;
            list.Add((h, pid, sb.ToString()));
            return true;
        };
        EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        var names = new Dictionary<uint, string>();
        return list.Select(w =>
        {
            if (!names.TryGetValue(w.pid, out var n)) names[w.pid] = n = WinFocusTracker.AppNameForPid(w.pid).Replace('_', ' ');
            return new AppWindow(w.h, w.pid, n, w.title);
        }).ToList();
    }

    private static List<AppWindow> FindAppWindows(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        if (n.Length == 0) return new();
        var all = AppWindows();
        string Exe(AppWindow w) { try { using var p = Process.GetProcessById((int)w.Pid); return p.ProcessName.ToLowerInvariant(); } catch { return ""; } }
        foreach (var pred in new Func<AppWindow, bool>[]
        {
            w => w.Name.ToLowerInvariant() == n || Exe(w) == n,
            w => w.Name.ToLowerInvariant().StartsWith(n) || Exe(w).StartsWith(n),
            w => w.Name.ToLowerInvariant().Contains(n) || w.Title.ToLowerInvariant().Contains(n),
        })
        {
            var hit = all.Where(pred).ToList();
            if (hit.Count > 0)
            {
                var pid = hit[0].Pid;
                return hit.Where(w => w.Pid == pid).ToList();
            }
        }
        return new();
    }

    private static AppWindow? FindApp(string name) => FindAppWindows(name).FirstOrDefault();

    /// SetForegroundWindow is refused for background processes unless we share the foreground
    /// thread's input state; attach to it briefly, and fall back to the Alt-key trick.
    private bool Activate(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        var fg = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(fg, out _), me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try { BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
        finally { if (attached) AttachThreadInput(me, fgThread, false); }
        if (GetForegroundWindow() != hwnd)
        {
            _inj.TapVk(0x87 /* F24: harmless key, makes us the last input source */);
            SetForegroundWindow(hwnd);
        }
        return GetForegroundWindow() == hwnd;
    }

    private static readonly Dictionary<string, string> AppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["settings"] = "ms-settings:", ["control"] = "control.exe", ["explorer"] = "explorer.exe", ["files"] = "explorer.exe",
        ["finder"] = "explorer.exe", ["terminal"] = "wt.exe", ["cmd"] = "cmd.exe", ["powershell"] = "powershell.exe",
        ["notepad"] = "notepad.exe", ["calc"] = "calc.exe", ["calculator"] = "calc.exe", ["paint"] = "mspaint.exe",
        ["edge"] = "microsoft-edge:", ["chrome"] = "chrome.exe", ["firefox"] = "firefox.exe", ["word"] = "winword.exe",
        ["excel"] = "excel.exe", ["powerpoint"] = "powerpnt.exe", ["outlook"] = "outlook.exe", ["taskmgr"] = "taskmgr.exe",
        ["task manager"] = "taskmgr.exe", ["store"] = "ms-windows-store:", ["mail"] = "outlookmail:", ["camera"] = "microsoft.windows.camera:",
        ["snipping tool"] = "ms-screenclip:", ["code"] = "code", ["vscode"] = "code", ["spotify"] = "spotify:",
    };

    private static string OpenApp(string arg)
    {
        var path = ExpandPath(arg);
        if (File.Exists(path) || Directory.Exists(path)) return ShellOpen(path) ? "opened " + arg : "could not open " + arg;
        if (AppAliases.TryGetValue(arg, out var alias) && ShellOpen(alias)) return "opened " + arg;
        // Start menu shortcuts (what typing in Start would find).
        var lnk = FindStartMenuShortcut(arg);
        if (lnk != null && ShellOpen(lnk)) return "opened " + Path.GetFileNameWithoutExtension(lnk);
        // App Paths / PATH (chrome, winword, code ...).
        if (!arg.Contains(' ') && ShellOpen(arg)) return "opened " + arg;
        if (!arg.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !arg.Contains(' ') && ShellOpen(arg + ".exe")) return "opened " + arg;
        return "not found: " + arg;
    }

    private static string? FindStartMenuShortcut(string name)
    {
        var n = name.ToLowerInvariant();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        };
        var files = new List<string>();
        foreach (var r in roots)
        {
            try { if (Directory.Exists(r)) files.AddRange(Directory.EnumerateFiles(r, "*.*", SearchOption.AllDirectories).Where(f => f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".url", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".appref-ms", StringComparison.OrdinalIgnoreCase))); }
            catch { }
        }
        string Base(string f) => Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
        bool Junk(string f) { var b = Base(f); return b.Contains("uninstall") || b.Contains("readme") || b.Contains("help"); }
        return files.FirstOrDefault(f => Base(f) == n)
            ?? files.Where(f => !Junk(f) && Base(f).StartsWith(n)).OrderBy(f => Base(f).Length).FirstOrDefault()
            ?? files.Where(f => !Junk(f) && Base(f).Contains(n)).OrderBy(f => Base(f).Length).FirstOrDefault();
    }

    // ------------------------------------------------------------------ helpers: files

    private static IEnumerable<string> FindFiles(string name)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var results = new List<string>();
        var deadline = Environment.TickCount64 + 6000;
        var queue = new Queue<(string dir, int depth)>();
        queue.Enqueue((home, 0));
        var n = name.ToLowerInvariant();
        while (queue.Count > 0 && results.Count < 40 && Environment.TickCount64 < deadline)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                foreach (var e in Directory.EnumerateFileSystemEntries(dir))
                {
                    var fn = Path.GetFileName(e);
                    if (fn.ToLowerInvariant().Contains(n)) { results.Add(Tilde(e)); if (results.Count >= 40) break; }
                    if (depth < 7 && Directory.Exists(e) && !fn.StartsWith('.') && fn != "AppData" && fn != "node_modules"
                        && !File.GetAttributes(e).HasFlag(FileAttributes.ReparsePoint))
                        queue.Enqueue((e, depth + 1));
                }
            }
            catch { }
        }
        if (results.Count == 0) results.Add("nothing found for '" + name + "'");
        return results;
    }

    private static IEnumerable<string> List(string arg)
    {
        var dir = ExpandPath(arg.Length == 0 ? "~" : arg);
        if (!Directory.Exists(dir)) return new[] { "no such folder: " + arg };
        var dirs = Directory.EnumerateDirectories(dir).Select(d => Path.GetFileName(d) + "\\").OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        var files = Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>().OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        var all = dirs.Concat(files).ToList();
        return all.Count == 0 ? new[] { "(empty)" } : all;
    }

    private string Screenshot()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN), y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN), h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
        Directory.CreateDirectory(_screenshotDir);
        var f = Path.Combine(_screenshotDir, $"Cardputer Shot {DateTime.Now:yyyy-MM-dd 'at' HH.mm.ss}.png");
        bmp.Save(f, ImageFormat.Png);
        return "saved to Desktop";
    }

    // ------------------------------------------------------------------ helpers: system

    private static void DisplayOff() =>
        PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(2));

    private static string SetDarkMode(string v)
    {
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", true);
        bool currentlyLight = (k.GetValue("AppsUseLightTheme") as int? ?? 1) != 0;
        bool dark = v == "on" ? true : v == "off" ? false : currentlyLight;
        int light = dark ? 0 : 1;
        k.SetValue("AppsUseLightTheme", light, RegistryValueKind.DWord);
        k.SetValue("SystemUsesLightTheme", light, RegistryValueKind.DWord);
        SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet", SMTO_ABORTIFHUNG, 1000, out _);
        return dark ? "dark mode on" : "dark mode off";
    }

    private static string Battery()
    {
        if (!GetSystemPowerStatus(out var s)) return "battery: unknown";
        if (s.BatteryFlag == 128 || s.BatteryLifePercent == 255) return "no battery (" + (s.ACLineStatus == 1 ? "AC power" : "power unknown") + ")";
        var str = $"{s.BatteryLifePercent}% " + (s.ACLineStatus == 1 ? ((s.BatteryFlag & 8) != 0 ? "charging" : "on AC") : "on battery");
        if (s.ACLineStatus != 1 && s.BatteryLifeTime > 0) str += $", {s.BatteryLifeTime / 3600}:{s.BatteryLifeTime / 60 % 60:00} left";
        return str;
    }

    private static IEnumerable<string> IpInfo()
    {
        var lines = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var a in ni.GetIPProperties().UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork) lines.Add($"{ni.Name}: {a.Address}");
        }
        string pub;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            pub = http.GetStringAsync("https://api.ipify.org").GetAwaiter().GetResult().Trim();
        }
        catch { pub = "n/a"; }
        lines.Add("public: " + pub);
        return lines;
    }

    private static IEnumerable<string> Cpu()
    {
        GetSystemTimes(out var i1, out var k1, out var u1);
        Thread.Sleep(500);
        GetSystemTimes(out var i2, out var k2, out var u2);
        double idle = i2.Value - i1.Value, total = (k2.Value - k1.Value) + (u2.Value - u1.Value);   // kernel time includes idle
        double busy = total > 0 ? (1 - idle / total) * 100 : 0;
        string name = "";
        try { name = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")?.GetValue("ProcessorNameString") as string ?? ""; } catch { }
        return new[] { $"CPU usage: {busy:0}%", $"{Environment.ProcessorCount} logical cores", name.Trim() }.Where(s => s.Length > 0);
    }

    private static string Mem()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return "mem: unknown";
        double gb = 1024.0 * 1024 * 1024;
        return $"RAM {(m.ullTotalPhys - m.ullAvailPhys) / gb:0.0} / {m.ullTotalPhys / gb:0.0} GB used ({m.dwMemoryLoad}%)";
    }

    private static IEnumerable<string> Disks()
    {
        var lines = new List<string> { "drive   size   used  free  use%" };
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network)) continue;
                double gb = 1024.0 * 1024 * 1024, size = d.TotalSize / gb, free = d.AvailableFreeSpace / gb;
                lines.Add($"{d.Name,-6} {size,5:0}G {size - free,5:0}G {free,5:0}G {(size > 0 ? (size - free) / size * 100 : 0),4:0}%");
            }
            catch { }
        }
        return lines;
    }

    private static IEnumerable<string> Top()
    {
        var first = new Dictionary<int, (string name, TimeSpan cpu)>();
        foreach (var p in Process.GetProcesses())
        {
            try { first[p.Id] = (p.ProcessName, p.TotalProcessorTime); } catch { }
            p.Dispose();
        }
        var sw = Stopwatch.StartNew();
        Thread.Sleep(700);
        var rows = new List<(double pct, string name)>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (first.TryGetValue(p.Id, out var f))
                    rows.Add(((p.TotalProcessorTime - f.cpu).TotalMilliseconds / sw.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100, f.name));
            }
            catch { }
            p.Dispose();
        }
        return new[] { " %CPU COMMAND" }.Concat(rows.OrderByDescending(r => r.pct).Take(15).Select(r => $"{r.pct,5:0.0} {r.name}"));
    }

    private static void Brightness(int delta)
    {
        // Laptop panels only (WMI); external monitors ignore this.
        var ps = "$b=(Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightness -ErrorAction Stop | Select-Object -First 1).CurrentBrightness;" +
                 $"$n=[Math]::Max(0,[Math]::Min(100,$b+({delta})));" +
                 "Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightnessMethods | Invoke-CimMethod -MethodName WmiSetBrightness -Arguments @{Timeout=1;Brightness=[byte]$n} | Out-Null";
        try { RunProcess("powershell.exe", "-NoProfile -NonInteractive -Command \"" + ps + "\"", 15); } catch { }
    }
}

/// Tiny calculator: + - * / % ^, parentheses, unary minus, x as multiply, pi, e,
/// sqrt sin cos tan asin acos atan log (10) ln abs round floor ceil.
internal static class Calc
{
    public static double Eval(string s)
    {
        int i = 0;
        s = s.Replace(" ", "").Replace("x", "*").Replace("X", "*").Replace(",", "").Replace("**", "^");
        double v = Expr(s, ref i);
        if (i != s.Length) throw new FormatException($"unexpected '{s[i]}'");
        return v;
    }

    public static string Format(double v) =>
        double.IsFinite(v) && Math.Abs(v) < 1e15 && v == Math.Round(v) ? ((long)v).ToString(CultureInfo.InvariantCulture) : v.ToString("G10", CultureInfo.InvariantCulture);

    private static double Expr(string s, ref int i)
    {
        double v = Term(s, ref i);
        while (i < s.Length && (s[i] == '+' || s[i] == '-')) { char op = s[i++]; double r = Term(s, ref i); v = op == '+' ? v + r : v - r; }
        return v;
    }

    private static double Term(string s, ref int i)
    {
        double v = Power(s, ref i);
        while (i < s.Length && (s[i] == '*' || s[i] == '/' || s[i] == '%'))
        {
            char op = s[i++]; double r = Power(s, ref i);
            v = op == '*' ? v * r : op == '/' ? v / r : v % r;
        }
        return v;
    }

    private static double Power(string s, ref int i)
    {
        double b = Unary(s, ref i);
        if (i < s.Length && s[i] == '^') { i++; return Math.Pow(b, Power(s, ref i)); }   // right associative
        return b;
    }

    private static double Unary(string s, ref int i)
    {
        if (i < s.Length && s[i] == '-') { i++; return -Unary(s, ref i); }
        if (i < s.Length && s[i] == '+') { i++; return Unary(s, ref i); }
        return Atom(s, ref i);
    }

    private static double Atom(string s, ref int i)
    {
        if (i >= s.Length) throw new FormatException("missing number");
        if (s[i] == '(')
        {
            i++; double v = Expr(s, ref i);
            if (i >= s.Length || s[i] != ')') throw new FormatException("missing )");
            i++; return v;
        }
        if (char.IsLetter(s[i]))
        {
            int st = i;
            while (i < s.Length && char.IsLetter(s[i])) i++;
            var name = s[st..i].ToLowerInvariant();
            if (name == "pi") return Math.PI;
            if (name == "e") return Math.E;
            double a = Atom(s, ref i);
            return name switch
            {
                "sqrt" => Math.Sqrt(a), "sin" => Math.Sin(a), "cos" => Math.Cos(a), "tan" => Math.Tan(a),
                "asin" => Math.Asin(a), "acos" => Math.Acos(a), "atan" => Math.Atan(a),
                "log" => Math.Log10(a), "ln" => Math.Log(a), "abs" => Math.Abs(a),
                "round" => Math.Round(a), "floor" => Math.Floor(a), "ceil" => Math.Ceiling(a),
                _ => throw new FormatException("unknown function " + name),
            };
        }
        int start = i;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
        if (i < s.Length && (s[i] == 'E') && i + 1 < s.Length && (char.IsDigit(s[i + 1]) || s[i + 1] == '-' || s[i + 1] == '+'))
        { i += 2; while (i < s.Length && char.IsDigit(s[i])) i++; }
        if (start == i) throw new FormatException($"unexpected '{s[i]}'");
        return double.Parse(s[start..i], CultureInfo.InvariantCulture);
    }
}
