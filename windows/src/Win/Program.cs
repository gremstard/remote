using System.Globalization;
using System.Text;
using CardputerRemote.Claude;

namespace CardputerRemote.Win;

static class Program
{
    private const string MutexName = @"Local\CardputerRemote.SingleInstance";
    private const string ShowEventName = @"Local\CardputerRemote.ShowWindow";
    private static TrayApp? _app;
    private static readonly object CrashLock = new();

    [STAThread]
    static void Main(string[] args)
    {
        // Per-Monitor-V2 before anything touches a window or the screen DC (also set via the csproj).
        try { Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }

        using var mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            // Another copy is running: ask it to show its window and leave.
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); } catch { }
            return;
        }
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogCrash("UI thread: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("unhandled (terminating=" + e.IsTerminating + "): " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { LogCrash("unobserved task: " + e.Exception); e.SetObserved(); };

        ApplicationConfiguration.Initialize();
        if (Native.InputSize != (IntPtr.Size == 8 ? 40 : 28)) LogCrash($"unexpected INPUT size {Native.InputSize}");

        var settings = AppSettings.Load();
        var dataDir = AppSettings.DataDir;
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desktop)) desktop = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var injector = new WinInputInjector { UnicodeTyping = settings.Engine.UnicodeTyping };
        var commands = new WinCommandRunner(injector, desktop);
        var focus = new WinFocusTracker();
        var platform = new PlatformServices
        {
            Capturer = new GdiScreenCapturer(),
            Renderer = new GdiFrameRenderer(),
            Injector = injector,
            Focus = focus,
            Commands = commands,
            ScreenshotDir = desktop,
            HostName = HostName(),
        };

        Engine engine;
        try
        {
            engine = new Engine(platform, q => new ClaudeBridge(q), dataDir);
        }
        catch (Exception e)
        {
            LogCrash("engine init: " + e);
            MessageBox.Show("Cardputer Remote could not start:\n" + e.Message, "Cardputer Remote", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        engine.UpdateSettings(settings.Engine.Clone());
        var cc = settings.Claude.Clone();
        engine.Queue.Post(() => engine.Claude.Settings = cc);
        engine.Start();

        bool firstRun = !settings.LaunchedBefore;
        if (firstRun) { settings.LaunchedBefore = true; settings.Save(); }
        bool background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        _app = new TrayApp(engine, settings, commands, showWindow: firstRun || !background);

        // Second launches signal this event: show the window.
        var reg = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) =>
        {
            _app?.ShowWindow();
        }, null, Timeout.Infinite, executeOnlyOnce: false);

        Application.Run(_app);
        reg.Unregister(null);
        focus.Dispose();
        GC.KeepAlive(mutex);
    }

    public static void Quit()
    {
        if (_app != null) _app.Quit(); else Application.Exit();
    }

    /// Computer name for the Cardputer (ASCII, <= 40 chars).
    private static string HostName()
    {
        var n = Environment.MachineName;
        var folded = new StringBuilder();
        foreach (var ch in n.Normalize(NormalizationForm.FormD))
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            folded.Append(ch >= 32 && ch < 127 ? ch : '-');
        }
        var s = folded.ToString().Trim();
        if (s.Length == 0) s = "Windows PC";
        return s.Length > 40 ? s[..40] : s;
    }

    public static void LogCrash(string text)
    {
        try
        {
            lock (CrashLock)
            {
                var f = Path.Combine(AppSettings.DataDir, "crash.log");
                if (File.Exists(f) && new FileInfo(f).Length > 1_000_000) File.Move(f, f + ".old", overwrite: true);
                File.AppendAllText(f, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
