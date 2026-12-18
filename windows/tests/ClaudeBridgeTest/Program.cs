// Drives CardputerRemote.Claude.ClaudeBridge through Handle(verb, args) exactly like the Cardputer does
// (see windows/tests/sim.py), against the stand-in CLI windows/tests/fakeclaude.py.
// Run: dotnet run --project windows/tests/ClaudeBridgeTest
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using CardputerRemote;
using CardputerRemote.Claude;

static class Program
{
    static int pass, fail;
    static void Check(string name, bool ok, string? info = null)
    {
        if (ok) pass++; else fail++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok || info == null ? "" : "   -> " + Trunc(info, 400)));
    }
    static string Trunc(string s, int n) => (s.Length > n ? s[..n] + "..." : s).Replace("\u0001", "|");

    static SerialQueue Q = null!;
    static ClaudeBridge B = null!;
    static string H(string verb, string args) => Q.Invoke(() => B.Handle(verb, args));

    static readonly Dictionary<string, (int Off, string Buf)> Logs = new();
    static int PollCount;
    static bool PollSizeOk = true;

    static Dictionary<string, string> Head(string p)
    {
        var head = p.Split('\n')[0];
        var kv = new Dictionary<string, string>();
        int ti = head.IndexOf(" t=");
        if (ti >= 0) { kv["t"] = head[(ti + 3)..]; head = head[..ti]; }
        foreach (var x in head.Split(' ').Skip(1)) { int e = x.IndexOf('='); if (e > 0) kv[x[..e]] = x[(e + 1)..]; }
        return kv;
    }

    static (Dictionary<string, string> Kv, string Buf) Poll(string sid, bool waitIdle = true, double timeout = 15)
    {
        var (off, buf) = Logs.GetValueOrDefault(sid, (0, ""));
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var p = H("POLL", $"{sid} {off}");
            PollCount++;
            if (Encoding.UTF8.GetByteCount(p) > 1180) PollSizeOk = false;
            if (!p.StartsWith("ok")) throw new Exception("POLL failed: " + p);
            var kv = Head(p);
            var body = p.Contains('\n') ? p[(p.IndexOf('\n') + 1)..] : "";
            if (int.Parse(kv["o"]) != off) throw new Exception($"offset mismatch {kv["o"]} != {off}");
            buf += body; off += Encoding.UTF8.GetByteCount(body);
            Logs[sid] = (off, buf);
            if (off < int.Parse(kv["len"])) continue;
            if (!waitIdle || kv["st"] is "idle" or "wait" || sw.Elapsed.TotalSeconds > timeout) return (kv, buf);
            Thread.Sleep(100);
        }
    }
    static string NewText(string sid, int from) => Logs[sid].Buf[Math.Min(from, Logs[sid].Buf.Length)..];
    static int Mark(string sid) => (Logs.TryGetValue(sid, out var l) ? l.Buf.Length : 0);

    static List<JsonArray> ArgsLog(string dir) =>
        File.Exists(Path.Combine(dir, "args.log"))
            ? File.ReadAllLines(Path.Combine(dir, "args.log")).Select(l => (JsonArray)JsonNode.Parse(l)!).ToList() : new();
    static List<string> Args(JsonArray a) => a.Select(x => x!.GetValue<string>()).ToList();
    static string? ArgAfter(List<string> a, string flag) { int i = a.IndexOf(flag); return i >= 0 && i + 1 < a.Count ? a[i + 1] : null; }
    static JsonObject? LastResp(string dir)
    {
        var p = Path.Combine(dir, "resp.log");
        if (!File.Exists(p)) return null;
        var l = File.ReadAllLines(p).LastOrDefault(x => x.Trim().Length > 0);
        return l == null ? null : JsonNode.Parse(l) as JsonObject;
    }

    static string FindFake()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        for (; d != null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, "fakeclaude.py");
            if (File.Exists(f)) return f;
            f = Path.Combine(d.FullName, "tests", "fakeclaude.py");
            if (File.Exists(f)) return f;
        }
        throw new Exception("fakeclaude.py not found");
    }

    static void UnitChecks()
    {
        Console.WriteLine("-- helpers");
        Check("EncodeCwd windows path", Paths.EncodeCwd(@"C:\Users\me\proj") == "C--Users-me-proj", Paths.EncodeCwd(@"C:\Users\me\proj"));
        Check("EncodeCwd windows path w/ space+dot", Paths.EncodeCwd(@"D:\My Stuff\a.b_c") == "D--My-Stuff-a-b-c", Paths.EncodeCwd(@"D:\My Stuff\a.b_c"));
        Check("EncodeCwd posix path", Paths.EncodeCwd("/Users/me/proj") == "-Users-me-proj");
        Check("Unescape \\n and \\\\", TextUtil.Unescape(@"a\nb\\nc") == "a\nb\\nc", TextUtil.Unescape(@"a\nb\\nc"));
        Check("Unescape single pass", TextUtil.Unescape(@"x\\n") == @"x\n" && TextUtil.Unescape(@"end\") == "end" && TextUtil.Unescape(@"\q") == "q");
        Check("Fold quotes/dashes/ellipsis", TextUtil.Fold("I\u2019ll \u201Cgo\u201D \u2014 now\u2026") == "I'll \"go\" - now...", TextUtil.Fold("I\u2019ll \u201Cgo\u201D \u2014 now\u2026"));
        Check("Fold accents/arrows/emoji/tab/cr", TextUtil.Fold("caf\u00E9 \u2192 \u00D7\u2713 \U0001F600ok\t|\r\n\u4E2D") == "cafe -> x[x] ok  |\n?", TextUtil.Fold("caf\u00E9 \u2192 \u00D7\u2713 \U0001F600ok\t|\r\n\u4E2D"));
        Check("Fold misc symbols", TextUtil.Fold("20\u00B0 \u20AC5 \u00A33 a\u2260b \u2264 \u2265 \u2022 \u00A0x \u274C") == "20deg EUR5 GBP3 a!=b <= >= *  x [ ]");
        Check("Rest keeps raw remainder", TextUtil.Rest("id  hello  world ", 1) == " hello  world " && TextUtil.Rest("a b", 2) == "" && TextUtil.Rest(" a b c", 1) == "b c");
        Check("Clip", TextUtil.Clip("abcdefghij", 8) == "abcde..." && TextUtil.Clip("abc", 8) == "abc");
        Check("OneLine", TextUtil.OneLine("\n\n  first line  \nsecond") == "first line");
        Check("QuoteMsvc", Launcher.QuoteMsvc(@"C:\a b\") == "\"C:\\a b\\\\\"" && Launcher.QuoteMsvc("say \"hi\"") == "\"say \\\"hi\\\"\"", Launcher.QuoteMsvc(@"C:\a b\"));
        var cl = Launcher.CmdLine(@"C:\Users\Jo Doe\AppData\Roaming\npm\claude.cmd", new[] { "-p", "--tools", "WebSearch,WebFetch", @"C:\x y\p.txt" });
        Check("cmd.exe command line", cl == "\"C:\\Users\\Jo Doe\\AppData\\Roaming\\npm\\claude.cmd\" \"-p\" \"--tools\" \"WebSearch,WebFetch\" \"C:\\x y\\p.txt\"", cl);
        Check("NaturalCompare", new[] { "b10", "B2", "a" }.OrderBy(x => x, Comparer<string>.Create(TextUtil.NaturalCompare)).SequenceEqual(new[] { "a", "B2", "b10" }));
    }

    static int Main()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cpr-bridge-test-" + Guid.NewGuid().ToString("N")[..8]);
        var logDir = Path.Combine(tmp, "fakelogs");
        Directory.CreateDirectory(logDir);
        Environment.SetEnvironmentVariable("CPR_CLAUDE_HOME", tmp);
        Environment.SetEnvironmentVariable("CPR_CLAUDE", FindFake());
        Environment.SetEnvironmentVariable("CPR_FAKE_LOGDIR", logDir);
        Environment.SetEnvironmentVariable("CPR_PROMPT_FILES", "1");
        Environment.SetEnvironmentVariable("CLAUDE_SHOULD_NOT_LEAK", "1");
        Q = new SerialQueue("test-engine");
        B = new ClaudeBridge(Q);
        try
        {
            UnitChecks();
            Scenario(tmp, logDir);
        }
        catch (Exception e) { Check("scenario ran to the end", false, e.ToString()); }
        finally
        {
            try { Q.Invoke(() => B.EndAll()); } catch { }
            Thread.Sleep(500);
            try { Directory.Delete(tmp, true); } catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
        }
        Console.WriteLine($"\n{pass} passed, {fail} failed");
        return fail == 0 ? 0 : 1;
    }

    static void Scenario(string tmp, string logDir)
    {
        Console.WriteLine("-- sign-in state / INFO");
        Check("Paths use CPR_CLAUDE_HOME", Paths.ProjectsDir.StartsWith(tmp) && Paths.ChatDir.StartsWith(tmp), Paths.ProjectsDir);
        Q.Invoke(() => B.RefreshLoginState(true));
        var sw = Stopwatch.StartNew();
        while (Q.Invoke(() => B.Status.LoggedIn) == -1 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(100);
        var st = Q.Invoke(() => B.Status);
        Check("Status Found/Version/LoggedIn/Path", st.Found && st.Version == "9.9.9" && st.LoggedIn == 1 && st.Path != null, st.ToString());
        var info = H("INFO", "");
        Check("INFO", info == "ok cli=1 ver=9.9.9 login=1 bypass=0 live=0", info);

        Console.WriteLine("-- chat session");
        var r = H("NEW", "chat sonnet default default");
        Check("NEW chat", r.StartsWith("ok ") && r.Length == 3 + 36, r);
        var sid = r[3..];
        Check("SEND chat", H("SEND", sid + @" hi there\nsecond line") == "ok");
        var (kv, buf) = Poll(sid);
        Check("chat reply", buf.Contains("\u0001Uhi there\nsecond line") && buf.Contains("\u0001AHello from fake Claude. You said: hi there\nsecond line"), buf);
        Check("chat POLL header", kv["st"] == "idle" && kv["c"] == "1" && kv["ctx"] == "4" && kv["m"] == "sonnet" && kv["k"] == "chat" && kv["p"] == "-" && kv["t"] == "hi there", string.Join(" ", kv));
        var a0 = Args(ArgsLog(logDir).Last());
        var spf = ArgAfter(a0, "--system-prompt-file");
        Check("chat args", ArgAfter(a0, "--session-id") == sid && ArgAfter(a0, "--model") == "sonnet" && ArgAfter(a0, "--tools") == "WebSearch,WebFetch"
              && a0.Contains("--strict-mcp-config") && ArgAfter(a0, "--permission-prompt-tool") == "stdio" && !a0.Contains("--permission-mode"), string.Join(" ", a0));
        Check("system prompt file", spf != null && File.ReadAllText(spf) == ClaudeBridge.ChatPrompt, spf);

        Console.WriteLine("-- code session + permission");
        var proj = Path.Combine(tmp, "proj");
        foreach (var d in new[] { "b10", "B2", "a", ".hidden" }) Directory.CreateDirectory(Path.Combine(proj, d));
        r = H("NEW", "code opus acceptEdits high " + proj);
        Check("NEW code", r.StartsWith("ok "), r);
        var csid = r[3..];
        H("SEND", csid + " please edit a file");
        (kv, buf) = Poll(csid);
        Check("waiting for permission", kv["st"] == "wait" && kv["p"] == "req1", string.Join(" ", kv));
        Check("POLL reports the project folder", kv.TryGetValue("f", out var fv) && fv.Replace('\u001f', ' ').EndsWith("/proj"), string.Join(" ", kv));
        var a1 = Args(ArgsLog(logDir).Last());
        Check("code args", ArgAfter(a1, "--model") == "opus" && ArgAfter(a1, "--permission-mode") == "acceptEdits" && ArgAfter(a1, "--effort") == "high"
              && ArgAfter(a1, "--append-system-prompt-file") is string apf && File.ReadAllText(apf) == ClaudeBridge.CodeAppend && !a1.Contains("--tools"), string.Join(" ", a1));
        Check("FOLD in streamed text", buf.Contains("I'll create the file - \"notes.txt\"."), buf);
        Check("tool line", buf.Contains("\u0001TWrite: /tmp/x/notes.txt (2 lines)"), buf);
        var pg = H("PGET", csid);
        Check("PGET permission", pg == "ok req1 P Write\nWrite /tmp/x/notes.txt (2 lines)\nline1\nline2\n", pg);
        Check("PERM always", H("PERM", csid + " req1 always") == "ok");
        var dup = H("PERM", csid + " req1 always");
        Check("duplicate PERM", dup == "err already answered", dup);
        int m = Mark(csid);
        (kv, buf) = Poll(csid);
        var nt = NewText(csid, m);
        Check("after allow", kv["st"] == "idle" && nt.Contains("\u0001IAlways allowed: Write: /tmp/x/notes.txt (2 lines)") && nt.Contains("\u0001RFile created") && nt.Contains("\u0001ADone."), nt);
        var resp = LastResp(logDir);
        var inner = resp?["response"] as JsonObject;
        Check("updatedPermissions passthrough", inner?["behavior"]?.GetValue<string>() == "allow"
              && inner?["updatedPermissions"]?[0]?["type"]?.GetValue<string>() == "addRules"
              && inner?["updatedPermissions"]?[0]?["rules"]?[0]?["toolName"]?.GetValue<string>() == "Write"
              && inner?["updatedInput"]?["file_path"]?.GetValue<string>() == "/tmp/x/notes.txt"
              && inner?["toolUseID"] != null, resp?.ToJsonString());

        Console.WriteLine("-- AskUserQuestion");
        H("SEND", csid + " ask me");
        (kv, _) = Poll(csid);
        pg = H("PGET", csid);
        Check("PGET question", kv["st"] == "wait" && pg == "ok req2 Q AskUserQuestion\nQ:Which color?\nO:Red - warm\nO:Blue - cool\n", pg);
        Check("PERM answer", H("PERM", $"{csid} req2 answer 1") == "ok");
        m = Mark(csid);
        (kv, _) = Poll(csid);
        nt = NewText(csid, m);
        resp = LastResp(logDir);
        Check("answer delivered", nt.Contains("\u0001IAnswered: Blue") && nt.Contains("You picked {\"Which color?\": \"Blue\"}")
              && resp?["response"]?["updatedInput"]?["answers"]?["Which color?"]?.GetValue<string>() == "Blue", nt);
        H("SEND", csid + " ask again");
        Poll(csid);
        Check("PERM typed answer", H("PERM", $"{csid} req3 answer t:Green please") == "ok");
        Poll(csid);
        Check("typed answer delivered", LastResp(logDir)?["response"]?["updatedInput"]?["answers"]?["Which color?"]?.GetValue<string>() == "Green please");

        Console.WriteLine("-- MODEL / PMODE / EFFORT / NAME");
        Check("MODEL haiku", H("MODEL", csid + " haiku") == "ok");
        Check("MODEL bad", H("MODEL", csid + " gpt") == "err bad model");
        Check("PMODE plan", H("PMODE", csid + " plan") == "ok");
        var byp = H("PMODE", csid + " bypassPermissions");
        Check("PMODE bypass refused", byp.StartsWith("err Turn on 'Allow bypass mode'"), byp);
        Q.Invoke(() => B.Settings.AllowBypass = true);
        Check("PMODE bypass allowed with AllowBypass", H("PMODE", csid + " bypassPermissions") == "ok");
        Q.Invoke(() => B.Settings.AllowBypass = false);
        H("PMODE", csid + " plan");
        Check("EFFORT low", H("EFFORT", csid + " low") == "ok");
        Check("NAME", H("NAME", csid + " My test session") == "ok");
        Thread.Sleep(500);
        (kv, buf) = Poll(csid);
        Check("POLL reflects settings", kv["m"] == "haiku" && kv["pm"] == "plan" && kv["e"] == "low" && kv["t"] == "My test session", string.Join(" ", kv));
        Check("idle process ended by EFFORT", !Q.Invoke(() => B.LiveRows()).Any(x => x.Id == csid));

        Console.WriteLine("-- LIST / FOLD / DIR");
        var lc = H("LIST", "code 0");
        Check("LIST code", lc.StartsWith("ok total=1 off=0\n") && lc.Contains($"\n{csid}\tidle\t") && lc.Contains("\tMy test session\t") && lc.EndsWith("/proj"), lc);
        var lch = H("LIST", "chat 0");
        Check("LIST chat", lch.StartsWith("ok total=1 off=0\n") && lch.Contains($"\n{sid}\tidle\t") && lch.Contains("\thi there\t") && lch.EndsWith("/Chats"), lch);
        // A transcript written by Claude Code elsewhere (old, so not "busy").
        var proj2 = Path.Combine(tmp, "other proj");
        Directory.CreateDirectory(proj2);
        var diskId = Guid.NewGuid().ToString();
        var pdir = Path.Combine(Paths.ProjectsDir, Paths.EncodeCwd(proj2));
        Directory.CreateDirectory(pdir);
        var jf = Path.Combine(pdir, diskId + ".jsonl");
        File.WriteAllLines(jf, new[]
        {
            new JsonObject { ["type"] = "user", ["isMeta"] = true, ["cwd"] = proj2, ["message"] = new JsonObject { ["role"] = "user", ["content"] = "<command>x</command>" } }.ToJsonString(),
            new JsonObject { ["type"] = "user", ["cwd"] = proj2, ["message"] = new JsonObject { ["role"] = "user", ["content"] = "Disk session hello\nmore" } }.ToJsonString(),
            new JsonObject { ["type"] = "assistant", ["cwd"] = proj2, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = "Sure \u2014 reading it." },
                new JsonObject { ["type"] = "tool_use", ["id"] = "t1", ["name"] = "Read", ["input"] = new JsonObject { ["file_path"] = Path.Combine(proj2, "x.txt") } }) } }.ToJsonString(),
        });
        File.SetLastWriteTimeUtc(jf, DateTime.UtcNow.AddMinutes(-10));
        Thread.Sleep(4200); // disk scan is cached 4 s
        lc = H("LIST", "code 0");
        Check("LIST code includes disk transcript", lc.StartsWith("ok total=2") && lc.Contains($"\n{diskId}\tidle\t") && lc.Contains("\tDisk session hello\t") && lc.Contains("/other proj"), lc);
        Q.Invoke(() => B.Settings.PinnedFolders = new() { proj });
        var fo = H("FOLD", "0");
        Check("FOLD", fo.StartsWith("ok total=2 off=0\n") && fo.Contains("\n" + Paths.ToDevice(proj)) && fo.Contains("\n" + Paths.ToDevice(proj2)), fo);
        var dir = H("DIR", "0 " + proj);
        Check("DIR sorted, hidden skipped", dir == $"ok total=3 off=0 path={Paths.ToDevice(proj)}\na\nB2\nb10", dir);
        var dh = H("DIR", "0 ~");
        Check("DIR ~", dh.StartsWith("ok total=") && dh.Split('\n')[0].EndsWith(" path=~"), dh.Split('\n')[0]);
        Check("DIR missing", H("DIR", "0 " + Path.Combine(tmp, "nope")) == "err Not a folder");
        Check("DIR offset", H("DIR", "2 " + proj) == $"ok total=3 off=2 path={Paths.ToDevice(proj)}\nb10");
        var op = H("OPEN", diskId + " 0");
        Check("OPEN disk session", op == "ok " + diskId, op);
        (kv, buf) = Poll(diskId);
        Check("history loaded", buf == "\u0001UDisk session hello\nmore\u0001ASure - reading it.\u0001TRead: x.txt" && kv["k"] == "code", buf);
        File.SetLastWriteTimeUtc(jf, DateTime.UtcNow);
        var busyId = Guid.NewGuid().ToString();
        var jf2 = Path.Combine(pdir, busyId + ".jsonl");
        File.Copy(jf, jf2);
        File.SetLastWriteTimeUtc(jf2, DateTime.UtcNow);
        Check("OPEN busy", H("OPEN", busyId + " 0") == "err busy");
        op = H("OPEN", busyId + " 1");
        Check("OPEN fork", op.StartsWith("ok ") && op[3..] != busyId, op);
        var fk = op[3..];
        (kv, buf) = Poll(fk);
        Check("fork title + note", kv["t"] == "Disk session hello (copy)" && buf.EndsWith("\u0001ICopy of a session that is open elsewhere. Your next message continues it here."), kv["t"]);
        H("SEND", fk + " hello fork");
        Poll(fk);
        var af = Args(ArgsLog(logDir).Last());
        Check("fork args", ArgAfter(af, "--resume") == busyId && af.Contains("--fork-session"), string.Join(" ", af));
        Check("OPEN unknown", H("OPEN", "nope 0") == "err Session not found");

        Console.WriteLine("-- long reply");
        PollCount = 0;
        m = Mark(sid);
        H("SEND", sid + " long please");
        (kv, buf) = Poll(sid, timeout: 30);
        nt = NewText(sid, m);
        Check("long reply complete", nt.Contains("word0 word1 ") && nt.Contains("word1499 ") && kv["st"] == "idle" && int.Parse(kv["len"]) == Logs[sid].Off, $"len={kv["len"]} got={Logs[sid].Off}");
        Check($"long reply via many POLLs ({PollCount})", PollCount >= 10);
        Check("every POLL reply <= 1180 bytes", PollSizeOk);

        Console.WriteLine("-- STOP while waiting");
        H("SEND", csid + " edit again");
        (kv, _) = Poll(csid);
        var a2 = Args(ArgsLog(logDir).Last());
        Check("resumed after EFFORT with new flags", ArgAfter(a2, "--resume") == csid && ArgAfter(a2, "--effort") == "low" && ArgAfter(a2, "--model") == "haiku" && ArgAfter(a2, "--permission-mode") == "plan", string.Join(" ", a2));
        Check("waiting before STOP", kv["st"] == "wait", kv["st"]);
        var live = Q.Invoke(() => B.LiveRows());
        Check("LiveRows", live.Any(x => x.Id == csid && x.Kind == "code" && x.Title == "My test session" && x.State == "wait" && x.Folder == Paths.Abbrev(proj)), string.Join("; ", live));
        m = Mark(csid);
        Check("STOP", H("STOP", csid) == "ok");
        Thread.Sleep(500);
        (kv, _) = Poll(csid);
        nt = NewText(csid, m);
        Check("after STOP", kv["p"] == "-" && kv["st"] == "idle" && nt.Contains("\u0001IDenied: Write") && nt.Contains("\u0001IInterrupted.") && nt.Contains("OK, I won't."), nt);
        Check("STOP denied via control_response", LastResp(logDir)?["response"]?["behavior"]?.GetValue<string>() == "deny");

        Console.WriteLine("-- sign-in failure");
        m = Mark(sid);
        H("SEND", sid + " fail now");
        Poll(sid);
        nt = NewText(sid, m);
        Check("sign-in message", nt.Contains("\u0001AFailed to authenticate: OAuth session expired") && nt.Contains("\u0001EFailed to authenticate")
              && nt.Contains($"\u0001EClaude Code isn't signed in on the {Paths.HostName}."), nt);

        Console.WriteLine("-- END / resume / HIDE");
        m = Mark(csid);
        Check("END", H("END", csid) == "ok");
        Thread.Sleep(700);
        (kv, _) = Poll(csid, waitIdle: false);
        nt = NewText(csid, m);
        Check("ended", kv["st"] == "idle" && nt.Contains("\u0001ISession ended. Send a message to resume it.") && !nt.Contains("\u0001EClaude Code stopped"), nt);
        Check("not live after END", !Q.Invoke(() => B.LiveRows()).Any(x => x.Id == csid));
        m = Mark(csid);
        H("SEND", csid + " after end");
        Poll(csid);
        nt = NewText(csid, m);
        var a3 = Args(ArgsLog(logDir).Last());
        Check("resume on next SEND", nt.Contains("You said: after end") && ArgAfter(a3, "--resume") == csid, nt);
        Check("HIDE", H("HIDE", csid) == "ok");
        lc = H("LIST", "code 0");
        Check("hidden from LIST", !lc.Contains(csid), lc);
        var stj = JsonNode.Parse(File.ReadAllText(Paths.StateFile));
        Check("state persisted", stj?["names"]?[csid]?.GetValue<string>() == "My test session" && stj?["hidden"]?.AsArray().Any(x => x!.GetValue<string>() == csid) == true, stj?.ToJsonString());

        Console.WriteLine("-- misc");
        Check("unknown verb", H("BOGUS", "") == "err unknown command");
        Check("POLL unknown", H("POLL", "nope 0") == "err Session not found");
        Check("PGET none", H("PGET", sid) == "err none");
        Check("SEND empty", H("SEND", sid + "   ") == "err empty");
        Check("NEW code missing folder", H("NEW", "code default default default " + Path.Combine(tmp, "missing")) == "err Folder not found");
        Check("no CLAUDE* env vars reach the CLI", !File.Exists(Path.Combine(logDir, "envleak.log")),
              File.Exists(Path.Combine(logDir, "envleak.log")) ? File.ReadAllText(Path.Combine(logDir, "envleak.log")) : null);
        Q.Invoke(() => B.EndAll());
        Thread.Sleep(800);
        Check("EndAll stops everything", Q.Invoke(() => B.LiveRows()).Count == 0);
        Check("INFO live=0 after EndAll", H("INFO", "").EndsWith("live=0"));
    }
}
