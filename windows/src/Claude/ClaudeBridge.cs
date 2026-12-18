// ============================================================================
//  Claude bridge: runs Claude Code (the `claude` CLI) on this computer for the Cardputer.
//  Port of mac/Sources/CardputerRemote/ClaudeBridge.swift (replies are byte-compatible).
//
//  Each session is one `claude -p --input-format stream-json --output-format stream-json`
//  process. Permission prompts come back over stdio as `control_request` / `can_use_tool`
//  messages, are shown on the Cardputer, and are answered with `control_response`.
//
//  The transcript for the Cardputer is an append-only ASCII log of records:
//     \x01<kind><text>   kind: U user, A assistant, T tool call, R tool output, I info, E error
//  The Cardputer pulls it by byte offset (POLL), so lost UDP packets are just re-asked for.
//
//  Threading: every field is only touched on `Queue`; process reader threads Post back to it.
// ============================================================================
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static CardputerRemote.Claude.TextUtil;
using static CardputerRemote.Claude.Transcripts;

namespace CardputerRemote.Claude;

public sealed class ClaudeBridge : IClaudeBridge
{
    public SerialQueue Queue { get; }
    public ClaudeSettings Settings { get; set; } = new();
    public Action<string>? OnLog { get; set; }
    public Action? OnChange { get; set; }

    private readonly Dictionary<string, CCSession> _sessions = new();
    private readonly Dictionary<string, (DateTime, CCDiskInfo?)> _diskCache = new();
    private List<CCDiskInfo> _diskList = new();
    private DateTime _lastScan = DateTime.MinValue;
    private readonly Dictionary<string, string> _names = new();
    private readonly HashSet<string> _hidden = new();
    private Dictionary<string, string?>? _env;
    private (DateTime Checked, int LoggedIn, string Version) _login = (DateTime.MinValue, -1, "");
    private bool _checkingLogin;

    public static readonly string[] Models = { "default", "opus", "sonnet", "haiku", "fable" };
    public static readonly string[] Modes = { "default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions" };
    public static readonly string[] Efforts = { "default", "low", "medium", "high", "xhigh", "max" };

    public const string ChatPrompt =
        "You are Claude, an AI assistant made by Anthropic. The user is chatting with you from an M5Stack Cardputer, " +
        "a tiny handheld with a 240x135 screen that shows about 40 characters by 13 lines and can only display ASCII. " +
        "Keep answers short and direct unless the user asks for more. Use plain text and short paragraphs. Avoid tables, " +
        "wide code blocks, emoji and heavy markdown. You can search the web and fetch pages when that helps.";
    public const string CodeAppend =
        "The user is driving this session remotely from an M5Stack Cardputer: a 40-column, 13-line ASCII screen with a " +
        "small keyboard. Keep your messages to the user short and plain. Avoid tables and wide code blocks in replies; " +
        "describe changes briefly instead of printing whole diffs.";

    /// Windows: system prompts are passed with --system-prompt-file / --append-system-prompt-file
    /// (no quoting through cmd.exe). CPR_PROMPT_FILES=1 forces this elsewhere (tests).
    static readonly bool UsePromptFiles = Paths.Win || Environment.GetEnvironmentVariable("CPR_PROMPT_FILES") == "1";

    public ClaudeBridge(SerialQueue queue)
    {
        Queue = queue;
        LoadState();
    }

    private void Log(string s) => OnLog?.Invoke("Claude: " + s);
    private Dictionary<string, string?> Env => _env ??= Launcher.BuildEnv();
    private static DateTime Now => DateTime.UtcNow;

    // ------------------------------------------------------------------ persisted names / hidden

    private void LoadState()
    {
        try
        {
            if (!File.Exists(Paths.StateFile)) return;
            var j = JsonNode.Parse(File.ReadAllText(Paths.StateFile)) as JsonObject;
            if (J.Obj(j, "names") is JsonObject n) foreach (var kv in n) if (J.Str(kv.Value) is string v) _names[kv.Key] = v;
            if (J.Arr(j, "hidden") is JsonArray h) foreach (var x in h) if (J.Str(x) is string v) _hidden.Add(v);
        }
        catch (Exception e) { Log("could not read state: " + e.Message); }
    }

    private void SaveState()
    {
        try
        {
            var n = new JsonObject();
            foreach (var kv in _names) n[kv.Key] = kv.Value;
            var j = new JsonObject { ["names"] = n, ["hidden"] = new JsonArray(_hidden.Select(x => (JsonNode?)x).ToArray()) };
            Directory.CreateDirectory(Paths.DataDir);
            var tmp = Paths.StateFile + ".tmp";
            File.WriteAllText(tmp, j.ToJsonString());
            File.Move(tmp, Paths.StateFile, true);
        }
        catch (Exception e) { Log("could not save state: " + e.Message); }
    }

    // ------------------------------------------------------------------ CLI discovery / sign-in state

    public string? ClaudePath => Launcher.FindClaude(Settings.ClaudePath, Env);

