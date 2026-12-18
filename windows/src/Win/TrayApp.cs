namespace CardputerRemote.Win;

/// Owns the tray icon and the main window for the lifetime of the app.
public sealed class TrayApp : ApplicationContext
{
    private readonly Engine _engine;
    private readonly NotifyIcon _icon;
    private readonly MainForm _form;
    private bool _connected;
    private bool _quitting;

    public TrayApp(Engine engine, AppSettings settings, WinCommandRunner commands, bool showWindow)
    {
        _engine = engine;
        _form = new MainForm(engine, settings);
        _ = _form.Handle;   // create the handle now so BeginInvoke works before the first Show

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Cardputer Remote", null, (_, _) => _form.ShowNearTray());
        menu.Items.Add("Disconnect", null, (_, _) => _engine.Disconnect());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());

        _icon = new NotifyIcon { Icon = Icons.Idle, Text = "Cardputer Remote", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (_form.Visible && _form.WindowState != FormWindowState.Minimized && Form.ActiveForm == _form) _form.Hide();
            else _form.ShowNearTray();
        };
        _icon.BalloonTipClicked += (_, _) => _form.ShowNearTray();

        _form.SnapshotApplied += s =>
        {
            bool on = s.ConnectedName != null;
            var tip = on ? $"Cardputer Remote - {s.ConnectedName}" : "Cardputer Remote";
            if (tip.Length > 63) tip = tip[..63];
            if (_icon.Text != tip) _icon.Text = tip;
            if (on != _connected) { _connected = on; _icon.Icon = on ? Icons.Connected : Icons.Idle; }
        };

        commands.Notify = (title, text) =>
        {
            try { _form.BeginInvoke(() => _icon.ShowBalloonTip(6000, title, text.Length > 250 ? text[..250] : text, ToolTipIcon.Info)); } catch { }
        };

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;

        if (showWindow) _form.ShowNearTray();
    }

    private void OnDisplaysChanged(object? sender, EventArgs e)
    {
        try { _engine.DisplaysChanged(); } catch (Exception ex) { Program.LogCrash("DisplaysChanged: " + ex.Message); }
    }

    /// Thread-safe: may be called from any thread.
    public void ShowWindow() { try { _form.BeginInvoke(() => _form.ShowNearTray()); } catch { } }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _icon.Visible = false;
        _form.QuitRequested = true;
        _form.Hide();
        // Engine.Stop() tells the Cardputer, stops capture and ends every Claude process (blocking).
        try { Task.Run(() => _engine.Stop()).Wait(TimeSpan.FromSeconds(6)); } catch (Exception e) { Program.LogCrash("engine stop: " + e.Message); }
        try { _engine.Platform.Injector.ReleaseAll(); } catch { }
        _icon.Dispose();
        _form.Close();   // not disposed here: Quit may run inside one of the form's own click handlers
        ExitThread();
    }
}
