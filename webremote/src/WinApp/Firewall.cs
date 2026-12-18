using System.Diagnostics;

namespace WebRemote.WinApp;

/// <summary>Read-only look at Windows Defender Firewall rules. Never elevates on its own.</summary>
static class Firewall
{
    public const string RuleName = "Web Remote";

    public static string AdminCommand(int port) =>
        $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={port} profile=private,public";

    /// <summary>Returns a human-readable assessment (best effort; netsh output is localized).</summary>
    public static async Task<string> CheckAsync(int port)
    {
        try
        {
            string all = await RunNetsh("advfirewall firewall show rule name=all dir=in verbose");
            var exe = Environment.ProcessPath ?? "";
            var blocks = all.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Where(b => b.Contains(RuleName, StringComparison.OrdinalIgnoreCase)
                         || b.Contains("WebRemote", StringComparison.OrdinalIgnoreCase)
                         || (exe.Length > 0 && b.Contains(exe, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (blocks.Count == 0)
                return "No firewall rule for Web Remote found yet. Windows will ask the first time the Mac connects " +
                       "(or already asked when the server started): tick \"Private networks\" and click Allow. " +
                       "Without admin rights, ask an admin or use \"Add rule (admin)\".";
            bool anyBlock = blocks.Any(b => b.Contains("Block", StringComparison.OrdinalIgnoreCase));
            bool anyAllow = blocks.Any(b => b.Contains("Allow", StringComparison.OrdinalIgnoreCase));
            if (anyBlock)
                return "A firewall rule BLOCKS Web Remote (probably \"Cancel\" was clicked in the Windows prompt). " +
                       "Fix: Windows Security > Firewall > Allow an app through firewall > Web Remote > tick Private, or use \"Add rule (admin)\".";
            if (anyAllow)
                return $"Firewall rule found that allows Web Remote ({blocks.Count} rule(s)). If the Mac still can't connect, " +
                       "check the network is \"Private\" or that the rule also covers Public.";
            return "Found firewall rule(s) mentioning Web Remote; could not tell whether they allow or block.";
        }
        catch (Exception ex) { return "Could not read firewall rules: " + ex.Message; }
    }

    static async Task<string> RunNetsh(string args)
    {
        var psi = new ProcessStartInfo("netsh", args)
        {
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } }
        return await outTask;
    }

    /// <summary>Explicit user action: runs netsh elevated (Windows shows the UAC prompt).</summary>
    public static bool AddRuleElevated(int port, out string? error)
    {
        error = null;
        try
        {
            var psi = new ProcessStartInfo("netsh",
                $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={port} profile=private,public")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            return p?.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { error = "Cancelled (admin approval is needed to add a firewall rule)."; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }
}