    public ClaudeStatus Status
    {
        get { var p = ClaudePath; return new ClaudeStatus(p != null, _login.Version, _login.LoggedIn, p); }
    }

    /// Checks `claude --version` and `claude auth status` in the background (cached 60 s).
    public void RefreshLoginState(bool force = false)
    {
        if (_checkingLogin || !(force || (Now - _login.Checked).TotalSeconds > 60)) return;
        var path = ClaudePath;
        if (path == null) return;
        _checkingLogin = true;
        var env = Env;
        Task.Run(() =>
        {
            var (vo, ve) = Launcher.RunToEnd(path, new[] { "--version" }, env);
            var vs = (vo + ve).Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var ver = vs.Length > 0 ? vs[0] : "?";
            var (so, se) = Launcher.RunToEnd(path, new[] { "auth", "status" }, env);
            int li = ParseLoggedIn(so) ?? ParseLoggedIn(so + se) ?? -1;
            Queue.Post(() =>
            {
                _login = (Now, li, ver.Trim());
                _checkingLogin = false;
                OnChange?.Invoke();
            });
        });
    }

    static int? ParseLoggedIn(string s)
    {
        s = s.Trim();
        int a = s.IndexOf('{'), b = s.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try { return J.Bool(JsonNode.Parse(s.Substring(a, b - a + 1)), "loggedIn") is bool v ? (v ? 1 : 0) : null; }
        catch { return null; }
    }

    // ------------------------------------------------------------------ disk sessions

    private void ScanDisk(bool force = false)
    {
        if (!force && (Now - _lastScan).TotalSeconds <= 4) return;
        _lastScan = Now;
        var files = new List<(string, DateTime)>();
        try
        {
            if (Directory.Exists(Paths.ProjectsDir))
                foreach (var dp in Directory.EnumerateDirectories(Paths.ProjectsDir))
                {
                    try
                    {
                        foreach (var p in Directory.EnumerateFiles(dp, "*.jsonl"))
                            try { files.Add((p, File.GetLastWriteTimeUtc(p))); } catch { }
                    }
                    catch { }
                }
        }
        catch { }
        files.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        var list = new List<CCDiskInfo>();
        foreach (var (p, m) in files.Take(150))
        {
            if (_diskCache.TryGetValue(p, out var c) && c.Item1 == m) { if (c.Item2 != null) list.Add(c.Item2); continue; }
            var info = ParseHead(p, m);
            _diskCache[p] = (m, info);
            if (info != null) list.Add(info);
        }
        _diskList = list;
    }

    private CCDiskInfo? DiskInfo(string id)
    {
        var d = _diskList.FirstOrDefault(x => x.Id == id);
        if (d != null) return d;
        ScanDisk(force: true);
        return _diskList.FirstOrDefault(x => x.Id == id);
    }

    private static string KindOf(string cwd) => Paths.Eq(cwd, Paths.ChatDir) ? "chat" : "code";

    // ------------------------------------------------------------------ process

    private List<string> BuildArgs(CCSession s)
    {
        var args = new List<string> { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                                      "--include-partial-messages", "--permission-prompt-tool", "stdio" };
        if (s.Model != "default") args.AddRange(new[] { "--model", s.Model });
        if (s.PermMode != "default") args.AddRange(new[] { "--permission-mode", s.PermMode });
        if (s.Effort != "default") args.AddRange(new[] { "--effort", s.Effort });
        if (Settings.AllowBypass) args.Add("--allow-dangerously-skip-permissions");
        if (s.ResumeOnSpawn)
        {
            args.AddRange(new[] { "--resume", s.CliID });
            if (s.ForkOnSpawn) args.Add("--fork-session");
        }
        else args.AddRange(new[] { "--session-id", s.CliID });
        if (s.Kind == "chat")
        {
            args.AddRange(new[] { "--tools", "WebSearch,WebFetch", "--allowedTools", "WebSearch", "WebFetch", "--strict-mcp-config" });
            if (UsePromptFiles) args.AddRange(new[] { "--system-prompt-file", PromptFile("chat-system-prompt.txt", ChatPrompt) });
            else args.AddRange(new[] { "--system-prompt", ChatPrompt });
        }
        else
        {
            if (UsePromptFiles) args.AddRange(new[] { "--append-system-prompt-file", PromptFile("code-append-prompt.txt", CodeAppend) });
            else args.AddRange(new[] { "--append-system-prompt", CodeAppend });
        }
        return args;
    }

    private static string PromptFile(string name, string text)
    {
        var dir = Path.Combine(Paths.DataDir, "prompts");
        var p = Path.Combine(dir, name);
        try
        {
            Directory.CreateDirectory(dir);
            if (!File.Exists(p) || File.ReadAllText(p) != text) File.WriteAllText(p, text, new UTF8Encoding(false));
        }
        catch { }
        return p;
    }

