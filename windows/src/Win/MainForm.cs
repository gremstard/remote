using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace CardputerRemote.Win;

/// Nearest-neighbour picture box for the 240x135 preview.
internal sealed class PixelBox : Control
{
    private Bitmap? _image;
    public PixelBox() { DoubleBuffered = true; SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true); BackColor = Color.Black; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Bitmap? Image { get => _image; set { var old = _image; _image = value; if (!ReferenceEquals(old, value)) old?.Dispose(); Invalidate(); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.Black);
        if (_image == null) return;
        e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(_image, ClientRectangle);
    }
    protected override void Dispose(bool disposing) { if (disposing) { _image?.Dispose(); _image = null; } base.Dispose(disposing); }
}

/// The app window: a WinForms mirror of the Mac ContentView. Content scrolls when taller than the screen.
public sealed class MainForm : Form
{
    private readonly Engine _engine;
    private readonly AppSettings _settings;
    private readonly ConcurrentQueue<string> _pendingLog = new();
    private readonly List<string> _log = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 200 };
    private int _dirty = 1, _snapshotBusy;
    private long _lastRefresh;
    private EngineSnapshot? _snap;
    private bool _suppress;
    private bool _settingsOpen, _logOpen;
    public event Action<EngineSnapshot>? SnapshotApplied;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool QuitRequested { get; set; }

    // scale
    private float _scale = 1;
    private int S(double v) => (int)Math.Round(v * _scale);
    private int W => S(400);       // content width

    // layout roots
    private readonly Panel _scroll = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private TableLayoutPanel _stack = new();

    // dynamic controls (rebuilt by BuildUi)
    private Label _status = null!;
    private Control _connBox = null!; private Panel _connOn = null!, _connOff = null!;
    private Label _connName = null!, _connIp = null!, _stats = null!, _dispName = null!;
    private PixelBox _preview = null!;
    private Label _pairHint = null!, _pairStatus = null!;
    private TextBox _pairCode = null!;
    private Button _pairBtn = null!;
    private FlowLayoutPanel _devices = null!, _ccLive = null!, _ccPinned = null!;
    private Label _ccDot = null!, _ccText = null!, _ccHint = null!;
    private Button _ccSignIn = null!;
    private CheckBox _ccBypass = null!;
    private TextBox _ccPath = null!;
    private Control _settingsPanel = null!; private Panel _logPanel = null!;
    private Button _settingsToggle = null!, _logToggle = null!;
    private TextBox _logBox = null!;
    private string _devSig = "", _liveSig = "", _pinSig = "";
    private readonly System.Windows.Forms.Timer _pathDebounce = new() { Interval = 800 };

    private Font _font = null!, _bold = null!, _small = null!, _mono = null!, _big = null!, _title = null!;

    public MainForm(Engine engine, AppSettings settings)
    {
        _engine = engine;
        _settings = settings;
        AutoScaleMode = AutoScaleMode.None;   // we scale by hand (S()) and rebuild on DPI change
        Text = "Cardputer Remote";
        Icon = Icons.App;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = SystemColors.Window;
        Controls.Add(_scroll);

        engine.Changed += () => Interlocked.Exchange(ref _dirty, 1);
        engine.Log += line => { _pendingLog.Enqueue(line); Interlocked.Exchange(ref _dirty, 1); };
        _timer.Tick += (_, _) => Tick();
        _pathDebounce.Tick += (_, _) => { _pathDebounce.Stop(); CommitClaudePath(); };
        BuildUi();
        _timer.Start();
    }

    // ------------------------------------------------------------------ window behaviour

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!QuitRequested && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
        base.OnFormClosing(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        BuildUi();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (Math.Abs(DeviceDpi / 96f - _scale) > 0.01) BuildUi();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        Interlocked.Exchange(ref _dirty, 1);
    }

    /// Shows the window near the tray (bottom-right of the work area under the cursor).
    public void ShowNearTray()
    {
        if (!Visible)
        {
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            FitHeight(wa);
            Location = new Point(wa.Right - Width - S(12), wa.Bottom - Height - S(12));
        }
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        Interlocked.Exchange(ref _dirty, 1);
    }

    private void FitHeight(Rectangle? workArea = null)
    {
        var wa = workArea ?? Screen.FromControl(this).WorkingArea;
        int pad = S(12);
        int contentH = _stack.PreferredSize.Height + pad * 2;
        int maxH = Math.Max(S(300), wa.Height - S(40));
        int chrome = Height - ClientSize.Height;
        ClientSize = new Size(W + pad * 2 + SystemInformation.VerticalScrollBarWidth, Math.Min(contentH, maxH - chrome));
        // keep it on screen
        if (Visible)
        {
            int top = Math.Min(Top, wa.Bottom - Height);
            Top = Math.Max(wa.Top, top);
        }
    }

    // ------------------------------------------------------------------ UI construction

    private void BuildUi()
    {
        _suppress = true;
        _scale = Math.Max(1f, DeviceDpi / 96f);
        _font?.Dispose(); _bold?.Dispose(); _small?.Dispose(); _mono?.Dispose(); _big?.Dispose(); _title?.Dispose();
        _font = new Font("Segoe UI", 12f * _scale, GraphicsUnit.Pixel);
        _bold = new Font("Segoe UI Semibold", 12f * _scale, GraphicsUnit.Pixel);
        _title = new Font("Segoe UI Semibold", 15f * _scale, GraphicsUnit.Pixel);
        _small = new Font("Segoe UI", 11f * _scale, GraphicsUnit.Pixel);
        _mono = new Font("Consolas", 11f * _scale, GraphicsUnit.Pixel);
        _big = new Font("Consolas", 20f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
        Font = _font;

        _scroll.SuspendLayout();
        var oldStack = _stack;
        _scroll.Controls.Clear();
        oldStack.Dispose();
        string pairText = _pairCode?.Text ?? "";
        _devSig = _liveSig = _pinSig = "";

        _stack = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = new Point(S(12), S(12)), Margin = Padding.Empty, Padding = Padding.Empty,
        };
        _stack.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, W));
        _stack.SizeChanged += (_, _) => FitHeight();

        // Header
        var title = new Label { Text = "Cardputer Remote", Font = _title, AutoSize = true, Margin = new Padding(0) };
        _status = Wrap("Starting...", _small, SystemColors.GrayText);
        Add(Stack(new Control[] { title, _status }, S(10)));

        // Connection
        _connName = new Label { AutoSize = true, Font = _bold, Margin = new Padding(0, S(4), S(6), 0) };
        _connIp = new Label { AutoSize = true, Font = _small, ForeColor = SystemColors.GrayText, Margin = new Padding(0, S(5), 0, 0) };
        var disc = MakeButton("Disconnect", (_, _) => _engine.Disconnect());
        _preview = new PixelBox { Size = new Size(S(360), S(202.5)), Margin = new Padding(0, S(6), 0, S(4)) };
        _stats = Wrap("", _mono, SystemColors.GrayText);
        _dispName = Wrap("", _small, SystemColors.GrayText);
        _connOn = Stack(new Control[] { RowRight(new Control[] { Dot(Color.SeaGreen), _connName, _connIp }, disc), _preview, _stats, _dispName });
        _connOff = Stack(new Control[] { Row(Dot(Color.Gray), new Label { Text = "No Cardputer connected", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, S(2), 0, 0) }) });
        _connBox = Group(null, _connOn, _connOff);
        _connOn.Visible = false;
        Add(_connBox);

        // Pairing
        _pairHint = Wrap("", _small, SystemColors.GrayText);
        _pairCode = new TextBox { Font = _big, Width = S(130), MaxLength = 6, PlaceholderText = "123456", Margin = new Padding(0, 0, S(8), 0) };
        _pairCode.TextChanged += (_, _) =>
        {
            var d = new string(_pairCode.Text.Where(char.IsDigit).Take(6).ToArray());
            if (d != _pairCode.Text) { _pairCode.Text = d; _pairCode.SelectionStart = d.Length; }
            _pairBtn.Enabled = d.Length == 6;
        };
        _pairCode.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SubmitPair(); } };
        _pairBtn = MakeButton("Pair", (_, _) => SubmitPair());
        _pairBtn.Enabled = false;
        _pairBtn.Margin = new Padding(0, S(6), 0, 0);
        _pairStatus = Wrap("", _small, SystemColors.GrayText);
        _pairStatus.Visible = false;
        Add(Group(null, Stack(new Control[]
        {
            new Label { Text = "Pair a Cardputer", Font = _bold, AutoSize = true, Margin = new Padding(0) },
            _pairHint, Row(_pairCode, _pairBtn), _pairStatus,
        })));

        // Devices
        _devices = Flow();
        Add(Group("Devices", _devices));

        // Claude Code
        _ccDot = Dot(Color.Gray);
        _ccText = new Label { AutoSize = true, Margin = new Padding(0, S(2), S(6), 0), MaximumSize = new Size(S(230), 0) };
        _ccSignIn = MakeButton("Sign in...", (_, _) => SignInClaude());
        var refresh = MakeButton("Refresh", (_, _) => _engine.Queue.Post(() => _engine.Claude.RefreshLoginState(force: true)));
        _ccHint = Wrap("Install it from claude.com/code (no admin needed), or set its path below.", _small, SystemColors.GrayText);
        _ccLive = Flow();
        _ccPinned = Flow();
        _ccBypass = new CheckBox { Text = "Allow \"bypass permissions\" mode from the Cardputer", AutoSize = true, Font = _small, Checked = _settings.Claude.AllowBypass, Margin = new Padding(0, S(4), 0, 0) };
        _ccBypass.CheckedChanged += (_, _) => { if (_suppress) return; _settings.Claude.AllowBypass = _ccBypass.Checked; PushClaude(); };
        _ccPath = new TextBox { Width = W - S(24), Font = _small, PlaceholderText = "claude path (blank = auto)", Text = _settings.Claude.ClaudePath, Margin = new Padding(0, S(4), 0, 0) };
        _ccPath.TextChanged += (_, _) => { if (_suppress) return; _pathDebounce.Stop(); _pathDebounce.Start(); };
        _ccPath.Leave += (_, _) => { _pathDebounce.Stop(); CommitClaudePath(); };
        var pinHeader = RowRight(new Control[] { new Label { Text = "Pinned folders", Font = _bold, AutoSize = true, Margin = new Padding(0, S(6), 0, 0) } },
            MakeButton("Add...", (_, _) => AddPinned()));
        var ccTop = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        ccTop.Controls.AddRange(new Control[] { _ccSignIn, refresh });
        Add(Group("Claude Code (Claude mode on the Cardputer)", Stack(new Control[]
        {
            RowRight(new Control[] { _ccDot, _ccText }, ccTop), _ccHint, _ccLive, pinHeader, _ccPinned, _ccBypass, _ccPath,
        })));

        // Settings (collapsible)
        _settingsPanel = BuildSettings();
        _settingsPanel.Visible = _settingsOpen;
        _settingsToggle = Toggle("Settings", () => { _settingsOpen = !_settingsOpen; _settingsPanel.Visible = _settingsOpen; UpdateToggles(); });
        Add(_settingsToggle);
        Add(_settingsPanel);

        // Log (collapsible)
        _logBox = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = false, Font = _mono,
            Width = W, Height = S(120), BackColor = SystemColors.Window,
        };
        _logPanel = new Panel { Width = W, Height = S(124), Margin = Padding.Empty, Visible = _logOpen };
        _logPanel.Controls.Add(_logBox);
        _logToggle = Toggle("Log", () => { _logOpen = !_logOpen; _logPanel.Visible = _logOpen; if (_logOpen) RenderLog(); UpdateToggles(); });
        Add(_logToggle);
        Add(_logPanel);
        UpdateToggles();

        // Footer
        var version = typeof(MainForm).Assembly.GetName().Version;
        var ver = new Label { Text = $"v{version?.Major ?? 1}.{version?.Minor ?? 0}", AutoSize = true, Font = _small, ForeColor = SystemColors.GrayText, Margin = new Padding(0, S(8), 0, 0) };
        Add(RowRight(new Control[] { ver }, MakeButton("Quit", (_, _) => { QuitRequested = true; Program.Quit(); })));

        _scroll.Controls.Add(_stack);
        _pairCode.Text = pairText;
        _scroll.ResumeLayout(true);
        _suppress = false;
        if (_snap != null) Apply(_snap);
        RenderLog();
        FitHeight();
    }

    private Control BuildSettings()
    {
        var e = _settings.Engine;
        var unicode = Check("Unicode typing (for non-US keyboard layouts)", e.UnicodeTyping, v => _settings.Engine.UnicodeTyping = v);
        var shell = Check("Allow shell commands from the console (sh)", e.AllowShell, v => _settings.Engine.AllowShell = v);
        var fps = Number("Max FPS", e.MaxFPS, 5, 30, 1, v => _settings.Engine.MaxFPS = v);
        var q = Number("Max JPEG quality", e.MaxQuality, 30, 95, 5, v => _settings.Engine.MaxQuality = v);
        var pace = Number("Packet pacing (microseconds)", e.PacingMicros, 0, 2000, 50, v => _settings.Engine.PacingMicros = v);
        var aspect = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = S(110), Margin = new Padding(0, 0, 0, 0) };
        aspect.Items.AddRange(new object[] { "Fit", "Fill", "Stretch" });
        aspect.SelectedIndex = Math.Clamp((int)e.DefaultAspect, 0, 2);
        aspect.SelectedIndexChanged += (_, _) => { if (_suppress) return; _settings.Engine.DefaultAspect = (AspectMode)aspect.SelectedIndex; PushEngine(); };
        var login = new CheckBox { Text = "Start with Windows", AutoSize = true, Checked = AppSettings.StartWithWindows, Margin = new Padding(0, S(4), 0, 0) };
        login.CheckedChanged += (_, _) =>
        {
            if (_suppress) return;
            try { AppSettings.StartWithWindows = login.Checked; }
            catch (Exception ex) { AddLog("Start with Windows: " + ex.Message); }
            _suppress = true; login.Checked = AppSettings.StartWithWindows; _suppress = false;
        };
        return Group(null, Stack(new Control[] { unicode, shell, fps, q, pace, RowRight(new Control[] { Lbl("Default aspect") }, aspect), login }));
    }

    // ------------------------------------------------------------------ small control factories

    private void Add(Control c) { c.Margin = new Padding(0, 0, 0, S(8)); _stack.Controls.Add(c); }

    private Label Wrap(string text, Font font, Color color) =>
        new() { Text = text, Font = font, ForeColor = color, AutoSize = true, MaximumSize = new Size(W - S(24), 0), Margin = new Padding(0, S(2), 0, S(2)) };

    private Label Lbl(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, S(4), 0, 0) };

    private Label Dot(Color c) => new() { Text = "\u25CF", ForeColor = c, AutoSize = true, Margin = new Padding(0, S(2), S(4), 0) };

    private Button MakeButton(string text, EventHandler onClick)
    {
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = _small, Margin = new Padding(S(4), 0, 0, 0), Padding = new Padding(S(4), 0, S(4), 0), UseVisualStyleBackColor = true };
        b.Click += onClick;
        return b;
    }

    private Button Toggle(string text, Action onClick)
    {
        var b = new Button { Text = text, AutoSize = false, Width = W, Height = S(28), TextAlign = ContentAlignment.MiddleLeft, FlatStyle = FlatStyle.Flat, Font = _bold, Tag = text };
        b.FlatAppearance.BorderSize = 0;
        b.Click += (_, _) => onClick();
        return b;
    }

    private void UpdateToggles()
    {
        _settingsToggle.Text = (_settingsOpen ? "\u25BE  " : "\u25B8  ") + "Settings";
        _logToggle.Text = (_logOpen ? "\u25BE  " : "\u25B8  ") + "Log";
    }

    private FlowLayoutPanel Flow() => new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };

    private FlowLayoutPanel Stack(Control[] items, int bottom = 0)
    {
        var f = Flow();
        f.Margin = new Padding(0, 0, 0, bottom);
        f.Controls.AddRange(items);
        return f;
    }

    private FlowLayoutPanel Row(params Control[] items)
    {
        var f = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, S(2), 0, S(2)) };
        f.Controls.AddRange(items);
        return f;
    }

    /// A full-width row: `left` items flow from the left, `right` sticks to the right edge.
    private TableLayoutPanel RowRight(Control[] left, Control right, int? width = null)
    {
        var t = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, S(2), 0, S(2)), Width = width ?? (W - S(24)) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var l = Row(left);
        l.Margin = Padding.Empty;
        t.Controls.Add(l, 0, 0);
        right.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        t.Controls.Add(right, 1, 0);
        t.MinimumSize = new Size(width ?? (W - S(24)), 0);
        t.MaximumSize = new Size(width ?? (W - S(24)), 0);
        return t;
    }

    private GroupBox Group(string? title, params Control[] content)
    {
        var g = new GroupBox
        {
            Text = title ?? "", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = title != null ? _bold : _font,
            Padding = new Padding(S(10), S(title != null ? 6 : 4), S(10), S(8)),
            MinimumSize = new Size(W, 0), MaximumSize = new Size(W, 0),
        };
        var inner = Flow();
        inner.Dock = DockStyle.Fill;
        inner.Font = _font;   // children use the normal font even when the group title is bold
        inner.Controls.AddRange(content);
        g.Controls.Add(inner);
        return g;
    }

    private CheckBox Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Text = text, AutoSize = true, Checked = value, Margin = new Padding(0, S(2), 0, S(2)) };
        c.CheckedChanged += (_, _) => { if (_suppress) return; set(c.Checked); PushEngine(); };
        return c;
    }

    private Control Number(string label, int value, int min, int max, int step, Action<int> set)
    {
        var n = new NumericUpDown { Minimum = min, Maximum = max, Increment = step, Value = Math.Clamp(value, min, max), Width = S(80), Margin = Padding.Empty };
        n.ValueChanged += (_, _) => { if (_suppress) return; set((int)n.Value); PushEngine(); };
        return RowRight(new Control[] { Lbl(label) }, n);
    }

    // ------------------------------------------------------------------ actions

    private void PushEngine()
    {
        _settings.Sanitized();
        _settings.Save();
        _engine.UpdateSettings(_settings.Engine.Clone());
    }

    private void PushClaude()
    {
        _settings.Save();
        var c = _settings.Claude.Clone();
        _engine.Queue.Post(() => { _engine.Claude.Settings = c; _engine.Claude.RefreshLoginState(force: true); });
        Interlocked.Exchange(ref _dirty, 1);
    }

    private void CommitClaudePath()
    {
        var p = _ccPath.Text.Trim().Trim('"');
        if (p == _settings.Claude.ClaudePath) return;
        _settings.Claude.ClaudePath = p;
        PushClaude();
    }

    private void SubmitPair()
    {
        var code = _pairCode.Text;
        if (code.Length != 6) return;
        _engine.PairWithCode(code);
        _pairCode.Text = "";
        Interlocked.Exchange(ref _dirty, 1);
    }

    private void AddPinned()
    {
        using var dlg = new FolderBrowserDialog { Description = "Pin a folder for Claude Code", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return;
        if (_settings.Claude.PinnedFolders.Contains(dlg.SelectedPath, StringComparer.OrdinalIgnoreCase)) return;
        _settings.Claude.PinnedFolders.Add(dlg.SelectedPath);
        _pinSig = "";
        PushClaude();
        RebuildPinned();
    }

    private void RemovePinned(string path)
    {
        _settings.Claude.PinnedFolders.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _pinSig = "";
        PushClaude();
        RebuildPinned();
    }

    /// Opens a console running `claude auth login` (a normal per-user sign-in; no admin rights).
    private void SignInClaude()
    {
        var path = _snap?.Claude.Path;
        var exe = string.IsNullOrEmpty(path) ? "claude" : "\"" + path + "\"";
        try
        {
            // cmd /k strips the outer quotes: ""C:\...\claude.exe" auth login"
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"title Sign in to Claude Code & echo Signing in to Claude Code for Cardputer Remote... & {exe} auth login & echo. & echo Done. You can close this window.\"")
            { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) { AddLog("Sign in: " + e.Message); return; }
        var eng = _engine;
        foreach (var delay in new[] { 20, 45, 90 })
            Task.Delay(TimeSpan.FromSeconds(delay)).ContinueWith(_ => eng.Queue.Post(() => eng.Claude.RefreshLoginState(force: true)));
    }

    // ------------------------------------------------------------------ refresh

    private void Tick()
    {
        while (_pendingLog.TryDequeue(out var line)) AddLog(line, render: false);
        bool due = Environment.TickCount64 - _lastRefresh >= 1000;
        if (Interlocked.Exchange(ref _dirty, 0) == 1 || due) RequestSnapshot();
    }

    private void AddLog(string line, bool render = true)
    {
        _log.Add(line);
        if (_log.Count > 200) _log.RemoveRange(0, _log.Count - 200);
        _logDirty = true;
        if (render) RenderLog();
    }

    private bool _logDirty = true;
    private void RenderLog()
    {
        if (!_logOpen || !_logDirty || _logBox == null) return;
        _logDirty = false;
        _logBox.Text = string.Join("\r\n", _log.TakeLast(60));
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.ScrollToCaret();
    }

    private void RequestSnapshot()
    {
        if (Interlocked.Exchange(ref _snapshotBusy, 1) == 1) return;
        _lastRefresh = Environment.TickCount64;
        bool wantPreview = Visible && WindowState != FormWindowState.Minimized;
        Task.Run(() =>
        {
            try
            {
                var snap = _engine.Snapshot();
                Bitmap? img = wantPreview && snap.Preview is RenderedFrame rf ? rf.CopyBitmap() : null;
                if (IsDisposed || !IsHandleCreated) { img?.Dispose(); return; }
                BeginInvoke(() =>
                {
                    try { _snap = snap; Apply(snap, img); }
                    catch (Exception e) { Program.LogCrash("UI apply: " + e); }
                });
            }
            catch (Exception e) { Program.LogCrash("snapshot: " + e.Message); }
            finally { Volatile.Write(ref _snapshotBusy, 0); }
        });
    }

    private void Apply(EngineSnapshot s, Bitmap? img = null)
    {
        RenderLog();
        SnapshotApplied?.Invoke(s);
        _suppress = true;
        try
        {
            // header
            if (s.ListenError != null) { _status.Text = s.ListenError; _status.ForeColor = Color.Firebrick; }
            else
            {
                var ips = s.LocalIPs.Count > 0 ? string.Join(", ", s.LocalIPs) : "no network";
                _status.Text = $"Listening \u00B7 {ips} \u00B7 UDP {Proto.HostPort}";
                _status.ForeColor = SystemColors.GrayText;
            }

            // connection
            bool on = s.ConnectedName != null;
            _connOn.Visible = on; _connOff.Visible = !on;
            if (on)
            {
                _connName.Text = s.ConnectedName;
                _connIp.Text = s.ConnectedIP;
                _stats.Text = s.ClaudeOnly ? "Claude mode (no screen sharing)" : s.Stats;
                _dispName.Text = s.DisplayName.Length > 0 ? "Display: " + s.DisplayName : "";
                _dispName.Visible = s.DisplayName.Length > 0;
                _preview.Visible = !s.ClaudeOnly;
                if (img != null) _preview.Image = img;
            }
            else { _preview.Image = null; img?.Dispose(); }

            // pairing
            _pairHint.Text = s.WaitingCodes.Count == 0
                ? "On the Cardputer start pairing. It shows a 6-digit code: type it here."
                : $"{string.Join(", ", s.WaitingCodes)} {(s.WaitingCodes.Count == 1 ? "is" : "are")} showing a code. Type it here.";
            _pairStatus.Visible = s.PairStatus != null;
            _pairStatus.Text = s.PairStatus ?? "";
            _pairStatus.ForeColor = s.PairStatusOK == true ? Color.SeaGreen : s.PairStatusOK == false ? Color.Firebrick : SystemColors.GrayText;

            // devices
            var sig = string.Join("|", s.Paired.Select(d => $"P{d.Id}{d.Name}{d.IP}{d.Online}")) + "#" + string.Join("|", s.Nearby.Select(d => $"N{d.Id}{d.Name}{d.IP}{d.ShowingCode}"));
            if (sig != _devSig) { _devSig = sig; RebuildDevices(s); }

            // claude
            var cc = s.Claude;
            _ccDot.ForeColor = !cc.Found ? Color.Firebrick : cc.LoggedIn == 1 ? Color.SeaGreen : Color.DarkOrange;
            _ccText.Text = !cc.Found ? "Claude Code CLI not found"
                : cc.LoggedIn == 1 ? $"Claude Code {cc.Version} \u00B7 signed in"
                : cc.LoggedIn == 0 ? $"Claude Code {cc.Version} \u00B7 not signed in"
                : $"Claude Code {cc.Version}".Trim();
            _ccSignIn.Visible = cc.Found && cc.LoggedIn != 1;
            _ccHint.Visible = !cc.Found;
            var lsig = string.Join("|", s.ClaudeLive.Select(r => r.ToString()));
            if (lsig != _liveSig) { _liveSig = lsig; RebuildLive(s.ClaudeLive); }
            RebuildPinned();
        }
        finally { _suppress = false; }
    }

    private void RebuildDevices(EngineSnapshot s)
    {
        _devices.SuspendLayout();
        foreach (Control c in _devices.Controls.Cast<Control>().ToList()) c.Dispose();
        _devices.Controls.Clear();
        if (s.Paired.Count == 0 && s.Nearby.Count == 0)
            _devices.Controls.Add(Wrap("Turn on the Cardputer and join the same Wi-Fi. It shows up here.", _small, SystemColors.GrayText));
        foreach (var d in s.Paired)
        {
            var id = d.Id;
            _devices.Controls.Add(RowRight(new Control[]
            {
                new Label { Text = "\u2714", ForeColor = Color.SeaGreen, AutoSize = true, Margin = new Padding(0, S(4), S(4), 0) },
                new Label { Text = d.Name, AutoSize = true, Margin = new Padding(0, S(4), S(6), 0) },
                new Label { Text = d.Online ? d.IP : "offline", AutoSize = true, Font = _small, ForeColor = SystemColors.GrayText, Margin = new Padding(0, S(5), 0, 0) },
            }, MakeButton("Forget", (_, _) => { _engine.Forget(id); Interlocked.Exchange(ref _dirty, 1); })));
        }
        foreach (var d in s.Nearby)
        {
            var left = new Control[]
            {
                new Label { Text = "\u25C9", ForeColor = Color.RoyalBlue, AutoSize = true, Margin = new Padding(0, S(2), S(4), 0) },
                new Label { Text = d.Name, AutoSize = true, Margin = new Padding(0, S(2), S(6), 0) },
                new Label { Text = d.IP, AutoSize = true, Font = _small, ForeColor = SystemColors.GrayText, Margin = new Padding(0, S(3), 0, 0) },
            };
            var right = new Label { Text = d.ShowingCode ? "showing a code" : "", AutoSize = true, Font = _small, ForeColor = Color.DarkOrange, Margin = new Padding(0, S(3), 0, 0) };
            _devices.Controls.Add(RowRight(left, right));
        }
        _devices.ResumeLayout(true);
    }

    private void RebuildLive(IReadOnlyList<ClaudeLiveRow> rows)
    {
        _ccLive.SuspendLayout();
        foreach (Control c in _ccLive.Controls.Cast<Control>().ToList()) c.Dispose();
        _ccLive.Controls.Clear();
        foreach (var r in rows)
        {
            var id = r.Id;
            var color = r.State == "wait" ? Color.DarkOrange : r.State is "run" or "start" ? Color.RoyalBlue : Color.SeaGreen;
            var title = r.Title.Length > 32 ? r.Title[..31] + "\u2026" : r.Title;
            var where = r.Kind == "chat" ? "chat" : r.Folder;
            if (where.Length > 26) where = "\u2026" + where[^25..];
            _ccLive.Controls.Add(RowRight(new Control[]
            {
                Dot(color),
                new Label { Text = title, AutoSize = true, Margin = new Padding(0, S(4), S(6), 0) },
                new Label { Text = where, AutoSize = true, Font = _small, ForeColor = SystemColors.GrayText, Margin = new Padding(0, S(5), 0, 0) },
            }, MakeButton("End", (_, _) => { _engine.Queue.Post(() => _engine.Claude.EndSession(id)); Interlocked.Exchange(ref _dirty, 1); })));
        }
        _ccLive.ResumeLayout(true);
    }

    private void RebuildPinned()
    {
        var sig = string.Join("|", _settings.Claude.PinnedFolders);
        if (sig == _pinSig && _ccPinned.Controls.Count > 0) return;
        _pinSig = sig;
        _ccPinned.SuspendLayout();
        foreach (Control c in _ccPinned.Controls.Cast<Control>().ToList()) c.Dispose();
        _ccPinned.Controls.Clear();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_settings.Claude.PinnedFolders.Count == 0)
            _ccPinned.Controls.Add(Wrap("None yet. Pinned folders appear first in the Cardputer's folder list.", _small, SystemColors.GrayText));
        foreach (var f in _settings.Claude.PinnedFolders.ToList())
        {
            var shown = f.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? "~" + f[home.Length..] : f;
            if (shown.Length > 48) shown = "\u2026" + shown[^47..];
            var path = f;
            _ccPinned.Controls.Add(RowRight(new Control[]
            {
                new Label { Text = "\U0001F4C1", AutoSize = true, Font = _small, Margin = new Padding(0, S(4), S(4), 0) },
                new Label { Text = shown, AutoSize = true, Font = _small, Margin = new Padding(0, S(4), 0, 0) },
            }, MakeButton("Remove", (_, _) => RemovePinned(path))));
        }
        _ccPinned.ResumeLayout(true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _pathDebounce.Dispose(); }
        base.Dispose(disposing);
    }
}
