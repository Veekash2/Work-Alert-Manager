using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace PipelineWatch;

/// <summary>
/// Windows host: the dashboard (ui/index.html) in WebView2, tray icon, always-on-top alarm pop-up,
/// start-with-Windows. All the app's logic lives in the shared <see cref="AppCore"/>.
/// </summary>
class MainForm : Form, IPlatform
{
    static readonly Color BgDark = Color.FromArgb(20, 20, 22);

    readonly AppCore _core;
    readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = BgDark };
    bool _webInit;
    readonly NotifyIcon _tray = new() { Visible = true, Text = "Pipeline Watch" };
    readonly ToolStripMenuItem _trayHero = new("I'm hero today");
    AlarmPopup? _popup;
    bool _exiting;
    string _iconLevel = "";

    public MainForm()
    {
        Text = "Pipeline Watch";
        Size = new Size(1440, 940);
        MinimumSize = new Size(1000, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = BgDark;
        Controls.Add(_web);
        SetTrayIcon("grey");

        _core = new AppCore(this);
        BuildTray();

        // Windows creates the tray-icon entry a moment after the icon first appears; then pin it next to the clock.
        var promote = new System.Windows.Forms.Timer { Interval = 5000 };
        var promoteRuns = 0;
        promote.Tick += (_, _) => { AppIcons.PromoteTrayIcon(); if (++promoteRuns >= 3) promote.Stop(); else promote.Interval = 30000; };
        promote.Start();

        // Launching the exe again signals this event → open the window (instead of an "already running" box).
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        new Thread(() =>
        {
            while (showEvent.WaitOne())
                try { BeginInvoke(new Action(async () => { ShowWindow(); await InitWeb(); })); } catch { }
        }) { IsBackground = true }.Start();

        HandleCreated += (_, _) =>
        {
            ApplyTheme(_core.S.Theme);
            BeginInvoke(new Action(_core.Start));
        };
        Shown += async (_, _) => { await InitWeb(); _core.UiShown(); };
    }

    // ------------------------------------------------------------------ IPlatform
    public string PlatformName => "windows";
    public IAlarmSound Sound { get; } = new WinSound();
    public ICommandRunner? Commands { get; } = new CommandRunner();

    public void Post(string json)
    {
        if (_web.CoreWebView2 == null) return;
        try { _web.CoreWebView2.PostWebMessageAsJson(json); } catch { }
    }

    public void Notify(string title, string body, bool urgent, int ms) =>
        _tray.ShowBalloonTip(ms, title, AppCore.Trunc(body, 255), urgent ? ToolTipIcon.Error : ToolTipIcon.Info);

    public void ShowAlarm(string title, string details)
    {
        ShowWindow();
        TopMost = true; TopMost = false;
        Flash();
        if (_popup == null)
        {
            _popup = new AlarmPopup();
            _popup.Dismissed += _core.Acknowledge;
            _popup.OpenDashboard += () => { ShowWindow(); _core.GoTo("dash"); };
        }
        _popup.ShowAlarm(title, details);
    }

    public void AlarmSilenced(TimeSpan after) => _popup?.Silenced(after);
    public void HideAlarm() => _popup?.HideAlarm();

    public void SetStatus(string level, string tooltip, bool heroToday)
    {
        SetTrayIcon(level);
        _tray.Text = tooltip;
        _trayHero.Checked = heroToday;
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public bool StartupEnabled
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("PipelineWatch") != null; }
    }

    public void SetStartup(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("PipelineWatch", $"\"{Environment.ProcessPath}\" --minimized");
        else if (k.GetValue("PipelineWatch") != null) k.DeleteValue("PipelineWatch");
    }

    public string? PickAudioFile()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Choose your alarm sound",
            Filter = "Audio files (*.mp3;*.wav;*.wma;*.m4a)|*.mp3;*.wav;*.wma;*.m4a|All files (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
        };
        return dlg.ShowDialog(this) == DialogResult.OK ? dlg.FileName : null;
    }

    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public void ApplyTheme(string theme)
    {
        if (!IsHandleCreated) return;
        bool dark = theme == "Dark" || (theme != "Light" && SystemUsesDark());
        int v = dark ? 1 : 0;
        DwmSetWindowAttribute(Handle, 20, ref v, sizeof(int));
        BackColor = dark ? BgDark : Color.FromArgb(243, 243, 245);
    }

    public void Restart(string exe)
    {
        Process.Start(new ProcessStartInfo(exe, "--restarted") { UseShellExecute = false });
        Quit();
    }

    public void Quit() { _exiting = true; Close(); }
    public void Beep() => SystemSounds.Hand.Play();

    public IUiTimer CreateTimer(int intervalMs, Action tick) => new WinTimer(intervalMs, tick);

    public void ShowWindow()
    {
        Show();
        _ = InitWeb();   // started hidden in the tray? load the dashboard now
        if (IsIconic(Handle)) ShowWindowNative(Handle, 9); // SW_RESTORE
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    // ------------------------------------------------------------------ WebView
    async Task InitWeb()
    {
        if (_webInit) return;
        _webInit = true;
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PipelineWatch", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += async (_, e) => await _core.HandleMessage(e.WebMessageAsJson);
            core.NewWindowRequested += (_, e) => { e.Handled = true; OpenUrl(e.Uri); };
            core.NavigationStarting += (_, e) =>
            {
                // Only our own page may load inside the window; real links open in your browser.
                if (e.Uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { e.Cancel = true; OpenUrl(e.Uri); }
            };
            _web.NavigateToString(LoadHtml());
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The dashboard needs the Microsoft Edge WebView2 Runtime (built into Windows 11).\n\n" + ex.Message, "Pipeline Watch");
        }
    }

    static string LoadHtml()
    {
        using var s = typeof(MainForm).Assembly.GetManifestResourceStream("index.html")!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    // ------------------------------------------------------------------ Tray
    void BuildTray()
    {
        var menu = new ContextMenuStrip();
        // Shown at the top only while the alarm is sounding.
        var stopTop = new ToolStripMenuItem("🔕 Dismiss alarm") { Font = new Font(menu.Font, FontStyle.Bold), Visible = false };
        stopTop.Click += (_, _) => _core.Acknowledge();
        var stopSep = new ToolStripSeparator { Visible = false };
        menu.Items.Add(stopTop);
        menu.Items.Add(stopSep);
        menu.Opening += (_, _) => { stopTop.Visible = stopSep.Visible = _core.Alarming; };
        menu.Items.Add("Open dashboard", null, (_, _) => ShowWindow());
        menu.Items.Add("Check now", null, async (_, _) => await _core.PollNow());
        _trayHero.Checked = _core.S.IsHeroToday;
        _trayHero.Click += (_, _) => _core.SetHero(!_core.S.IsHeroToday);
        menu.Items.Add(_trayHero);
        menu.Items.Add("Stop alarm / Acknowledge", null, (_, _) => _core.Acknowledge());
        menu.Items.Add("Log staging sync failure…", null, async (_, _) =>
        {
            ShowWindow();
            await InitWeb();
            try { await _web.ExecuteScriptAsync("go('log'); logStaging();"); } catch { }
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Quit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();
        // Clicking the alarm notification means "I've seen it": stop the siren too.
        _tray.BalloonTipClicked += (_, _) => { ShowWindow(); if (_core.Alarming) _core.Acknowledge(); };
    }

    void SetTrayIcon(string level)
    {
        if (level == _iconLevel) return;
        _iconLevel = level;
        var c = level switch
        {
            "green" => Color.FromArgb(61, 220, 132),
            "red" => Color.FromArgb(217, 54, 54),
            "blue" => Color.FromArgb(106, 168, 255),
            "amber" => Color.FromArgb(255, 192, 77),
            _ => Color.FromArgb(140, 140, 150)
        };
        var icon = MakeIcon(c);
        var old = _tray.Icon;
        _tray.Icon = icon;
        Icon = icon;
        old?.Dispose();
    }

    // Status-coloured pulse icon, used for the tray and the taskbar button.
    static Icon MakeIcon(Color c)
    {
        using var bmp = AppIcons.Draw(32, c);
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    // ------------------------------------------------------------------ Window behaviour
    static bool SystemUsesDark()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is int i && i == 0;
    }

    protected override void SetVisibleCore(bool value)
    {
        // Launched at Windows startup with --minimized: start minimised on the taskbar,
        // or (with "Keep a taskbar button" off) hidden in the tray only.
        if (!IsHandleCreated && Environment.GetCommandLineArgs().Contains("--minimized"))
        {
            if (_core.S.TaskbarButton) WindowState = FormWindowState.Minimized;
            else { CreateHandle(); value = false; }
        }
        base.SetVisibleCore(value);
    }

    // Minimising keeps the taskbar button, or goes to the tray only if you turned the button off.
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized && IsHandleCreated && Visible && _core != null && !_core.S.TaskbarButton) Hide();
    }

    bool _closeHintShown;
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            // Closing the window doesn't stop the watching.
            e.Cancel = true;
            if (_core.S.TaskbarButton) WindowState = FormWindowState.Minimized; else Hide();
            if (!_closeHintShown)
            {
                _closeHintShown = true;
                _tray.ShowBalloonTip(4000, "Still watching", _core.S.TaskbarButton
                    ? "Pipeline Watch keeps running (it's on your taskbar). To quit: right-click the pulse icon by the clock → Exit."
                    : "Pipeline Watch keeps running in the tray. To quit: right-click the pulse icon by the clock → Exit.", ToolTipIcon.Info);
            }
            return;
        }
        Sound.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        base.OnFormClosing(e);
    }

    void Flash()
    {
        var fi = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = Handle, dwFlags = 3 | 12, uCount = 10, dwTimeout = 0 };
        FlashWindowEx(ref fi);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "ShowWindow")] static extern bool ShowWindowNative(IntPtr hWnd, int cmd);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

/// <summary>WinForms timer: ticks on the UI thread.</summary>
class WinTimer : IUiTimer
{
    readonly System.Windows.Forms.Timer _t;
    public WinTimer(int intervalMs, Action tick) { _t = new System.Windows.Forms.Timer { Interval = intervalMs }; _t.Tick += (_, _) => tick(); }
    public int Interval { get => _t.Interval; set => _t.Interval = value; }
    public bool Enabled => _t.Enabled;
    public void Start() => _t.Start();
    public void Stop() => _t.Stop();
}

/// <summary>The Windows alarm sound (built-in siren or your own file via Windows' media player).</summary>
class WinSound : IAlarmSound
{
    public string? CustomPath { get => Alarm.CustomPath; set => Alarm.CustomPath = value; }
    public bool Playing => Alarm.Playing;
    public void Start() => Alarm.Start();
    public void Stop() => Alarm.Stop();
    public bool CanPlay(string path) => Alarm.CanPlay(path);
}