    private string? Spawn(CCSession s)
    {
        var path = ClaudePath;
        if (path == null) return $"Claude Code not found on the {Paths.HostName}. Install it: claude.com/code";
        var args = BuildArgs(s);
        Process p;
        try
        {
            var psi = Launcher.StartInfo(path, args, s.Cwd, Env);
            p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!p.Start()) return "Could not start Claude Code";
        }
        catch (Exception e) { return "Could not start Claude Code: " + e.Message; }

        s.Process = p;
        s.Stdin = p.StandardInput.BaseStream;
        s.OutBuf.Clear();
        s.StderrTail = "";
        s.State = "start";
        s.UserEnded = false;
        s.CostBase += s.Cost; s.Cost = 0;
        s.TurnsThisProcess = 0;
        s.ResumeOnSpawn = true;   // later restarts resume this conversation
        s.ForkOnSpawn = false;

        var stdout = p.StandardOutput.BaseStream;
        var stderr = p.StandardError.BaseStream;
        var outThread = new Thread(() =>
        {
            var buf = new byte[65536];
            try
            {
                while (true)
                {
                    int n = stdout.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    var chunk = buf.AsSpan(0, n).ToArray();
                    Queue.Post(() => Ingest(s, chunk));
                }
            }
            catch { }
            // All output is queued before the end is reported.
            int code = -1;
            try { p.WaitForExit(); code = p.ExitCode; } catch { }
            Queue.Post(() => { if (ReferenceEquals(s.Process, p)) ProcessEnded(s, code); });
        }) { IsBackground = true, Name = "claude-out" };
        outThread.Start();
        var errThread = new Thread(() =>
        {
            var buf = new byte[8192];
            try
            {
                while (true)
                {
                    int n = stderr.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    var t = Encoding.UTF8.GetString(buf, 0, n);
                    Queue.Post(() => { var all = s.StderrTail + t; s.StderrTail = all.Length > 1500 ? all.Substring(all.Length - 1500) : all; });
                }
            }
            catch { }
        }) { IsBackground = true, Name = "claude-err" };
        errThread.Start();
        // Fallback if a grandchild keeps stdout open after claude itself exited.
        p.Exited += (_, _) => Task.Delay(3000).ContinueWith(_ => Queue.Post(() =>
        {
            if (!ReferenceEquals(s.Process, p)) return;
            int code = -1; try { code = p.ExitCode; } catch { }
            ProcessEnded(s, code);
        }));

