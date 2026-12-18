// Host paths for the bridge: where transcripts / chats / state live, and how paths are shown to and
// read from the Cardputer. The device's folder browser is '/'-based (it joins with '/' and goes "up"
// with lastIndexOf('/')), so on Windows paths travel as "C:/Users/me/proj", "~/proj", drive roots as
// "C:", and "/" means "this computer" (the drive list).
using System.Text;

namespace CardputerRemote.Claude;

public static class Paths
{
    public static readonly bool Win = OperatingSystem.IsWindows();
    public static string HostName => OperatingSystem.IsMacOS() ? "Mac" : "PC";

    public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\') is var h && h.Length > 0 ? h : (Environment.GetEnvironmentVariable("HOME") ?? "/");

    /// Test override: CPR_CLAUDE_HOME=<dir> puts transcripts in <dir>/.claude/projects and the bridge's own
    /// files (Chats, state) in <dir>, so tests never touch the real ~/.claude.
    static readonly string? TestHome = Environment.GetEnvironmentVariable("CPR_CLAUDE_HOME") is { Length: > 0 } t ? Path.GetFullPath(t) : null;

    public static string ProjectsDir => Path.Combine(TestHome ?? Home, ".claude", "projects");

    /// "%APPDATA%\Cardputer Remote" on Windows, "~/Library/Application Support/Cardputer Remote" on macOS.
    public static string DataDir
    {
        get
        {
            if (TestHome != null) return TestHome;
            string baseDir = OperatingSystem.IsMacOS()
                ? Path.Combine(Home, "Library", "Application Support")
                : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.Combine(Home, ".config");
            return Path.Combine(baseDir, "Cardputer Remote");
        }
    }

    private static string? _chatDir;
    public static string ChatDir
    {
        get
        {
            if (_chatDir != null) return _chatDir;
            var d = Path.Combine(DataDir, "Chats");
            try { Directory.CreateDirectory(d); } catch { }
            return _chatDir = d;
        }
    }

    public static string StateFile => Path.Combine(DataDir, "claude-state.json");

    public static StringComparison Cmp => Win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string Norm(string p)
    {
        if (string.IsNullOrEmpty(p)) return p;
        var t = p.TrimEnd('/', '\\');
        if (t.Length == 0) return p.Substring(0, 1);
        if (Win && t.Length == 2 && t[1] == ':') return t + "\\";
        return t;
    }
    public static bool Eq(string a, string b) => string.Equals(Norm(a), Norm(b), Cmp);

    static bool IsSep(char c) => c == '/' || (Win && c == '\\');

    /// "~" + rest when under the home folder (Swift `abbrev`).
    public static string Abbrev(string path)
    {
        if (path.StartsWith(Home, Cmp) && (path.Length == Home.Length || IsSep(path[Home.Length])))
            return "~" + path.Substring(Home.Length);
        return path;
    }

    public static string Expand(string path)
    {
        if (path == "~") return Home;
        if (path.Length >= 2 && path[0] == '~' && IsSep(path[1])) return Home + path.Substring(1);
        return path;
    }

    /// Path relative to cwd when inside it, else abbreviated.
    public static string ShortPath(string p, string cwd)
    {
        var c = cwd.TrimEnd('/', '\\');
        if (p.Length > c.Length + 1 && p.StartsWith(c, Cmp) && IsSep(p[c.Length])) return p.Substring(c.Length + 1);
        return Abbrev(p);
    }

    /// Last path component (NSString.lastPathComponent).
    public static string LastComponent(string p)
    {
        var t = p.TrimEnd('/', '\\');
        if (t.Length == 0) return p.Length > 0 ? p.Substring(0, 1) : "";
        if (Win && t.Length == 2 && t[1] == ':') return t;
        int i = t.LastIndexOfAny(Win ? new[] { '/', '\\' } : new[] { '/' });
        return i < 0 ? t : t.Substring(i + 1);
    }

    /// How a host path is shown to the Cardputer (before fold).
    public static string ToDevice(string path)
    {
        var a = Abbrev(path);
        if (!Win) return a;
        a = a.Replace('\\', '/');
        if (a.Length == 3 && a[1] == ':' && a[2] == '/') a = a.Substring(0, 2);   // "C:/" -> "C:"
        return a;
    }

    /// Device path -> absolute host path. Returns null for "the drive list" (Windows "/" or "").
    /// `emptyIsHome`: Swift DIR/NEW treat "" as "~".
    public static string? FromDevice(string p, bool emptyIsHome)
    {
        if (!Win)
        {
            if (p.Length == 0) p = "~";
            return Standardize(Expand(p));
        }
        if (p.Length == 0) { if (emptyIsHome) p = "~"; else return null; }
        if (p == "/" || p == "\\") return null;
        p = p.Replace('/', '\\');
        // "\C:" or "\C:\x" (device joined "/" + "C:") -> "C:..."
        if (p.Length >= 3 && p[0] == '\\' && char.IsLetter(p[1]) && p[2] == ':') p = p.Substring(1);
        p = Expand(p);
        if (p.Length == 2 && char.IsLetter(p[0]) && p[1] == ':') p += "\\";
        return Standardize(p);
    }

    /// NSString.standardizingPath: absolute, ".." resolved, no trailing separator (except roots).
    public static string Standardize(string p)
    {
        try { p = Path.GetFullPath(p); } catch { }
        return Norm(p);
    }

    /// Claude Code's project folder name for a cwd: every non-alphanumeric char becomes '-'
    /// ("C:\Users\me\proj" -> "C--Users-me-proj", "/Users/me/proj" -> "-Users-me-proj").
    /// The bridge itself finds transcripts by scanning every project folder (like the Swift version)
    /// and reading the recorded cwd, so this is only a helper (tests, diagnostics).
    public static string EncodeCwd(string cwd)
    {
        var sb = new StringBuilder(cwd.Length);
        foreach (var c in cwd) sb.Append(c < 128 && char.IsAsciiLetterOrDigit(c) ? c : '-');
        return sb.ToString();
    }
}
