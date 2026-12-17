using System.Diagnostics;
using Photino.NET;

namespace PipelineWatch;

/// <summary>
/// Linux side of the app: the Photino window with the dashboard, desktop notifications (notify-send),
/// sound (paplay / pw-play / mpv / ffplay…), start-on-login (~/.config/autostart) and opening links (xdg-open).
/// There's no tray on Linux: closing the window minimises it; quit from Settings.
/// </summary>
sealed class LinuxHost : IPlatform
{
    readonly LogicThread _logic;
    PhotinoWindow _window = null!;
    AppCore? _core;
    bool _exiting, _closeHintShown;
    readonly string _iconPath;
    FileSystemWatcher? _showWatcher;

    public LinuxHost(LogicThread logic)
    {
        _logic = logic;
        _iconPath = Store.PathIn("icon.png");
        try
        {
            using var s = typeof(LinuxHost).Assembly.GetManifestResourceStream("icon.png")!;
            using var f = File.Create(_iconPath);
            s.CopyTo(f);
        }
        catch { }
    }

    public PhotinoWindow CreateWindow(bool minimized)
    {
        _window = new PhotinoWindow()
            .SetLogVerbosity(0)
            .SetTitle("Pipeline Watch")
            .SetUseOsDefaultSize(false)
            .SetSize(1400, 900)
            .SetMinSize(1000, 660)
            .Center()
            .SetResizable(true)
            .SetIconFile(_iconPath)
            .SetDevToolsEnabled(false)
            .SetContextMenuEnabled(false)
            .RegisterWebMessageReceivedHandler((_, message) => _logic.Post(async () =>
            {
                if (_core != null) await _core.HandleMessage(message);
                if (message.Contains("\"cmd\":\"ready\"")) _core?.UiShown();
            }))
            .RegisterWindowClosingHandler((_, _) =>
            {
                if (_exiting) return false;          // really quitting
                // Closing doesn't stop the watching: minimise instead (Linux has no tray icon to restore from).
                _window.SetMinimized(true);
                if (!_closeHintShown)
                {
                    _closeHintShown = true;
                    Notify("Still watching", "Pipeline Watch keeps running (minimised). To quit: Settings → Quit Pipeline Watch.", false, 6000);
                }
                return true;                         // cancel the close
            })
            .LoadRawString(LoadHtml());

        if (minimized) _window.RegisterWindowCreatedHandler((_, _) => _window.SetMinimized(true));

        // "Start it again" from another terminal or the app menu → bring this window to the front.
        _showWatcher = new FileSystemWatcher(Store.Folder, "show.request") { EnableRaisingEvents = true };
        _showWatcher.Created += (_, _) => { ShowWindow(); try { File.Delete(Store.PathIn("show.request")); } catch { } };
        _showWatcher.Changed += (_, _) => { ShowWindow(); try { File.Delete(Store.PathIn("show.request")); } catch { } };
        return _window;
    }

    public void StartCore()
    {
        _core = new AppCore(this);
        _core.Start();
    }

    public void Shutdown()
    {
        Sound.Stop();
        _showWatcher?.Dispose();
    }

    static string LoadHtml()
    {
        using var s = typeof(LinuxHost).Assembly.GetManifestResourceStream("index.html")!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    void OnUi(Action a)
    {
        try { _window.Invoke(a); } catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    }

    // ------------------------------------------------------------------ IPlatform
    public string PlatformName => "linux";
    public IAlarmSound Sound { get; } = new LinuxSound();
    public ICommandRunner? Commands => null;   // the runner switch controls a runner in WSL on a Windows PC
    public IUiTimer CreateTimer(int intervalMs, Action tick) => new LinuxTimer(_logic, intervalMs, tick);

    public void Post(string json) => OnUi(() => _window.SendWebMessage(json));

    public void Notify(string title, string body, bool urgent, int ms) =>
        Run("notify-send", "-a", "Pipeline Watch", "-i", _iconPath, "-u", urgent ? "critical" : "normal", "-t", ms.ToString(), title, body);

    public void ShowWindow() => OnUi(() => { _window.SetMinimized(false); _window.SetMaximized(false); });

    public void ShowAlarm(string title, string details) =>
        // Window to the front and kept on top while it sounds; the dashboard shows a big "Dismiss alarm" box.
        OnUi(() => { _window.SetMinimized(false); _window.SetTopMost(true); });

    public void AlarmSilenced(TimeSpan after) { }   // the dashboard shows "Sound stopped"
    public void HideAlarm() => OnUi(() => _window.SetTopMost(false));
    public void SetStatus(string level, string tooltip, bool heroToday) => OnUi(() => _window.SetTitle(level == "red" ? "🔴 Pipeline Watch — FAILING" : "Pipeline Watch"));

    static string AutostartFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify), ".config", "autostart", "pipelinewatch.desktop");
    public bool StartupEnabled => File.Exists(AutostartFile);

    public void SetStartup(bool on)
    {
        try
        {
            if (!on) { if (File.Exists(AutostartFile)) File.Delete(AutostartFile); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(AutostartFile)!);
            File.WriteAllText(AutostartFile, string.Join("\n",
                "[Desktop Entry]", "Type=Application", "Name=Pipeline Watch",
                "Comment=Watches GitLab pipelines and staging, alarms when something breaks",
                $"Exec=\"{Environment.ProcessPath}\" --minimized", $"Icon={_iconPath}",
                "Terminal=false", "X-GNOME-Autostart-enabled=true", ""));
        }
        catch (Exception ex) { Console.Error.WriteLine("autostart: " + ex.Message); }
    }

    public string? PickAudioFile()
    {
        string? picked = null;
        OnUi(() =>
        {
            var files = _window.ShowOpenFile("Choose your alarm sound",
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify), false,
                new[] { ("Audio files", new[] { "*.mp3", "*.wav", "*.ogg", "*.oga", "*.flac", "*.m4a" }) });
            picked = files?.FirstOrDefault();
        });
        return picked;
    }

    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        Run("xdg-open", url);
    }

    public void ApplyTheme(string theme) { }   // the page itself follows the theme

    public void Restart(string exe)
    {
        try { Process.Start(new ProcessStartInfo(exe, "--restarted") { UseShellExecute = false }); } catch { }
        Quit();
    }

    public void Quit()
    {
        _exiting = true;
        Sound.Stop();
        OnUi(() => _window.Close());
    }

    public void Beep() => Run("canberra-gtk-play", "-i", "dialog-warning");

    static void Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        catch { /* tool not installed: skip quietly */ }
    }
}
