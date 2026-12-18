// The Cardputer transcript log (append-only ASCII records "\x01<kind><text>"), tool/permission
// summaries, and reading Claude Code's own transcripts (~/.claude/projects/*/<id>.jsonl).
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using static CardputerRemote.Claude.TextUtil;

namespace CardputerRemote.Claude;

internal static class Transcripts
{
    // ------------------------------------------------------------------ transcript log

    public static void Append(CCSession s, char kind, string text)
    {
        s.Log.Add(1); s.Log.Add((byte)kind);
        s.Log.AddRange(Encoding.ASCII.GetBytes(Fold(text)));
        s.LastKind = (byte)kind;
        s.InText = kind == 'A';
        Trim(s);
    }

    public static void AppendText(CCSession s, string text)
    {
        if (!s.InText || s.LastKind != (byte)'A') { s.Log.Add(1); s.Log.Add((byte)'A'); s.LastKind = (byte)'A'; s.InText = true; }
        s.Log.AddRange(Encoding.ASCII.GetBytes(Fold(text)));
        Trim(s);
    }

    static void Trim(CCSession s)
    {
        const int maxLen = 400_000;
        if (s.Log.Count <= maxLen) return;
        int cut = s.Log.Count - maxLen / 2;
        while (cut < s.Log.Count && s.Log[cut] != 1) cut++;
        s.Log.RemoveRange(0, cut); s.LogBase += cut;
    }

    // ------------------------------------------------------------------ summaries

