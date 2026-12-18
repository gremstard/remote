using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace CardputerRemote.Win;

/// Persisted UI settings: %APPDATA%\Cardputer Remote\settings.json
public sealed class AppSettings
{
    public EngineSettings Engine { get; set; } = new();
    public ClaudeSettings Claude { get; set; } = new();
    public bool LaunchedBefore { get; set; }

    public static string DataDir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cardputer Remote");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    private static string FilePath => Path.Combine(DataDir, "settings.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (s != null) { s.Engine ??= new(); s.Claude ??= new(); s.Claude.PinnedFolders ??= new(); return s.Sanitized(); }
            }
        }
        catch (Exception e) { Program.LogCrash("settings load: " + e.Message); }
        return new AppSettings();
    }

    public AppSettings Sanitized()
    {
        Engine.MaxFPS = Math.Clamp(Engine.MaxFPS, 5, 30);
        Engine.MaxQuality = Math.Clamp(Engine.MaxQuality, 30, 95);
        Engine.PacingMicros = Math.Clamp(Engine.PacingMicros, 0, 2000);
        Claude.ClaudePath ??= "";
        Claude.DefaultModel ??= "default";
        return this;
    }

    public void Save()
    {
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) { Program.LogCrash("settings save: " + e.Message); }
    }

    // ------------------------------------------------------------------ start with Windows (HKCU Run, no admin)

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "Cardputer Remote";

    public static string? ExePath => Environment.ProcessPath;

    public static bool StartWithWindows
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(RunName) is string v && ExePath != null && v.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (value && ExePath != null) k.SetValue(RunName, $"\"{ExePath}\" --background");
            else k.DeleteValue(RunName, false);
        }
    }
}