        Write(s, new JsonObject { ["type"] = "control_request", ["request_id"] = "init-" + ShortId(), ["request"] = new JsonObject { ["subtype"] = "initialize" } });
        Log($"started {s.Kind} session {s.Key[..Math.Min(8, s.Key.Length)]} in {Paths.Abbrev(s.Cwd)}");
        return null;
    }

    private static string ShortId() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private void Write(CCSession s, JsonObject obj)
    {
        var h = s.Stdin;
        if (h == null) return;
        try
        {
            var line = Encoding.UTF8.GetBytes(obj.ToJsonString() + "\n");
            h.Write(line, 0, line.Length);
            h.Flush();
        }
        catch (Exception e) { Log("write failed: " + e.Message); }
    }

    private void Control(CCSession s, JsonObject req) =>
        Write(s, new JsonObject { ["type"] = "control_request", ["request_id"] = "cp-" + ShortId(), ["request"] = req });

    private void ProcessEnded(CCSession s, int code)
    {
        var p = s.Process;
        s.Process = null; s.Stdin = null;
        try { p?.Dispose(); } catch { }
        s.Perms.Clear();
        if (s.State != "idle" && !s.UserEnded && code != 0)
        {
            var lines = s.StderrTail.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var err = OneLine(lines.Length > 0 ? lines[^1] : "");
            Append(s, 'E', $"Claude Code stopped (exit {code})" + (err.Length == 0 ? "" : ": " + Clip(err, 160)));
        }
        s.State = "idle";
        s.InText = false;
        OnChange?.Invoke();
    }

    private void EndProcess(CCSession s)
    {
        var p = s.Process;
        if (p == null) return;
        s.UserEnded = true;
        try { s.Stdin?.Close(); } catch { }
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    // ------------------------------------------------------------------ stream-json events

    private void Ingest(CCSession s, byte[] d)
    {
        s.OutBuf.AddRange(d);
        int start = 0;
        while (true)
        {
            int nl = s.OutBuf.IndexOf(10, start);
            if (nl < 0) break;
            if (nl > start)
            {
                var line = s.OutBuf.GetRange(start, nl - start).ToArray();
                if (J.Parse(line) is JsonObject j)
                {
                    try { HandleEvent(s, j); } catch (Exception e) { Log("event error: " + e.Message); }
                }
            }
            start = nl + 1;
        }
        if (start > 0) s.OutBuf.RemoveRange(0, start);
        OnChange?.Invoke();
    }

    private void HandleEvent(CCSession s, JsonObject j)
    {
        s.LastActivity = Now;
        var type = J.S(j, "type");
        bool sub = J.Str(j, "parent_tool_use_id") != null;   // subagent traffic: keep the main transcript clean
        switch (type)
        {
            case "system":
                switch (J.Str(j, "subtype"))
                {
                    case "init":
                        if (J.Str(j, "session_id") is string sid && sid != s.CliID) s.CliID = sid;
                        if (J.Str(j, "permissionMode") is string pm) s.PermMode = pm;
                        break;
                    case "status":
                        if (J.Str(j, "status") == "compacting") Append(s, 'I', "Compacting conversation...");
                        break;
                    case "compact_boundary": Append(s, 'I', "Context compacted."); break;
                }
                break;

            case "stream_event":
            {
                if (sub || J.Obj(j, "event") is not JsonObject e) return;
                switch (J.Str(e, "type"))
                {
                    case "message_start":
                        s.CurMsgID = J.Str(J.Obj(e, "message"), "id");
                        if (s.State != "wait") s.State = "run";
                        if (J.Obj(J.Obj(e, "message"), "usage") is JsonObject u)
                            s.CtxTokens = (J.Int(u, "input_tokens") ?? 0) + (J.Int(u, "cache_read_input_tokens") ?? 0) + (J.Int(u, "cache_creation_input_tokens") ?? 0);
                        break;
                    case "content_block_start":
                        s.InText = false;
                        break;
                    case "content_block_delta":
                        if (J.Obj(e, "delta") is JsonObject dl && J.Str(dl, "type") == "text_delta" && J.Str(dl, "text") is string t)
                        {
                            if (s.CurMsgID != null) s.StreamedMsgIDs.Add(s.CurMsgID);
                            AppendText(s, t);
                        }
                        break;
                }
                break;
            }

            case "assistant":
            {
                if (J.Obj(j, "message") is not JsonObject msg) return;
                var id = J.S(msg, "id");
                bool streamed = s.StreamedMsgIDs.Contains(id);
                foreach (var b in J.Objs(J.Arr(msg, "content")))
                {
                    switch (J.Str(b, "type"))
                    {
                        case "text":
                            if (!streamed && !sub && J.Str(b, "text") is { Length: > 0 } t)
                            {
                                Append(s, 'A', t);
                                if (t.Contains("Failed to authenticate") || t.Contains("Not logged in") || t.Contains("/login")) s.NeedLogin = true;
                            }
                            break;
                        case "tool_use":
                            var name = J.Str(b, "name") ?? "?";
                            Append(s, 'T', (sub ? "  " : "") + ToolSummary(name, J.Obj(b, "input") ?? new JsonObject(), s.Cwd));
                            break;
                    }
                }
                s.InText = false;
                break;
            }

            case "user":
            {
                if (sub || J.Obj(j, "message") is not JsonObject msg || J.Arr(msg, "content") is not JsonArray arr) return;
                foreach (var b in J.Objs(arr))
                {
                    if (J.Str(b, "type") != "tool_result") continue;
                    var text = ResultText(J.Get(b, "content")).Trim();
                    if (J.IsTrue(b, "is_error"))
                        Append(s, 'R', "! " + Clip(OneLine(text), 140));
                    else if (text.Length > 0)
                    {
                        var all = Lines(text);
                        var o = string.Join("\n", all.Take(3).Select(l => Clip(l, 120)));
                        if (all.Count > 3) o += $"\n... ({all.Count} lines)";
                        Append(s, 'R', o);
                    }
                }
                break;
            }

            case "result":
            {
                s.TurnsThisProcess++;
                if (J.Dbl(j, "total_cost_usd") is double c) s.Cost = c;
                if (J.IsTrue(j, "is_error"))
                {
                    var msg = J.S(j, "result");
                    if (msg.Length == 0 && J.Arr(j, "errors") is JsonArray errs)
                    {
                        var strs = errs.Select(J.Str).ToList();
                        if (strs.All(x => x != null)) msg = string.Join("; ", strs);
                    }
                    if (msg.Length == 0) msg = (J.Str(j, "subtype") ?? "error").Replace("_", " ");
                    if (msg.Contains("authenticate") || msg.Contains("login")) s.NeedLogin = true;
                    if (!(J.Str(j, "subtype") == "success" && msg.Length == 0)) Append(s, 'E', Clip(msg, 300));
                }
                if (s.NeedLogin)
                {
                    Append(s, 'E', $"Claude Code isn't signed in on the {Paths.HostName}. Open Cardputer Remote on the {Paths.HostName} and click 'Sign in to Claude Code', or run: claude auth login");
                    s.NeedLogin = false;
                    _login.Checked = DateTime.MinValue;
                }
                s.Perms.Clear();
                s.State = "idle";
                s.InText = false;
                break;
            }

            case "control_request":
            {
                var rid = J.S(j, "request_id");
                if (J.Obj(j, "request") is not JsonObject req) return;
                if (J.Str(req, "subtype") == "can_use_tool")
                {
                    var tool = J.Str(req, "tool_name") ?? "?";
                    var input = J.Obj(req, "input") ?? new JsonObject();
                    var detail = tool == "AskUserQuestion" ? QuestionDetail(input) : PermDetail(tool, input, req, s.Cwd);
                    s.Perms.Add(new CCPerm
                    {
                        ReqID = rid, Tool = tool, Input = (JsonObject)input.DeepClone(), ToolUseID = J.Str(req, "tool_use_id"),
                        Suggestions = J.Get(req, "permission_suggestions")?.DeepClone(), Detail = detail,
                    });
                    s.State = "wait";
                }
                else
                {
                    // Hooks / SDK MCP / dialogs aren't used by this host.
                    Write(s, new JsonObject
                    {
                        ["type"] = "control_response",
                        ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = rid, ["error"] = "not supported by Cardputer Remote" },
                    });
                }
                break;
            }

            case "control_cancel_request":
            {
                var rid = J.S(j, "request_id");
                s.Perms.RemoveAll(p => p.ReqID == rid);
                if (s.Perms.Count == 0 && s.State == "wait") s.State = "run";
                break;
            }

            case "control_response":
            {
                if (J.Obj(j, "response") is JsonObject r && J.Str(r, "subtype") == "error" && J.Str(r, "error") is string e
                    && !J.S(r, "request_id").StartsWith("init"))
                    Append(s, 'E', Clip(e, 200));
                break;
            }
        }
    }

    // ------------------------------------------------------------------ session operations

    private CCSession NewSession(string kind, string cwd, string model, string mode, string effort)
    {
        var id = Guid.NewGuid().ToString().ToLowerInvariant();
        var s = new CCSession(id, id, kind, cwd, kind == "chat" ? "New chat" : "New session", model, mode, effort, false);
        _sessions[id] = s;
        Append(s, 'I', kind == "chat" ? "New chat. Type a message below." : $"New session in {Paths.ToDevice(cwd)}");
        return s;
    }

    private CCSession? Session(string key)
    {
        if (_sessions.TryGetValue(key, out var s)) return s;
        var d = DiskInfo(key);
        if (d == null) return null;
        s = new CCSession(d.Id, d.Id, KindOf(d.Cwd), d.Cwd, _names.GetValueOrDefault(d.Id) ?? d.Title, "default", "default", "default", true);
        LoadHistory(s, d.Path);
        _sessions[d.Id] = s;
        return s;
    }

    private string? Send(CCSession s, string text)
    {
        if (!s.Running)
        {
            if (!Directory.Exists(s.Cwd)) return $"Folder no longer exists: {Paths.ToDevice(s.Cwd)}";
            if (Spawn(s) is string e) return e;
        }
        if (s.Title == "New chat" || s.Title == "New session") s.Title = Clip(OneLine(text), 60);
        Append(s, 'U', text);
        if (s.State != "wait") s.State = "run";
        Write(s, new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
            ["parent_tool_use_id"] = null,
            ["session_id"] = s.CliID,
        });
        s.LastActivity = Now;
        return null;
    }

    private string? Answer(CCSession s, string rid, string verb, string extra)
    {
        int idx = s.Perms.FindIndex(p => p.ReqID == rid);
        if (idx < 0) return "already answered";
        var p = s.Perms[idx];
        s.Perms.RemoveAt(idx);
        JsonObject resp;
        switch (verb)
        {
            case "allow":
            case "always":
                resp = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = p.Input.DeepClone() };
                if (verb == "always" && p.Suggestions is JsonArray sug && sug.Count > 0) resp["updatedPermissions"] = sug.DeepClone();
                Append(s, 'I', (verb == "always" ? "Always allowed: " : "Allowed: ") + ToolSummary(p.Tool, p.Input, s.Cwd));
                break;
            case "answer":
            {
                var input = (JsonObject)p.Input.DeepClone();
                var answers = new List<KeyValuePair<string, string>>();
                void set(string q, string a) { answers.RemoveAll(x => x.Key == q); answers.Add(new(q, a)); }
                var qs = J.Objs(J.Arr(p.Input, "questions")).ToList();
                if (extra.StartsWith("t:"))
                {
                    if (qs.Count > 0 && J.Str(qs[0], "question") is string q) set(q, extra.Substring(2));
                }
                else
                {
                    var parts = extra.Split(';');
                    for (int qi = 0; qi < qs.Count && qi < parts.Length; qi++)
                    {
                        var opts = J.Objs(J.Arr(qs[qi], "options")).ToList();
                        var labels = parts[qi].Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(x => long.TryParse(x, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? (long?)v : null)
                            .Where(v => v != null && v >= 0 && v < opts.Count)
                            .Select(v => J.S(opts[(int)v!.Value], "label")).ToList();
                        if (J.Str(qs[qi], "question") is string qt && labels.Count > 0) set(qt, string.Join(", ", labels));
                    }
                }
                var ao = new JsonObject();
                foreach (var kv in answers) ao[kv.Key] = kv.Value;
                input["answers"] = ao;
                resp = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
                Append(s, 'I', "Answered: " + Clip(string.Join("; ", answers.Select(x => x.Value)), 120));
                break;
            }
            default:
                resp = new JsonObject { ["behavior"] = "deny", ["message"] = "The user denied this from the Cardputer." };
                Append(s, 'I', "Denied: " + ToolSummary(p.Tool, p.Input, s.Cwd));
                break;
        }
        if (p.ToolUseID != null) resp["toolUseID"] = p.ToolUseID;
        Write(s, new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = rid, ["response"] = resp },
        });
        if (s.Perms.Count == 0 && s.State == "wait") s.State = "run";
        return null;
    }

    /// Ends idle Claude processes after a while to save memory (they resume transparently).
    public void Housekeeping()
    {
        foreach (var s in _sessions.Values)
            if (s.Running && s.State == "idle" && (Now - s.LastActivity).TotalMinutes > 30) EndProcess(s);
    }

    // ------------------------------------------------------------------ listing

    private static string StateOf(CCSession s) => s.Running ? s.State : "idle";

    private sealed record Row(string Key, string State, long Age, string Title, string Folder, DateTime Time);

    private List<Row> Rows(string kind)
    {
        ScanDisk();
        var o = new Dictionary<string, Row>();
        foreach (var d in _diskList)
        {
            if (KindOf(d.Cwd) != kind || _hidden.Contains(d.Id)) continue;
            bool busyElsewhere = (Now - d.MTime).TotalSeconds < 90 && !_sessions.ContainsKey(d.Id);
            o[d.Id] = new Row(d.Id, busyElsewhere ? "ext" : "idle", (long)(Now - d.MTime).TotalSeconds,
                              _names.GetValueOrDefault(d.Id) ?? d.Title, Paths.ToDevice(d.Cwd), d.MTime);
        }
        foreach (var s in _sessions.Values)
        {
            if (s.Kind != kind || _hidden.Contains(s.Key)) continue;
            var dt = o.TryGetValue(s.Key, out var ex) ? ex.Time : DateTime.MinValue;
            var t = s.LastActivity > dt ? s.LastActivity : dt;
            bool running = s.Running;
            if (!running && s.Log.Count == 0) continue;
            if (!running && ex == null && s.TurnsThisProcess == 0 && s.CostBase == 0 && !s.ResumeOnSpawn) continue;
            o[s.Key] = new Row(s.Key, StateOf(s), (long)(Now - t).TotalSeconds, _names.GetValueOrDefault(s.Key) ?? s.Title, Paths.ToDevice(s.Cwd), t);
        }
        var list = o.Values.ToList();
        list.Sort((a, b) =>
        {
            int ra = a.State == "wait" ? 0 : 1, rb = b.State == "wait" ? 0 : 1;
            return ra != rb ? ra.CompareTo(rb) : b.Time.CompareTo(a.Time);
        });
        return list;
    }

    private List<string> Folders()
    {
        ScanDisk();
        var seen = new HashSet<string>(Paths.Win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var o = new List<string>();
        foreach (var f in Settings.PinnedFolders.Concat(_diskList.Select(d => d.Cwd)))
        {
            if (Paths.Eq(f, Paths.ChatDir) || seen.Contains(Paths.Norm(f))) continue;
            if (!Directory.Exists(f)) continue;
            seen.Add(Paths.Norm(f)); o.Add(f);
        }
        return o;
    }

    private static List<string> SubFolders(string path)
    {
        var o = new List<string>();
        try
        {
            foreach (var d in new DirectoryInfo(path).EnumerateDirectories())
            {
                if (d.Name.StartsWith('.')) continue;
                if (Paths.Win)
                {
                    try { if ((d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue; } catch { }
                }
                o.Add(d.Name);
            }
        }
        catch { }
        o.Sort(NaturalCompare);
        return o;
    }

    private static List<string> Drives()
    {
        var o = new List<string>();
        try { foreach (var d in DriveInfo.GetDrives()) { try { if (d.IsReady) o.Add(d.Name.TrimEnd('\\', '/')); } catch { } } } catch { }
        return o;
    }

    // ------------------------------------------------------------------ command dispatch (from the Cardputer)

    static long ParseLong(string s) => long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : 0;
    static int ParseOff(string s) => (int)Math.Clamp(ParseLong(s), 0, int.MaxValue);

    /// Returns the reply payload: first line "ok ..." or "err <message>".
    public string Handle(string verb, string args)
    {
        var a = Words(args);
        string arg(int i) => i < a.Count ? a[i] : "";
        string rest(int i) => Rest(args, i);
        switch (verb)
        {
            case "INFO":
            {
                RefreshLoginState();
                int n = _sessions.Values.Count(x => x.Running);
                var ver = _login.Version;
                return $"ok cli={(ClaudePath != null ? 1 : 0)} ver={(ver.Length == 0 ? "?" : ver)} login={_login.LoggedIn} bypass={(Settings.AllowBypass ? 1 : 0)} live={n}";
            }

            case "LIST":
            {
                var rs = Rows(arg(0) == "chat" ? "chat" : "code");
                int off = ParseOff(arg(1));
                var o = new StringBuilder($"ok total={rs.Count} off={off}");
                int size = Encoding.UTF8.GetByteCount(o.ToString());
                foreach (var r in rs.Skip(off).Take(8))
                {
                    var line = $"\n{r.Key}\t{r.State}\t{r.Age}\t{Clip(Fold(r.Title), 60)}\t{TailClip(Fold(r.Folder), 40)}";
                    int ls = Encoding.UTF8.GetByteCount(line);
                    if (size + ls > 1150) break;
                    o.Append(line); size += ls;
                }
                return o.ToString();
            }

            case "FOLD":
            {
                var fs = Folders();
                int off = ParseOff(arg(0));
                var o = new StringBuilder($"ok total={fs.Count} off={off}");
                foreach (var f in fs.Skip(off).Take(8)) o.Append('\n').Append(Clip(Fold(Paths.ToDevice(f)), 120));
                return o.ToString();
            }

            case "DIR":
            {
                int off = ParseOff(arg(0));
                var req = rest(1);
                var path = Paths.FromDevice(req, emptyIsHome: !Paths.Win);
                List<string> subs;
                string shown;
                if (path == null) { subs = Drives(); shown = "/"; }      // Windows: "this computer"
                else
                {
                    if (!Directory.Exists(path)) return "err Not a folder";
                    subs = SubFolders(path);
                    shown = Paths.ToDevice(path);
                }
                var o = new StringBuilder($"ok total={subs.Count} off={off} path={Fold(shown)}");
                int size = Encoding.UTF8.GetByteCount(o.ToString());
                foreach (var n in subs.Skip(off).Take(10))
                {
                    var line = "\n" + Clip(Fold(n), 60);
                    int ls = Encoding.UTF8.GetByteCount(line);
                    if (size + ls > 1150) break;
                    o.Append(line); size += ls;
                }
                return o.ToString();
            }

            case "NEW":
            {
                // NEW <chat|code> <model> <mode> <effort> [path]
                var kind = arg(0) == "chat" ? "chat" : "code";
                var model = Models.Contains(arg(1)) ? arg(1) : Settings.DefaultModel;
                var mode = Modes.Contains(arg(2)) ? arg(2) : "default";
                if (mode == "bypassPermissions" && !Settings.AllowBypass) mode = "default";
                var effort = Efforts.Contains(arg(3)) ? arg(3) : "default";
                var cwd = Paths.ChatDir;
                if (kind == "code")
                {
                    var p = Paths.FromDevice(rest(4), emptyIsHome: true);
                    if (p == null || !Directory.Exists(p)) return "err Folder not found";
                    cwd = p;
                }
                if (ClaudePath == null) return $"err Claude Code is not installed on the {Paths.HostName}";
                var s = NewSession(kind, cwd, model, mode, effort);
                OnChange?.Invoke();
                return "ok " + s.Key;
            }

            case "OPEN":
            {
                // OPEN <id> <fork 0|1>
                var key = arg(0);
                if (_sessions.TryGetValue(key, out var ex)) return "ok " + ex.Key;
                var d = DiskInfo(key);
                if (d == null) return "err Session not found";
                if (arg(1) == "1")
                {
                    var nk = Guid.NewGuid().ToString().ToLowerInvariant();
                    var s = new CCSession(nk, d.Id, KindOf(d.Cwd), d.Cwd, Clip(_names.GetValueOrDefault(d.Id) ?? d.Title, 50) + " (copy)",
                                          "default", "default", "default", true) { ForkOnSpawn = true };
                    LoadHistory(s, d.Path);
                    Append(s, 'I', "Copy of a session that is open elsewhere. Your next message continues it here.");
                    _sessions[nk] = s;
                    return "ok " + nk;
                }
                if ((Now - d.MTime).TotalSeconds < 90) return "err busy";
                var s2 = Session(key);
                return s2 == null ? "err Session not found" : "ok " + s2.Key;
            }

            case "POLL":
            {
                // POLL <id> <offset>
                var s = _sessions.GetValueOrDefault(arg(0)) ?? Session(arg(0));
                if (s == null) return "err Session not found";
                int off = (int)Math.Max(s.LogBase, Math.Min(s.LogEnd, ParseLong(arg(1))));
                var pid = s.Perms.Count > 0 ? s.Perms[0].ReqID : "-";
                long cost = (long)Math.Round((s.CostBase + s.Cost) * 100, MidpointRounding.AwayFromZero);
                var title = Clip(Fold(_names.GetValueOrDefault(s.Key) ?? s.Title), 50).Replace("\n", " ");
                var head = $"ok st={StateOf(s)} o={off} len={s.LogEnd} p={pid} m={s.Model} pm={s.PermMode} e={s.Effort} c={cost} ctx={s.CtxTokens / 1000} k={s.Kind}{(s.Kind == "code" ? " f=" + TailClip(Fold(Paths.ToDevice(s.Cwd)), 60).Replace(' ', '\u001f') : "")} t={title}";
                head = Prefix(head, 240);
                int room = 1180 - Encoding.UTF8.GetByteCount(head) - 1;
                int from = off - s.LogBase;
                int to = Math.Min(s.Log.Count, from + Math.Max(0, room));
                var body = new List<byte>(Math.Max(0, to - from));
                for (int i = from; i < to; i++) if (s.Log[i] != 0) body.Add(s.Log[i]);
                return head + "\n" + Encoding.UTF8.GetString(body.ToArray());
            }

            case "PGET":
            {
                if (!_sessions.TryGetValue(arg(0), out var s) || s.Perms.Count == 0) return "err none";
                var p = s.Perms[0];
                return $"ok {p.ReqID} {(p.Tool == "AskUserQuestion" ? "Q" : "P")} {Fold(p.Tool)}\n" + p.Detail;
            }

            case "SEND":
            {
                // SEND <id> <text with \n escaped>
                var s = _sessions.GetValueOrDefault(arg(0)) ?? Session(arg(0));
                if (s == null) return "err Session not found";
                var text = Unescape(rest(1));
                if (TrimH(text).Length == 0) return "err empty";
                if (Send(s, text) is string e) { Append(s, 'E', e); return "err " + e; }
                OnChange?.Invoke();
                return "ok";
            }

            case "PERM":
            {
                // PERM <id> <reqid> <allow|always|deny|answer> [extra]
                if (!_sessions.TryGetValue(arg(0), out var s)) return "err Session not found";
                if (Answer(s, arg(1), arg(2), rest(3)) is string e) return "err " + e;
                OnChange?.Invoke();
                return "ok";
            }

            case "STOP":
            {
                if (!_sessions.TryGetValue(arg(0), out var s)) return "err Session not found";
                if (s.Running)
                {
                    // Deny anything pending, then interrupt the turn.
                    foreach (var p in s.Perms.ToList()) Answer(s, p.ReqID, "deny", "");
                    Control(s, new JsonObject { ["subtype"] = "interrupt" });
                    Append(s, 'I', "Interrupted.");
                }
                return "ok";
            }

            case "MODEL":
            {
                if (!_sessions.TryGetValue(arg(0), out var s) || !Models.Contains(arg(1))) return "err bad model";
                s.Model = arg(1);
                if (s.Running) Control(s, new JsonObject { ["subtype"] = "set_model", ["model"] = arg(1) == "default" ? null : arg(1) });
                Append(s, 'I', $"Model: {arg(1)}");
                return "ok";
            }

            case "PMODE":
            {
                if (!_sessions.TryGetValue(arg(0), out var s) || !Modes.Contains(arg(1))) return "err bad mode";
                if (arg(1) == "bypassPermissions" && !Settings.AllowBypass) return $"err Turn on 'Allow bypass mode' in the {Paths.HostName} app first";
                s.PermMode = arg(1);
                if (s.Running) Control(s, new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = arg(1) });
                Append(s, 'I', $"Permission mode: {arg(1)}");
                return "ok";
            }

            case "EFFORT":
            {
                if (!_sessions.TryGetValue(arg(0), out var s) || !Efforts.Contains(arg(1))) return "err bad effort";
                s.Effort = arg(1);
                // Effort is a launch flag: restart the (idle) process; the next message resumes with it.
                if (s.Running && s.State == "idle") EndProcess(s);
                Append(s, 'I', $"Effort: {arg(1)}" + (s.Running && !s.UserEnded ? " (applies after this turn)" : ""));
                return "ok";
            }

            case "END":
            {
                if (!_sessions.TryGetValue(arg(0), out var s)) return "ok";
                EndProcess(s);
                Append(s, 'I', "Session ended. Send a message to resume it.");
                return "ok";
            }

            case "NAME":
            {
                var key = arg(0);
                var title = Prefix(rest(1), 60);
                if (title.Length == 0) return "err empty";
                _names[key] = title;
                if (_sessions.TryGetValue(key, out var s)) s.Title = title;
                SaveState();
                return "ok";
            }

            case "HIDE":
            {
                var key = arg(0);
                if (_sessions.TryGetValue(key, out var s)) { EndProcess(s); _sessions.Remove(key); }
                _hidden.Add(key);
                SaveState();
                return "ok";
            }

            default:
                return "err unknown command";
        }
    }

    // ------------------------------------------------------------------ for the host UI

    public IReadOnlyList<ClaudeLiveRow> LiveRows() =>
        _sessions.Values.Where(s => s.Running).OrderByDescending(s => s.LastActivity)
            .Select(s => new ClaudeLiveRow(s.Key, _names.GetValueOrDefault(s.Key) ?? s.Title, s.Kind, Paths.Abbrev(s.Cwd), s.State)).ToList();

    public void EndSession(string id)
    {
        if (_sessions.TryGetValue(id, out var s)) EndProcess(s);
    }

    public void EndAll()
    {
        foreach (var s in _sessions.Values) EndProcess(s);
    }
}
