// Locating and starting the `claude` CLI on Windows / macOS / Linux.
using System.Diagnostics;
using System.Text;

namespace CardputerRemote.Claude;

public static class Launcher
{
    /// settings path (if set) -> CPR_CLAUDE (tests) -> well-known install locations -> PATH.
    public static string? FindClaude(string settingsPath, IDictionary<string, string?> env)
    {
        if (!string.IsNullOrWhiteSpace(settingsPath))
        {
            var p = settingsPath.Trim().Trim('"');
            p = Paths.Expand(p);
            return IsRunnable(p) ? p : null;
        }
        var t = Environment.GetEnvironmentVariable("CPR_CLAUDE");
        if (!string.IsNullOrEmpty(t)) return t;

        var home = Paths.Home;
        var cands = new List<string>();
        string pathVar = (env.TryGetValue("PATH", out var pv) ? pv : null) ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        if (Paths.Win)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            cands.Add(Path.Combine(home, ".local", "bin", "claude.exe"));
            if (appData.Length > 0) cands.Add(Path.Combine(appData, "npm", "claude.cmd"));
            if (local.Length > 0) cands.Add(Path.Combine(local, "Programs", "claude", "claude.exe"));
            cands.Add(Path.Combine(home, ".claude", "local", "claude.exe"));
            foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var d = dir.Trim().Trim('"');
                if (d.Length == 0) continue;
                cands.Add(Path.Combine(d, "claude.exe"));
                cands.Add(Path.Combine(d, "claude.cmd"));
            }
        }
        else
        {
            cands.AddRange(new[] { $"{home}/.local/bin/claude", $"{home}/.claude/local/claude", "/opt/homebrew/bin/claude", "/usr/local/bin/claude" });
            foreach (var dir in pathVar.Split(':', StringSplitOptions.RemoveEmptyEntries)) cands.Add(Path.Combine(dir, "claude"));
        }
        return cands.FirstOrDefault(IsRunnable);
    }

    static bool IsRunnable(string p)
    {
        try
        {
            if (!File.Exists(p)) return false;
            if (OperatingSystem.IsWindows()) return true;
            var m = File.GetUnixFileMode(p);
            return (m & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0
                   || p.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// Child environment: ours minus anything starting with "CLAUDE" (markers of a parent Claude Code
    /// session), TERM=dumb, and on macOS the login shell's PATH (so git/node/brew work as in Terminal).
    public static Dictionary<string, string?> BuildEnv()
    {
        var cmp = Paths.Win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var e = new Dictionary<string, string?>(cmp);
        foreach (System.Collections.DictionaryEntry kv in Environment.GetEnvironmentVariables())
            e[(string)kv.Key] = kv.Value as string;
        foreach (var k in e.Keys.ToList())
            if (k.StartsWith("CLAUDE", Paths.Win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) e.Remove(k);
        e["TERM"] = "dumb";
        if (!Paths.Win)
        {
            var p = OperatingSystem.IsMacOS() ? LoginShellPath() : null;
            if (!string.IsNullOrEmpty(p)) e["PATH"] = p;
            else
            {
                var cur = Environment.GetEnvironmentVariable("PATH") ?? "";
                var extra = $"{Paths.Home}/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin";
                e["PATH"] = cur.Length > 0 ? cur + ":" + extra : extra;
            }
        }
        return e;
    }

    static string? LoginShellPath()
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("SHELL") ?? "/bin/zsh")
            { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
            psi.ArgumentList.Add("-l"); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("printf '%s' \"$PATH\"");
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var task = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } return null; }
            var s = task.Result;
            return s.Contains('/') ? s : null;
        }
        catch { return null; }
    }

    /// Builds the ProcessStartInfo for `claude <args>`.
    /// - .exe / native binary: FileName = path, ArgumentList = args (the runtime quotes each argument).
    /// - .cmd / .bat (npm shim) on Windows: %ComSpec% /d /v:off /s /c ""<path>" "arg1" "arg2" ..."
    ///   (/s strips exactly the outer quote pair; every argument is quoted with MSVC rules so the
    ///   shim's %* hands node.exe the same argv).
    /// - .py (test stand-in): run directly if executable (shebang), else via python3 / python.
    public static ProcessStartInfo StartInfo(string path, IReadOnlyList<string> args, string? cwd, IDictionary<string, string?> env)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (Paths.Win && (ext == ".cmd" || ext == ".bat"))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } cs ? cs : "cmd.exe";
            psi.Arguments = "/d /v:off /s /c \"" + CmdLine(path, args) + "\"";
        }
        else if (ext == ".py" && (Paths.Win || !IsExecutable(path)))
        {
            psi.FileName = Paths.Win ? "python" : "python3";
            psi.ArgumentList.Add(path);
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        else
        {
            psi.FileName = path;
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        if (cwd != null) psi.WorkingDirectory = cwd;
        psi.Environment.Clear();
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        return psi;
    }

    static bool IsExecutable(string p)
    {
        if (OperatingSystem.IsWindows()) return false;
        try { return (File.GetUnixFileMode(p) & UnixFileMode.UserExecute) != 0; } catch { return false; }
    }

    /// The command line placed inside cmd's outer quotes: "<path>" "<a1>" "<a2>" ...
    public static string CmdLine(string path, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        sb.Append('"').Append(path).Append('"');
        foreach (var a in args) sb.Append(' ').Append(QuoteMsvc(a));
        return sb.ToString();
    }

    /// Always-quoted argument with the MSVC CRT rules (backslashes doubled before a quote / the end).
    /// Arguments must not contain '%' or '"' to be safe through cmd.exe; the bridge never passes such
    /// arguments (system prompts go in files on Windows).
    public static string QuoteMsvc(string a)
    {
        var sb = new StringBuilder("\"");
        int bs = 0;
        foreach (var c in a)
        {
            if (c == '\\') { bs++; continue; }
            if (c == '"') { sb.Append('\\', bs * 2 + 1).Append('"'); bs = 0; continue; }
            sb.Append('\\', bs); bs = 0; sb.Append(c);
        }
        sb.Append('\\', bs * 2).Append('"');
        return sb.ToString();
    }

    /// Runs `claude <args>` to completion (for --version / auth status). Off the queue.
    public static (string Out, string Err) RunToEnd(string path, IReadOnlyList<string> args, IDictionary<string, string?> env, int timeoutMs = 15000)
    {
        try
        {
            var psi = StartInfo(path, args, null, env);
            using var p = Process.Start(psi);
            if (p == null) return ("", "");
            p.StandardInput.Close();
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } }
            try { Task.WaitAll(new Task[] { o, e }, 2000); } catch { }
            return (o.IsCompletedSuccessfully ? o.Result : "", e.IsCompletedSuccessfully ? e.Result : "");
        }
        catch { return ("", ""); }
    }
}
