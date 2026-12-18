using System.Diagnostics;
using System.Drawing;
using WebRemote.Server;

namespace WebRemote.WinApp;

sealed class MainForm : Form
{
    readonly AppSettings _settings;
    readonly GdiScreenSource _screen = new();
    readonly SendInputSink _input;
    RemoteServer? _server;
    bool _exiting, _startMinimized, _balloonShown;
    HotspotStatus? _hs;

    // UI
    readonly Label _status = new() { AutoSize = true, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(3, 3, 3, 6) };
    readonly TextBox _urls = new() { Multiline = true, ReadOnly = true, Width = 430, Height = 64, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 10.5f) };
    readonly Label _code = new() { AutoSize = true, Font = new Font("Consolas", 26f, FontStyle.Bold), ForeColor = Color.FromArgb(30, 90, 200) };
    readonly Label _client = new() { AutoSize = true, Text = "No client connected", Margin = new Padding(3, 8, 3, 3) };
    readonly Label _hsStatus = new() { AutoSize = true, MaximumSize = new Size(520, 0), Text = "Checking…" };
    readonly TextBox _ssid = new() { Width = 170 };
    readonly TextBox _pass = new() { Width = 170 };
    readonly Label _hsError = new() { AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = Color.Firebrick };
    readonly Label _fw = new() { AutoSize = true, MaximumSize = new Size(520, 0) };
    readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Width = 80 };
    readonly CheckBox _startup = new() { AutoSize = true, Text = "Start with Windows" };
    readonly CheckBox _precise = new() { AutoSize = true, Text = "Precise mouse (1:1, ignores Windows acceleration; untick for games)" };
    readonly CheckBox _hsAuto = new() { AutoSize = true, Text = "Start hotspot when Web Remote starts" };
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 530, Height = 110, Font = new Font("Consolas", 8.5f) };
    readonly NotifyIcon _tray = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };

    public MainForm(bool startMinimized)
    {
        _startMinimized = startMinimized;
        _settings = AppSettings.Load();
        if (_settings.AccessCode is not { Length: 6 } || !_settings.AccessCode.All(char.IsDigit)) _settings.AccessCode = AuthManager.NewCode();
        _settings.Save();
        _input = new SendInputSink(() => _screen.GetMonitors(), Log) { PreciseRelative = _settings.PreciseMouse };

        Text = "Web Remote";
        Icon = SystemIcons.Application;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9f);
        StartPosition = FormStartPosition.CenterScreen;
        BuildUi();

        _tray.Icon = Icon; _tray.Text = "Web Remote"; _tray.Visible = true;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Web Remote", null, (_, _) => ShowWindow());
        menu.Items.Add("Copy URL", null, (_, _) => CopyUrl());
        menu.Items.Add("Disconnect client", null, (_, _) => _server?.DisconnectClient());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();

        _timer.Tick += (_, _) => RefreshPeriodic();
        Load += async (_, _) =>
        {
            await StartServerAsync(_settings.Port);
            RefreshPeriodic();
            _timer.Start();
            if (_settings.StartHotspotOnLaunch) await HotspotStart();
            _fw.Text = await Firewall.CheckAsync(_settings.Port);
        };
        Shown += (_, _) => { if (_startMinimized) { _startMinimized = false; Hide(); } };
    }

    // ------------------------------------------------------------------ UI
    void BuildUi()
    {
        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8), Location = new Point(0, 0) };
        Controls.Add(root);
        root.Controls.Add(_status);

        // URLs
        var g = Group("1. On the Mac (or any device), open in a browser:");
        var copy = Btn("Copy", (_, _) => CopyUrl());
        g.Controls.AddRange(new Control[] { _urls, copy });
        root.Controls.Add(g.Parent!);

        // Code
        g = Group("2. Enter this access code:");
        g.Controls.Add(_code);
        g.Controls.Add(Btn("New code", (_, _) => NewCode()));
        g.Controls.Add(_client);
        g.Controls.Add(Btn("Disconnect", (_, _) => _server?.DisconnectClient()));
        root.Controls.Add(g.Parent!);

        // Hotspot
        g = Group("Wi-Fi hotspot (the Mac joins this PC's own Wi-Fi, like an ESP32-CAM)");
        g.Controls.Add(Full(_hsStatus));
        g.Controls.Add(new Label { Text = "Name:", AutoSize = true, Margin = new Padding(3, 6, 0, 0) }); g.Controls.Add(_ssid);
        g.Controls.Add(new Label { Text = "Password:", AutoSize = true, Margin = new Padding(3, 6, 0, 0) }); g.Controls.Add(_pass);
        g.SetFlowBreak(_pass, true);
        g.Controls.Add(Btn("Start hotspot", async (_, _) => await HotspotStart()));
        g.Controls.Add(Btn("Stop hotspot", async (_, _) => await HotspotStop()));
        g.Controls.Add(Btn("Save name/password", async (_, _) => await HotspotSave()));
        var settingsBtn = Btn("Open hotspot settings", (_, _) => OpenUri("ms-settings:network-mobilehotspot"));
        g.Controls.Add(settingsBtn); g.SetFlowBreak(settingsBtn, true);
        _hsAuto.Checked = _settings.StartHotspotOnLaunch;
        _hsAuto.CheckedChanged += (_, _) => { _settings.StartHotspotOnLaunch = _hsAuto.Checked; _settings.Save(); };
        g.Controls.Add(_hsAuto); g.SetFlowBreak(_hsAuto, true);
        g.Controls.Add(Full(new Label { AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = Color.DimGray,
            Text = "Or skip the hotspot: put the Mac on the same Wi-Fi/LAN as this PC and use that address above." }));
        g.Controls.Add(Full(_hsError));
        root.Controls.Add(g.Parent!);

        // Firewall
        g = Group("Firewall");
        g.Controls.Add(Full(new Label { AutoSize = true, MaximumSize = new Size(520, 0),
            Text = "If Windows asks whether to allow Web Remote: tick \"Private networks\" and click Allow (needs an admin password if you are not an admin). Web Remote never elevates by itself." }));
        g.Controls.Add(Full(_fw));
        g.Controls.Add(Btn("Check again", async (_, _) => { _fw.Text = "Checking…"; _fw.Text = await Firewall.CheckAsync(_settings.Port); }));
        g.Controls.Add(Btn("Add rule (admin)…", (_, _) => AddFirewallRule()));
        g.Controls.Add(Btn("Copy admin command", (_, _) => { Clipboard.SetText(Firewall.AdminCommand(_settings.Port)); Log("Copied: " + Firewall.AdminCommand(_settings.Port)); }));
        g.Controls.Add(Btn("Firewall settings", (_, _) => OpenUri("windowsdefender://network")));
        root.Controls.Add(g.Parent!);

        // Settings
        g = Group("Settings");
        g.Controls.Add(new Label { Text = "Port:", AutoSize = true, Margin = new Padding(3, 6, 0, 0) });
        _port.Value = Math.Clamp(_settings.Port, 1024, 65535);
        g.Controls.Add(_port);
        var apply = Btn("Apply", async (_, _) => await ApplyPort());
        g.Controls.Add(apply); g.SetFlowBreak(apply, true);
        try { _startup.Checked = AppSettings.StartWithWindows; } catch { }
        _startup.CheckedChanged += (_, _) => { try { AppSettings.StartWithWindows = _startup.Checked; } catch (Exception ex) { Log("Start with Windows: " + ex.Message); } };
        g.Controls.Add(_startup); g.SetFlowBreak(_startup, true);
        _precise.Checked = _settings.PreciseMouse;
        _precise.CheckedChanged += (_, _) => { _settings.PreciseMouse = _precise.Checked; _input.PreciseRelative = _precise.Checked; _settings.Save(); };
        g.Controls.Add(_precise);
        root.Controls.Add(g.Parent!);

        root.Controls.Add(new Label { Text = "Log", AutoSize = true });
        root.Controls.Add(_log);
    }

    static FlowLayoutPanel Group(string title)
    {
        var box = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 545, MinimumSize = new Size(545, 0), Padding = new Padding(6) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, MaximumSize = new Size(530, 0) };
        box.Controls.Add(flow);
        return flow;
    }
    static Control Full(Control c) { c.Margin = new Padding(3, 3, 3, 6); return c; }
    static Button Btn(string text, EventHandler onClick) { var b = new Button { Text = text, AutoSize = true }; b.Click += onClick; return b; }

    // ------------------------------------------------------------------ server
    async Task StartServerAsync(int port)
    {
        if (_server != null) { var old = _server; _server = null; old.ClientChanged -= OnClientChanged; await old.StopAsync(); }
        var s = new RemoteServer(_screen, _input, new RemoteServerOptions { Port = port, AccessCode = _settings.AccessCode }, Log);
        s.ClientChanged += OnClientChanged;
        try
        {
            await s.StartAsync();
            _server = s;
            SetStatus($"Running on port {port}", Color.ForestGreen);
        }
        catch (Exception ex)
        {
            SetStatus($"Server NOT running: port {port} unavailable", Color.Firebrick);
            Log($"Could not start on port {port}: {ex.GetBaseException().Message}. Pick another port in Settings.");
        }
        _code.Text = _settings.AccessCode;
        RefreshUrls();
    }

    async Task ApplyPort()
    {
        int p = (int)_port.Value;
        _settings.Port = p; _settings.Save();
        await StartServerAsync(p);
        _fw.Text = await Firewall.CheckAsync(p);
    }

    void NewCode()
    {
        _settings.AccessCode = AuthManager.NewCode(); _settings.Save();
        _server?.SetAccessCode(_settings.AccessCode);
        _code.Text = _settings.AccessCode;
        Log("New access code set; the connected client (if any) was signed out.");
    }

    void OnClientChanged() => BeginInvokeSafe(() =>
    {
        var ip = _server?.ClientAddress;
        _client.Text = ip == null ? "No client connected" : $"Connected: {ip}";
        _tray.Text = ip == null ? "Web Remote" : $"Web Remote — {ip} connected";
        if (ip != null && !Visible) _tray.ShowBalloonTip(3000, "Web Remote", $"{ip} is controlling this PC", ToolTipIcon.Info);
    });

    void RefreshUrls()
    {
        int port = _settings.Port;
        var ips = NetUtil.LocalIPv4();
        var lines = ips.Select(x => $"http://{x.Ip}{(port == 80 ? "" : ":" + port)}   ({(NetUtil.IsHotspot(x.Ip) ? "hotspot" : x.Adapter)})").ToList();
        if (lines.Count == 0) lines.Add("(no network — start the hotspot or connect to Wi-Fi)");
        var text = string.Join(Environment.NewLine, lines);
        if (_urls.Text != text) _urls.Text = text;
    }

    void CopyUrl()
    {
        var first = NetUtil.LocalIPv4().FirstOrDefault();
        if (first.Ip == null) return;
        Clipboard.SetText($"http://{first.Ip}:{_settings.Port}");
    }

    // ------------------------------------------------------------------ hotspot
    async void RefreshPeriodic()
    {
        RefreshUrls();
        _hs = await Task.Run(Hotspot.GetStatus);
        if (IsDisposed) return;
        if (!_hs.Available) _hsStatus.Text = "Hotspot unavailable: " + _hs.Message;
        else
        {
            _hsStatus.Text = _hs.On ? $"Hotspot ON — \"{_hs.Ssid}\" — {_hs.Clients} device(s) joined" : "Hotspot is off.";
            if (_hs.Message != null) _hsStatus.Text += " " + _hs.Message;
            if (!_ssid.Focused && string.IsNullOrEmpty(_ssid.Text)) _ssid.Text = _hs.Ssid ?? "";
            if (!_pass.Focused && string.IsNullOrEmpty(_pass.Text)) _pass.Text = _hs.Passphrase ?? "";
        }
    }

    async Task HotspotStart()
    {
        _hsError.Text = ""; _hsStatus.Text = "Starting hotspot…";
        var err = await Task.Run(Hotspot.StartAsync);
        if (err != null) { _hsError.Text = err + "  →  Try \"Open hotspot settings\" and turn it on there."; Log("Hotspot: " + err); }
        else Log("Hotspot started");
        RefreshPeriodic();
        await Task.Delay(3000); RefreshUrls();
    }

    async Task HotspotStop()
    {
        _hsError.Text = "";
        var err = await Task.Run(Hotspot.StopAsync);
        if (err != null) { _hsError.Text = err; Log("Hotspot: " + err); } else Log("Hotspot stopped");
        RefreshPeriodic();
    }

    async Task HotspotSave()
    {
        _hsError.Text = "";
        string ssid = _ssid.Text.Trim(), pass = _pass.Text;
        var err = await Task.Run(() => Hotspot.ConfigureAsync(ssid, pass));
        if (err != null) { _hsError.Text = err; Log("Hotspot config: " + err); }
        else Log("Hotspot name/password saved" + (_hs?.On == true ? " (stop and start the hotspot to apply)" : ""));
    }

    // ------------------------------------------------------------------ misc
    void AddFirewallRule()
    {
        var ok = MessageBox.Show(this,
            $"This adds an inbound firewall rule allowing TCP port {_settings.Port}.\nWindows will ask for administrator approval.\n\nContinue?",
            "Web Remote", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (ok != DialogResult.OK) return;
        if (Firewall.AddRuleElevated(_settings.Port, out var err)) Log("Firewall rule added");
        else Log("Firewall rule not added" + (err != null ? ": " + err : ""));
        _ = Task.Run(async () => { var t = await Firewall.CheckAsync(_settings.Port); BeginInvokeSafe(() => _fw.Text = t); });
    }

    void OpenUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception ex) { Log($"Could not open {uri}: {ex.Message}"); }
    }

    void SetStatus(string text, Color c) { _status.Text = text; _status.ForeColor = c; }

    public void Log(string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {msg}";
        BeginInvokeSafe(() =>
        {
            if (_log.TextLength > 60000) _log.Text = _log.Text[^30000..];
            _log.AppendText(line + Environment.NewLine);
        });
    }

    void BeginInvokeSafe(Action a)
    {
        if (IsDisposed) return;
        try
        {
            if (!IsHandleCreated) { if (!InvokeRequired) a(); return; } // during construction only
            if (InvokeRequired) BeginInvoke(a); else a();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    public void ShowWindow()
    {
        Show(); WindowState = FormWindowState.Normal; Activate(); BringToFront();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; Hide();
            if (!_balloonShown) { _balloonShown = true; _tray.ShowBalloonTip(3000, "Web Remote", "Still running in the tray. Right-click the icon to exit.", ToolTipIcon.Info); }
            return;
        }
        base.OnFormClosing(e);
    }

    void ExitApp()
    {
        _exiting = true;
        _timer.Stop();
        _tray.Visible = false;
        var srv = _server; _server = null;
        try { if (srv != null) Task.Run(() => srv.StopAsync()).Wait(3000); } catch { }
        _input.ReleaseAll();
        Close();
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tray.Dispose(); _timer.Dispose(); _screen.Dispose(); }
        base.Dispose(disposing);
    }
}
