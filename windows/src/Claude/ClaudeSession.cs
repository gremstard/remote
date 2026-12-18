// Session state (CCSession / CCPerm / CCDiskInfo in the Swift version) and JSON accessors that mirror
// Swift's `as? String` / `as? Bool` / `as? Int` casts on JSONSerialization output.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CardputerRemote.Claude;

internal sealed class CCPerm
{
    public required string ReqID;
    public required string Tool;
    public required JsonObject Input;
    public string? ToolUseID;
    public JsonNode? Suggestions;
    public required string Detail;
}

internal sealed class CCSession
{
    public readonly string Key;              // id the Cardputer uses (stable)
    public string CliID;                     // Claude Code's own session id (changes when forked)
    public readonly string Kind;             // "chat" | "code"
    public string Cwd;
    public string Title;
    public string Model;
    public string PermMode;
    public string Effort;
    public bool ResumeOnSpawn;               // transcript exists on disk -> --resume
    public bool ForkOnSpawn;
    public Process? Process;
    public Stream? Stdin;
    public string State = "idle";            // idle | start | run | wait | err
    public List<byte> Log = new();
    public int LogBase;
    public byte LastKind;
    public List<CCPerm> Perms = new();
    public double Cost;
    public double CostBase;                  // cost from earlier processes of this session
    public DateTime LastActivity = DateTime.UtcNow;
    public HashSet<string> StreamedMsgIDs = new();
    public string? CurMsgID;
    public bool InText;
    public string StderrTail = "";
    public bool UserEnded;
    public bool NeedLogin;
    public List<byte> OutBuf = new();
    public int TurnsThisProcess;
    public int CtxTokens;

    public CCSession(string key, string cliID, string kind, string cwd, string title, string model, string permMode, string effort, bool resume)
    {
        Key = key; CliID = cliID; Kind = kind; Cwd = cwd; Title = title; Model = model; PermMode = permMode; Effort = effort; ResumeOnSpawn = resume;
    }

    public bool Running
    {
        get
        {
            var p = Process;
            if (p == null) return false;
            try { return !p.HasExited; } catch { return false; }
        }
    }
    public int LogEnd => LogBase + Log.Count;
}

internal sealed record CCDiskInfo(string Id, string Path, string Cwd, string Title, DateTime MTime);

internal static class J
{
    public static JsonNode? Get(JsonNode? n, string k) => n is JsonObject o && o.TryGetPropertyValue(k, out var v) ? v : null;
    public static JsonObject? Obj(JsonNode? n, string k) => Get(n, k) as JsonObject;
    public static JsonArray? Arr(JsonNode? n, string k) => Get(n, k) as JsonArray;
    public static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    public static string? Str(JsonNode? n, string k) => Str(Get(n, k));
    public static string S(JsonNode? n, string k) => Str(n, k) ?? "";
    public static bool? Bool(JsonNode? n, string k)
    {
        var v = Get(n, k) as JsonValue;
        if (v == null) return null;
        return v.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    }
    public static bool IsTrue(JsonNode? n, string k) => Bool(n, k) == true;
    public static int? Int(JsonNode? n, string k)
    {
        var v = Get(n, k) as JsonValue;
        if (v == null || v.GetValueKind() != JsonValueKind.Number) return null;
        try { var d = v.GetValue<double>(); return d == Math.Floor(d) && Math.Abs(d) < int.MaxValue ? (int)d : null; } catch { return null; }
    }
    public static double? Dbl(JsonNode? n, string k)
    {
        var v = Get(n, k) as JsonValue;
        if (v == null || v.GetValueKind() != JsonValueKind.Number) return null;
        try { return v.GetValue<double>(); } catch { return null; }
    }
    public static IEnumerable<JsonObject> Objs(JsonArray? a) => a == null ? Enumerable.Empty<JsonObject>() : a.OfType<JsonObject>();

    public static JsonObject? Parse(ReadOnlySpan<byte> line)
    {
        try { return JsonNode.Parse(line) as JsonObject; } catch { return null; }
    }
}
