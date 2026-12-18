using System.Text;

namespace WebRemote.WinApp;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\WebRemote.SingleInstance", out bool first);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WebRemote.Show");
        if (!first) { showEvent.Set(); return; } // bring the running instance to the front

        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog(e.ExceptionObject as Exception, "AppDomain");
        TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog(e.Exception, "UnobservedTask"); e.SetObserved(); };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => { CrashLog(e.Exception, "UI thread"); };

        ApplicationConfiguration.Initialize(); // Per-Monitor-V2 DPI awareness (from the csproj) -> physical pixels
        var form = new MainForm(args.Contains("--minimized"));

        // Second instance signals this event -> show the window.
        var t = new Thread(() =>
        {
            while (showEvent.WaitOne())
            {
                try { form.BeginInvoke(form.ShowWindow); } catch { break; }
            }
        }) { IsBackground = true, Name = "single-instance" };
        t.Start();

        Application.Run(form);
    }

    static void CrashLog(Exception? ex, string where)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Dir);
            File.AppendAllText(Path.Combine(AppSettings.Dir, "crash.log"),
                $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}] {Environment.OSVersion}\r\n{ex}\r\n", Encoding.UTF8);
        }
        catch { }
    }
}