    public static string ToolSummary(string name, JsonObject input, string cwd)
    {
        string str(string k) => J.S(input, k);
        string n = name;
        if (name.StartsWith("mcp__")) { var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries); n = parts.Length > 0 ? parts[^1] : name; }
        string d;
        switch (name)
        {
            case "Bash": d = OneLine(str("command")); break;
            case "Read": case "Write": case "Edit": case "MultiEdit": case "NotebookEdit":
                d = Paths.ShortPath(str("file_path").Length == 0 ? str("notebook_path") : str("file_path"), cwd);
                if (name == "Edit" || name == "MultiEdit")
                {
                    int o = LineCount(str("old_string")), nw = LineCount(str("new_string"));
                    if (o + nw > 0) d += $" (-{o} +{nw})";
                }
                if (name == "Write") d += $" ({LineCount(str("content"))} lines)";
                break;
            case "Glob": case "Grep": d = str("pattern") + (str("path").Length == 0 ? "" : " in " + Paths.ShortPath(str("path"), cwd)); break;
            case "WebFetch": d = str("url"); break;
            case "WebSearch": d = str("query"); break;
            case "Task": case "Agent": d = str("description"); break;
            case "TodoWrite": d = $"{J.Arr(input, "todos")?.Count ?? 0} items"; break;
            case "Skill": d = str("skill"); break;
            case "AskUserQuestion": d = J.Str(J.Objs(J.Arr(input, "questions")).FirstOrDefault(), "question") ?? ""; break;
            case "ExitPlanMode": d = "plan ready"; break;
            default:
                d = "";
                foreach (var kv in input) if (J.Str(kv.Value) is string sv) { d = OneLine(sv); break; }
                break;
        }
        return Clip(n + (d.Length == 0 ? "" : ": " + d), 150);
    }

    public static string ResultText(JsonNode? c)
    {
        if (J.Str(c) is string s) return s;
        if (c is JsonArray arr) return string.Join("\n", arr.Select(x => J.Str(x, "text")).Where(x => x != null));
        return "";
    }

    static readonly JsonSerializerOptions SortedJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static JsonNode? Sorted(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, Sorted(kv.Value)))),
        JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
        null => null,
        _ => n.DeepClone(),
    };

    public static string PermDetail(string tool, JsonObject input, JsonObject req, string cwd)
    {
        string str(string k) => J.S(input, k);
        var o = new StringBuilder();
        if (J.Str(req, "title") is { Length: > 0 } t) o.Append(t).Append('\n');
        else if (J.Str(req, "display_name") is { Length: > 0 } dn) o.Append(dn).Append('\n');
        switch (tool)
        {
            case "Bash":
                o.Append("Run: ").Append(str("command"));
                if (str("description").Length > 0) o.Append("\n(").Append(str("description")).Append(')');
                break;
            case "Edit": case "MultiEdit":
                o.Append("Edit ").Append(Paths.ShortPath(str("file_path"), cwd)).Append('\n');
                if (tool == "MultiEdit" && J.Arr(input, "edits") is JsonArray edits)
                {
                    foreach (var e in J.Objs(edits).Take(3))
                        o.Append("- ").Append(Clip(J.S(e, "old_string"), 160)).Append("\n+ ").Append(Clip(J.S(e, "new_string"), 160)).Append('\n');
                }
                else o.Append("- ").Append(Clip(str("old_string"), 380)).Append("\n+ ").Append(Clip(str("new_string"), 380));
                break;
            case "Write":
                o.Append("Write ").Append(Paths.ShortPath(str("file_path"), cwd)).Append($" ({LineCount(str("content"))} lines)\n").Append(Clip(str("content"), 600));
                break;
            case "NotebookEdit": o.Append("Edit notebook ").Append(Paths.ShortPath(str("notebook_path"), cwd)).Append('\n').Append(Clip(str("new_source"), 500)); break;
            case "WebFetch": o.Append("Fetch ").Append(str("url")).Append(str("prompt").Length == 0 ? "" : "\n" + Clip(str("prompt"), 300)); break;
            case "WebSearch": o.Append("Search the web: ").Append(str("query")); break;
            case "ExitPlanMode": o.Append("Approve this plan?\n").Append(Clip(str("plan"), 900)); break;
            default:
                o.Append(ToolSummary(tool, input, cwd));
                try { o.Append('\n').Append(Clip(Sorted(input)!.ToJsonString(SortedJson), 500)); } catch { }
                break;
        }
        if (J.Str(req, "decision_reason") is { Length: > 0 } r) o.Append("\n[").Append(Clip(r, 120)).Append(']');
        return Clip(Fold(o.ToString()), 1000);
    }

    public static string QuestionDetail(JsonObject input)
    {
        var o = new StringBuilder();
        foreach (var q in J.Objs(J.Arr(input, "questions")))
        {
            o.Append("Q:").Append(Fold(OneLine(J.S(q, "question")))).Append('\n');
            if (J.IsTrue(q, "multiSelect")) o.Append("M:1\n");
            foreach (var opt in J.Objs(J.Arr(q, "options")))
            {
                string l = Fold(OneLine(J.S(opt, "label"))), d = Fold(OneLine(J.S(opt, "description")));
                o.Append("O:").Append(Clip(l + (d.Length == 0 ? "" : " - " + d), 110)).Append('\n');
            }
        }
        var s = o.ToString();
        return s.Length > 1100 ? s.Substring(0, 1100) : s;
    }

    // ------------------------------------------------------------------ Claude Code transcripts on disk

    /// Text the user typed (not tool results, not injected <command>/<system> blocks).
    public static string? UserText(JsonNode? content)
    {
        string t = "";
        if (J.Str(content) is string s) t = s;
        else if (content is JsonArray arr)
            foreach (var b in J.Objs(arr)) if (J.Str(b, "type") == "text") t += J.Str(b, "text") ?? "";
        t = t.Trim();
        if (t.Length == 0 || t.StartsWith('<') || t.StartsWith("Caveat:") || t.StartsWith("[Request interrupted")) return null;
        return t;
    }

    static IEnumerable<ReadOnlyMemory<byte>> SplitLines(byte[] data, int len)
    {
        int start = 0;
        for (int i = 0; i <= len; i++)
        {
            if (i == len || data[i] == 10)
            {
                if (i > start) yield return new ReadOnlyMemory<byte>(data, start, i - start);
                start = i + 1;
            }
        }
    }

    /// cwd + first real prompt from the start of a transcript file.
    public static CCDiskInfo? ParseHead(string path, DateTime mtime)
    {
        byte[] buf;
        int n;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            buf = new byte[256 * 1024];
            n = 0;
            while (n < buf.Length) { int r = fs.Read(buf, n, buf.Length - n); if (r <= 0) break; n += r; }
        }
        catch { return null; }
        string cwd = "", title = "";
        foreach (var line in SplitLines(buf, n))
        {
            var j = J.Parse(line.Span);
            if (j == null) continue;
            if (cwd.Length == 0 && J.Str(j, "cwd") is string c) cwd = c;
            if (title.Length == 0 && J.Str(j, "type") == "user" && !J.IsTrue(j, "isMeta") && !J.IsTrue(j, "isSidechain")
                && J.Obj(j, "message") is JsonObject msg && UserText(J.Get(msg, "content")) is string t
                && !t.StartsWith("This session is being continued")) title = OneLine(t);
            if (cwd.Length > 0 && title.Length > 0) break;
        }
        if (cwd.Length == 0 || title.Length == 0) return null;
        var id = System.IO.Path.GetFileName(path).Replace(".jsonl", "");
        return new CCDiskInfo(id, path, cwd, title, mtime);
    }

    /// Rebuilds a readable transcript from a session file (last ~60 KB of it).
    public static void LoadHistory(CCSession s, string path)
    {
        byte[] data;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            data = ms.ToArray();
        }
        catch { return; }
        var tmp = new CCSession("", "", s.Kind, s.Cwd, "", "", "", "", false);
        foreach (var line in SplitLines(data, data.Length))
        {
            var j = J.Parse(line.Span);
            if (j == null || J.IsTrue(j, "isSidechain") || J.Obj(j, "message") is not JsonObject msg) continue;
            switch (J.Str(j, "type"))
            {
                case "user":
                    if (J.IsTrue(j, "isMeta")) continue;
                    if (UserText(J.Get(msg, "content")) is string t) Append(tmp, 'U', t);
                    foreach (var b in J.Objs(J.Arr(msg, "content")))
                        if (J.Str(b, "type") == "tool_result" && J.IsTrue(b, "is_error"))
                            Append(tmp, 'R', "! " + Clip(OneLine(ResultText(J.Get(b, "content"))), 110));
                    break;
                case "assistant":
                    foreach (var b in J.Objs(J.Arr(msg, "content")))
                    {
                        switch (J.Str(b, "type"))
                        {
                            case "text": if (J.Str(b, "text") is { Length: > 0 } tx) Append(tmp, 'A', tx); break;
                            case "tool_use":
                                Append(tmp, 'T', ToolSummary(J.Str(b, "name") ?? "?", J.Obj(b, "input") ?? new JsonObject(), s.Cwd));
                                break;
                        }
                    }
                    break;
            }
        }
        var bytes = tmp.Log;
        if (bytes.Count > 60_000)
        {
            int cut = bytes.Count - 60_000;
            while (cut < bytes.Count && bytes[cut] != 1) cut++;
            bytes.RemoveRange(0, cut);
            s.Log = new List<byte>(Encoding.ASCII.GetBytes("\u0001I(earlier messages not shown)"));
        }
        s.Log.AddRange(bytes);
        s.LastKind = bytes.Count == 0 ? (byte)0 : tmp.LastKind;
        s.InText = false;
    }
}
