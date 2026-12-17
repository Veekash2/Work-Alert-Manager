using System.Text.Json;

namespace PipelineWatch;

/// <summary>What each operating system provides: its window, notifications, sound, start-on-login.</summary>
interface IPlatform
{
    string PlatformName { get; }                           // "windows" | "linux"
    void Post(string json);                                // send a message to the dashboard
    void Notify(string title, string body, bool urgent, int ms);
    void ShowWindow();
    void ShowAlarm(string title, string details);          // pop-up / window to front while the alarm sounds
    void AlarmSilenced(TimeSpan after);
    void HideAlarm();
    void SetStatus(string level, string tooltip, bool heroToday);
    bool StartupEnabled { get; }
    void SetStartup(bool on);
    string? PickAudioFile();
    void OpenUrl(string url);
    void ApplyTheme(string theme);
    void Restart(string exe);                              // start the (new) exe and quit this one
    void Quit();
    void Beep();
    IAlarmSound Sound { get; }
    ICommandRunner? Commands { get; }                      // for the GitLab runner switch; null = not on this system
    IUiTimer CreateTimer(int intervalMs, Action tick);    // ticks on the app's main (UI/logic) thread
}

interface IAlarmSound
{
    string? CustomPath { get; set; }
    bool Playing { get; }
    void Start();
    void Stop();
    bool CanPlay(string path);
}

interface IUiTimer
{
    int Interval { get; set; }
    bool Enabled { get; }
    void Start();
    void Stop();
}

/// <summary>
/// Everything Pipeline Watch does, independent of Windows or Linux: monitoring (via <see cref="Watcher"/>),
/// the dashboard state and commands, alarms, updates. Must be used from a single thread.
/// </summary>
class AppCore
{
    static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    readonly IPlatform _p;
    public readonly Watcher W = new();
    public Settings S => W.S;

    readonly RunnerSwitch? _runner;   // the GitLab runner on this PC
    readonly IUiTimer _pollTimer, _alarmCap, _testStop, _previewStop, _dayTimer, _updTimer, _updFirst, _runnerTimer;
    bool _webReady, _alarming, _silenced, _updChecking, _installing;
    DateTime _alarmStarted;
    string _alarmReason = "";
    string? _alarmKey, _updError;
    ReleaseInfo? _latest;
    DateTime? _updChecked;

    public bool Alarming => _alarming;
    bool UpdateAvailable => _latest != null && _latest.Version > Updater.Current;
    static string[] Args => Environment.GetCommandLineArgs();

    public AppCore(IPlatform platform)
    {
        _p = platform;
        if (_p.Commands != null) { _runner = new RunnerSwitch(_p.Commands); _runner.Changed += RunnerChanged; }
        _runnerTimer = _p.CreateTimer(5000, () => _ = _runner?.Refresh(skipIfReading: true));   // only while it starts/stops
        _pollTimer = _p.CreateTimer(60_000, async () =>
        {
            if (S.RunnerSwitchSeen) _ = _runner?.Refresh(skipIfReading: true);
            await W.Poll();
        });
        _alarmCap = _p.CreateTimer(1000, AlarmCapTick);
        _testStop = _p.CreateTimer(8000, () => { _testStop.Stop(); if (!W.FailingUnacked) StopAlarm(); });
        _previewStop = _p.CreateTimer(6000, () => { _previewStop.Stop(); if (!_alarming) _p.Sound.Stop(); Push(); });
        _dayTimer = _p.CreateTimer(60_000, Push);   // hero mode switches off at midnight
        _updTimer = _p.CreateTimer(6 * 60 * 60 * 1000, async () => await CheckUpdates(manual: false));
        _updFirst = _p.CreateTimer(Args.Contains("--update") ? 3000 : 20_000, async () =>
        {
            _updFirst.Stop();
            var now = Args.Contains("--update");
            await CheckUpdates(manual: now);
            if (now && UpdateAvailable) await InstallUpdate();   // "--update": install a newer release without asking
        });

        W.Changed += Push;
        W.FailureDetected += PipelineFailed;
        W.Recovered += p =>
        {
            StopAlarm();
            // Main is green again: a new break later is a new failure and should alarm.
            foreach (var k in S.DismissedAlarms.Keys.Where(k => k.StartsWith("pipe:")).ToList()) S.DismissedAlarms.Remove(k);
            Store.SaveSettings(S);
            _p.Notify("✅ Pipeline recovered", $"{S.ProjectPath} @ {S.Branch} is green again (#{p.Id}).", false, 6000);
        };
        W.MrsMerged += list =>
        {
            var title = list.Count == 1 ? $"✔ MR merged into {S.Branch}" : $"✔ {list.Count} MRs merged into {S.Branch}";
            var text = string.Join("\n", list.Take(4).Select(m => $"{m.Label} — {m.Accountable}"));
            if (list.Count > 4) text += $"\n…and {list.Count - 4} more";
            _p.Notify(title, text, false, 10000);
        };
        W.StagingFailed += e =>
        {
            _p.Notify(S.IsHeroToday ? "🚨 HERO: Staging sync failed" : "🚨 Staging sync failed", Trunc($"{e.Title}\n{e.Note}", 255), true, 30000);
            if (!S.IsHeroToday) return;          // on hero days the urgent email is your problem → full alarm
            StartAlarm("Staging sync failed", $"{e.Title}\n{e.Note}", $"mail:{e.Title}");
            Post(new { type = "go", page = "log" });
        };
        W.DeployEvent += (kind, d, details) =>
        {
            var bad = kind is "failed" or "checkFailed";
            if (!bad && !S.NotifyDeploys) return;
            var title = kind switch
            {
                "started" => "🚀 Deploying to staging…",
                "succeeded" => "✅ Deployed to staging",
                "failed" => S.IsHeroToday ? "🚨 HERO: Deploy to staging FAILED" : "🚨 Deploy to staging failed",
                _ => S.IsHeroToday ? "🚨 HERO: Staging check failed after deploy" : "⚠ Staging check failed after deploy"
            };
            _p.Notify(title, Trunc(details, 255), bad, bad ? 30000 : 8000);
            if (!bad || !S.IsHeroToday) return;  // hero days: a broken staging deploy is your problem → full alarm
            StartAlarm(kind == "failed" ? "Deploy to staging failed" : "Staging check failed after deploy", details, $"deploy:{d.Id}:{kind}:{details.Split(' ')[0]}");
        };

        _p.Sound.CustomPath = S.AlarmSoundFile != "" ? S.AlarmSoundFile : null;
        Updater.CleanupOld();   // remove the previous version left behind by an update

        if (Store.SettingsFromDefaults) { /* settings file busy right now: don't treat this as a first run */ }
        else if (!S.AutoStartConfigured) { S.AutoStartConfigured = true; Store.SaveSettings(S); _p.SetStartup(true); }
        else if (_p.StartupEnabled) _p.SetStartup(true);   // app moved or renamed? point start-on-login at this copy
    }

    /// <summary>Start timers and the first check. Call once the platform's main loop is running.</summary>
    public void Start()
    {
        _dayTimer.Start();
        ApplyPollInterval();
        _updFirst.Start();
        _updTimer.Start();
        _ = _runner?.Refresh();
        _ = W.Poll();
    }

    void RunnerChanged()
    {
        // PCs without this service never show the switch; once seen, it stays and shows errors too.
        if (!S.RunnerSwitchSeen && (_runner!.State is "on" or "starting" or "finishing" or "off" || _runner.ServiceFailed))
        {
            S.RunnerSwitchSeen = true;
            Store.SaveSettings(S);
        }
        if (_runner!.InProgress) { if (!_runnerTimer.Enabled) _runnerTimer.Start(); } else _runnerTimer.Stop();
        Push();
    }

    /// <summary>The dashboard has loaded (called by the platform once its web view is up).</summary>
    public void UiShown()
    {
        if (Args.Contains("--test-alarm"))   // show what an alarm looks like (stops by itself after 8 s)
        {
            StartAlarm("Test alarm", "This is what an alarm looks like. Click Dismiss alarm (or press Esc) to stop it — it also stops by itself in 8 seconds.", "test:alarm");
            _testStop.Start();
        }
    }

    // ------------------------------------------------------------------ dashboard plumbing
    void Post(object msg)
    {
        if (!_webReady) return;
        try { _p.Post(JsonSerializer.Serialize(msg, Camel)); } catch { }
    }

    public void Toast(string text) => Post(new { type = "toast", text });

    public void Push()
    {
        _p.SetStatus(W.Level, Trunc($"Pipeline Watch – {W.Title}", 63), S.IsHeroToday);
        Post(new { type = "state", data = BuildState() });
    }

    public static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    object BuildState()
    {
        var s = S;
        static object Mr(MergeRequest m) => new { iid = m.Iid, title = m.Title, author = m.Who, merger = m.Merger, url = m.WebUrl };
        bool Finished(Pipeline p) => p.IsFinished || p.Status == "manual";

        var builds = W.Pipelines.Where(p => Watcher.Kind(p) == "build" && Finished(p) && p.Status is not ("skipped" or "canceled")).Take(20).ToList();
        var sched = W.Pipelines.FirstOrDefault(p => Watcher.Kind(p) == "schedule" && Finished(p));
        var schedText = sched == null ? "—" : $"{(sched.Status == "failed" ? "✖" : sched.Status is "success" or "manual" ? "✔" : "•")} {sched.UpdatedAt?.LocalDateTime:HH:mm}";

        return new
        {
            platform = _p.PlatformName,
            dataFolder = Store.Folder,
            settings = new
            {
                host = s.Host, project = s.ProjectPath, branch = s.Branch, poll = s.PollSeconds,
                hero = s.IsHeroToday, alarm = s.AlarmEnabled, notifyMrs = s.NotifyMrs, showScheduled = s.ShowScheduled,
                startup = _p.StartupEnabled, theme = s.Theme, taskbar = s.TaskbarButton,
                alarmSound = s.AlarmSoundFile != "" && File.Exists(s.AlarmSoundFile) ? s.AlarmSoundName : "",
                alarmSeconds = s.AlarmSeconds,
                previewing = _previewStop.Enabled,
                token = !string.IsNullOrWhiteSpace(Config.GitLabToken) ? "hardcoded" : s.HasSavedToken ? "saved" : s.TokenLocked || Store.SettingsFromDefaults ? "unlocking" : "missing"
            },
            state = new { level = W.Level, title = W.Title, sub = W.Sub, alarming = _alarming, silenced = _silenced, alarmReason = _alarmReason, failingUnacked = W.FailingUnacked },
            polling = W.Polling,
            error = W.Error,
            lastChecked = W.LastChecked,
            failedJobs = W.FailedJobNames,
            currentFailedUrl = W.CurrentFailed?.WebUrl,
            staging = BuildStaging(),
            runner = _runner == null || !s.RunnerSwitchSeen ? null : (object)new
            {
                state = _runner.State, label = _runner.Label, error = _runner.StateError, commandError = _runner.CommandError,
                startsWithPc = _runner.StartsWithPc, busy = _runner.Busy, canSwitch = _runner.CanSwitch,
                confirmOff = RunnerSwitch.ConfirmOff, offNote = RunnerSwitch.OffNote
            },
            runners = s.KnownRunners.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Select(k => new
            {
                name = k.Name, shared = k.Type == "instance_type", status = k.Live?.Status ?? "unknown", paused = k.Live?.Paused ?? false,
                active = k.Live?.Activity == "active", contactedAt = k.ContactedAt, lastJobAt = k.LastJobAt
            }),
            runnersError = W.RunnersError,
            update = new
            {
                current = Updater.Current.ToString(3), latest = _latest?.Tag, available = UpdateAvailable,
                url = _latest?.PageUrl, notes = _latest?.Notes, published = _latest?.Published,
                error = _updError, checking = _updChecking, installing = _installing, checkedAt = _updChecked,
                auto = s.AutoCheckUpdates, tokenSaved = s.GitHubTokenProtected != ""
            },
            mail = new
            {
                configured = s.MailConfigured, user = s.MailUser, from = s.MailFromFilter, error = W.MailError, @checked = W.MailChecked,
                today = W.Log.Count(e => e.Kind == "Staging sync" && e.Time.Date == DateTime.Today),
                week = W.Log.Count(e => e.Kind == "Staging sync" && e.Time > DateTime.Now.AddDays(-7)),
                last = W.LastStaging == null ? null : (object)new { time = W.LastStaging.Time, title = W.LastStaging.Title, note = W.LastStaging.Note, url = W.LastStaging.Url, resolved = W.LastStaging.Resolved }
            },
            lastFailed = W.LastFailed == null ? null : (object)new
            {
                id = W.LastFailed.Id, url = W.LastFailed.WebUrl, kind = Watcher.Kind(W.LastFailed),
                time = W.LastFailed.UpdatedAt ?? W.LastFailed.CreatedAt,
                who = W.LastFailedWho, jobs = W.LastFailedJobs,
                mr = W.LastFailedMr == null ? null : Mr(W.LastFailedMr),
                isCurrent = W.CurrentFailed?.Id == W.LastFailed.Id
            },
            pipelines = W.Pipelines.Select(p =>
            {
                var mr = W.MrFor(p.Sha);
                int? minutes = p.CreatedAt != null && p.UpdatedAt != null && Finished(p) ? (int)Math.Round((p.UpdatedAt.Value - p.CreatedAt.Value).TotalMinutes) : null;
                return new
                {
                    id = p.Id, status = p.Status, kind = Watcher.Kind(p), source = p.Source, sha = p.Sha, url = p.WebUrl,
                    created = p.CreatedAt, minutes, visible = W.IsVisible(p), mr = mr == null ? null : Mr(mr)
                };
            }),
            selected = new
            {
                id = W.SelectedId,
                jobs = W.SelectedJobsFor == W.SelectedId
                    ? W.SelectedJobs.Select(j => (object)new { id = j.Id, name = j.Name, stage = j.Stage, status = j.Status, url = j.WebUrl, duration = j.Duration, allowFailure = j.AllowFailure, reason = j.FailureReason }).ToList()
                    : new List<object>()
            },
            mrs = W.Mrs.Select(m =>
            {
                var p = W.PipelineFor(m);
                return new
                {
                    iid = m.Iid, title = m.Title, author = m.Who, merger = m.Merger, url = m.WebUrl, mergedAt = m.MergedAt,
                    isNew = W.NewMrIids.Contains(m.Iid), pipeline = p == null ? null : (object)new { id = p.Id, status = p.Status }
                };
            }),
            log = W.Log.OrderByDescending(e => e.Time).Select(e => new { id = e.Id, time = e.Time, kind = e.Kind, title = e.Title, who = e.Who, note = e.Note, url = e.Url, resolved = e.Resolved, hero = e.HeroAtTime }),
            stats = new
            {
                mergesToday = W.Mrs.Count(m => m.MergedAt?.LocalDateTime.Date == DateTime.Today),
                buildsPassed = builds.Count(p => p.Status is "success" or "manual"),
                buildsTotal = builds.Count,
                failingJobs = W.CurrentFailed != null ? Math.Max(1, W.FailedJobNames.Count) : 0,
                schedText
            }
        };
    }

    object BuildStaging()
    {
        object Dep(Deployment d)
        {
            var mr = W.MrFor(d.Sha);
            return new
            {
                id = d.Id, status = d.Effective, warnings = d.WarningOnly, sha = d.Sha, by = d.User?.Name ?? "",
                started = d.Started, finished = d.Finished, duration = d.Job?.Duration,
                jobUrl = d.Job?.WebUrl, pipelineId = d.Job?.Pipeline?.Id, pipelineUrl = d.Job?.Pipeline?.WebUrl,
                mr = mr == null ? null : (object)new { iid = mr.Iid, title = mr.Title, author = mr.Who, url = mr.WebUrl },
                failedChecks = W.FailedDeployChecks(d).Select(j => j.Name).ToList()
            };
        }
        var last = W.DeploysRun.FirstOrDefault();
        var lastOk = W.DeploysRun.FirstOrDefault(d => d.Effective == "success");
        return new
        {
            env = W.StagingEnvName, error = W.DeployError, notify = S.NotifyDeploys, envSetting = S.StagingEnv,
            last = last == null ? null : Dep(last),
            lastSuccessAt = lastOk?.Finished ?? lastOk?.Started,
            chain = last == null ? new List<object>() : W.DeployChain.Select(j => (object)new
            {
                name = j.Name, status = j.Status, url = j.WebUrl, duration = j.Duration, allowFailure = j.AllowFailure,
                afterDeploy = last.Job != null && j.Id > last.Job.Id, isDeploy = last.Job != null && j.Id == last.Job.Id
            }).ToList(),
            recent = W.DeploysRun.Skip(1).Take(5).Select(Dep).ToList(),
            waiting = W.DeploysWaiting.Select(Dep).ToList()
        };
    }

    /// <summary>A command from the dashboard (JSON: { cmd, ... }).</summary>
    public async Task HandleMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string Str(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            bool On() => r.TryGetProperty("on", out var v) && v.ValueKind == JsonValueKind.True;

            switch (r.GetProperty("cmd").GetString())
            {
                case "ready": _webReady = true; Push(); break;
                case "select": await W.Select(r.GetProperty("id").GetInt64()); break;
                case "open": _p.OpenUrl(Str("url")); break;
                case "ack": Acknowledge(); break;
                case "quit": _p.Quit(); break;
                case "openDataFolder":
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Store.Folder) { UseShellExecute = true }); }
                    catch (Exception ex) { Toast("Couldn't open the folder: " + ex.Message); }
                    break;
                case "runner":
                    if (_runner == null) break;
                    var confirmed = r.TryGetProperty("confirmed", out var cv) && cv.ValueKind == JsonValueKind.True;
                    await _runner.Set(On(), confirmed);
                    break;
                case "hero": SetHero(On()); break;
                case "alarm": S.AlarmEnabled = On(); Store.SaveSettings(S); if (!On()) StopAlarm(); Push(); break;
                case "alarmLength":
                    S.AlarmSeconds = r.TryGetProperty("seconds", out var sv) && sv.TryGetInt32(out var secs) ? Math.Clamp(secs, 0, 1800) : 30;
                    Store.SaveSettings(S); Push();
                    Toast(S.AlarmSeconds == 0 ? "The alarm now sounds until you dismiss it" : $"The alarm now sounds for {(S.AlarmSeconds < 60 ? $"{S.AlarmSeconds} seconds" : $"{S.AlarmSeconds / 60} min")}");
                    break;
                case "chooseSound": ChooseAlarmSound(); break;
                case "defaultSound": SetAlarmSound(null, ""); Toast("Alarm sound: built-in siren"); break;
                case "previewSound":
                    if (_previewStop.Enabled) { _previewStop.Stop(); if (!_alarming) _p.Sound.Stop(); }
                    else if (!_alarming) { _p.Sound.Stop(); _p.Sound.Start(); _previewStop.Start(); }
                    Push();
                    break;
                case "testAlarm":
                    if (_alarming) StopAlarm();
                    else { StartAlarm("Test alarm", "This is what an alarm looks like. Click Dismiss alarm (or press Esc) to stop it — it also stops by itself in 8 seconds."); _testStop.Start(); }
                    break;
                case "notifyMrs": S.NotifyMrs = On(); Store.SaveSettings(S); Push(); break;
                case "showScheduled": S.ShowScheduled = On(); Store.SaveSettings(S); Push(); break;
                case "startup": _p.SetStartup(On()); Push(); break;
                case "notifyDeploys": S.NotifyDeploys = On(); Store.SaveSettings(S); Push(); break;
                case "stagingEnv":
                    S.StagingEnv = Str("value").Trim(); Store.SaveSettings(S);
                    W.ResetDeploys(); Toast("Checking staging deploys…"); await W.Poll();
                    break;
                case "taskbar":
                    S.TaskbarButton = On(); Store.SaveSettings(S); Push();
                    Toast(On() ? "Pipeline Watch keeps a taskbar button while it runs" : "Closing or minimising now hides it in the tray only");
                    break;
                case "theme": S.Theme = Str("value"); Store.SaveSettings(S); _p.ApplyTheme(S.Theme); Push(); break;
                case "checkNow": await PollNow(); break;
                case "saveSettings":
                    W.SaveTarget(Str("host"), Str("project"), Str("branch"), r.TryGetProperty("poll", out var pv) && pv.TryGetDouble(out var pd) ? (int)pd : 60);
                    ApplyPollInterval();
                    await W.Poll();
                    break;
                case "token":
                    S.SavedToken = Str("value");
                    Store.SaveSettings(S);
                    Toast("Token saved — you won't be asked again");
                    await W.Poll();
                    break;
                case "staging": W.LogStaging(Str("note")); Toast("Staging sync failure logged"); break;
                case "mailSave":
                    // Never wipe saved details by accident: a blank address keeps the saved one (or is refused).
                    var newUser = Str("user").Trim();
                    if (newUser == "" && S.MailUser == "") { Toast("Enter your Gmail address first"); break; }
                    if (newUser != "") S.MailUser = newUser;
                    if (r.TryGetProperty("from", out _)) S.MailFromFilter = Str("from").Trim();
                    if (Str("pass").Trim() != "") S.MailPass = Str("pass");
                    else if (S.MailPassProtected == "") { Toast("Paste your App Password first"); break; }
                    Store.SaveSettings(S);
                    Toast("Connecting to Gmail…");
                    await W.CheckMail(force: true);
                    Toast(W.MailError == null ? "Gmail connected — watching for staging-sync emails" : "Gmail: " + W.MailError);
                    break;
                case "updateCheck": await CheckUpdates(manual: true); break;
                case "updateInstall": await InstallUpdate(); break;
                case "updateAuto": S.AutoCheckUpdates = On(); Store.SaveSettings(S); Push(); break;
                case "githubToken":
                    S.GitHubToken = Str("value");
                    Store.SaveSettings(S);
                    Toast(Str("value").Trim() == "" ? "GitHub token removed" : "GitHub token saved");
                    await CheckUpdates(manual: true);
                    break;
                case "mailCheck": await W.CheckMail(force: true); if (W.MailError != null) Toast("Gmail: " + W.MailError); break;
                case "mailRemove":
                    S.MailUser = ""; S.MailPass = ""; W.MailError = null;
                    Store.SaveSettings(S); Push(); Toast("Gmail disconnected");
                    break;
                case "resolve": W.Resolve(Str("id"), On()); break;
                case "note": W.SetNote(Str("id"), Str("value")); break;
                case "who": W.SetWho(Str("id"), Str("value")); break;
                case "deleteLog": W.DeleteLog(Str("id")); break;
                case "clearLog":
                    var removed = W.ClearLog(onlyResolved: Str("which") == "resolved");
                    Toast(removed == 0 ? "Nothing to clear" : $"Cleared {removed} entr{(removed == 1 ? "y" : "ies")} from the Failure log");
                    break;
            }
        }
        catch (Exception ex) { Toast("Something went wrong: " + ex.Message); }
    }

    public void ApplyPollInterval() { _pollTimer.Interval = Math.Max(15, S.PollSeconds) * 1000; _pollTimer.Start(); }

    public async Task PollNow()
    {
        _ = _runner?.Refresh(skipIfReading: true);
        await W.Poll();
    }

    // ------------------------------------------------------------------ alarm sound
    void ChooseAlarmSound()
    {
        var src = _p.PickAudioFile();
        if (src == null) return;
        if (new FileInfo(src).Length > 50 * 1024 * 1024) { Toast("That file is over 50 MB — pick a shorter sound"); return; }

        // Keep our own copy, so moving or deleting the original doesn't break the alarm.
        Directory.CreateDirectory(Store.Folder);
        var dest = Store.PathIn("alarm-sound" + Path.GetExtension(src).ToLowerInvariant());
        var wasAlarming = _alarming;
        _p.Sound.Stop();
        foreach (var old in Directory.GetFiles(Store.Folder, "alarm-sound.*")) try { File.Delete(old); } catch { }
        File.Copy(src, dest, overwrite: true);
        if (!_p.Sound.CanPlay(dest))
        {
            try { File.Delete(dest); } catch { }
            if (wasAlarming) _p.Sound.Start();
            Toast("That file can't be played here — try an MP3 or WAV");
            return;
        }
        SetAlarmSound(dest, Path.GetFileName(src));
        if (wasAlarming) _p.Sound.Start();
        Toast($"Alarm sound set to {Path.GetFileName(src)} — click Preview to hear it");
    }

    void SetAlarmSound(string? path, string name)
    {
        var playing = _p.Sound.Playing;
        _p.Sound.Stop();
        if (path == null && Directory.Exists(Store.Folder))
            foreach (var old in Directory.GetFiles(Store.Folder, "alarm-sound.*")) try { File.Delete(old); } catch { }
        S.AlarmSoundFile = path ?? "";
        S.AlarmSoundName = name;
        Store.SaveSettings(S);
        _p.Sound.CustomPath = path;
        if (playing && _alarming) _p.Sound.Start();
        Push();
    }

    // ------------------------------------------------------------------ updates
    async Task CheckUpdates(bool manual)
    {
        if (_updChecking || (!manual && !S.AutoCheckUpdates)) return;
        _updChecking = true;
        Push();
        try
        {
            var saved = S.GitHubToken;
            var token = await Task.Run(() => Updater.ResolveToken(saved));
            _latest = await Updater.Latest(token);
            _updError = null;
            _updChecked = DateTime.Now;
            if (UpdateAvailable && S.UpdateNotifiedTag != _latest.Tag)
            {
                S.UpdateNotifiedTag = _latest.Tag;
                Store.SaveSettings(S);
                _p.Notify($"⬆ Pipeline Watch {_latest.Tag} is available",
                    $"You have v{Updater.Current.ToString(3)}. Open Settings → Updates to install it in one click.", false, 15000);
            }
            if (manual) Toast(UpdateAvailable ? $"{_latest.Tag} is available — click Install update" : $"You're on the latest version (v{Updater.Current.ToString(3)})");
        }
        catch (Exception ex)
        {
            _updError = ex.Message;
            if (manual) Toast("Update check failed: " + ex.Message);
        }
        finally
        {
            _updChecking = false;
            Push();
        }
    }

    async Task InstallUpdate()
    {
        if (!UpdateAvailable || _installing || _latest == null) return;
        _installing = true;
        Push();
        Toast($"Downloading {_latest.Tag}…");
        try
        {
            var saved = S.GitHubToken;
            var token = await Task.Run(() => Updater.ResolveToken(saved));
            var exe = await Updater.Install(_latest, token);
            _p.Restart(exe);
        }
        catch (Exception ex)
        {
            Toast("Update failed: " + ex.Message);
            _installing = false;
            Push();
        }
    }

    // ------------------------------------------------------------------ alarm
    void PipelineFailed(Pipeline p, string details)
    {
        var title = S.IsHeroToday ? "🚨 HERO: main pipeline FAILED" : "🚨 Main pipeline FAILED";
        _p.Notify(title, Trunc($"{S.ProjectPath} @ {S.Branch} #{p.Id} failed.\n{details}", 255), true, 30000);
        W.FailingUnacked = true;
        // Same failure = same kind of run with the same failing jobs, until main goes green again.
        var key = $"pipe:{Watcher.Kind(p)}:{string.Join(",", W.FailedJobNames.OrderBy(n => n))}";
        StartAlarm($"{S.Branch} pipeline failed", $"#{p.Id} failed.\n{details}", key);
    }

    bool IsDismissed(string key)
    {
        var d = S.DismissedAlarms;
        // forget old dismissals: test alarms after 1 min, emails after 12 h, everything else after 7 days
        static TimeSpan Keep(string k) => k.StartsWith("test:") ? TimeSpan.FromMinutes(1) : k.StartsWith("mail:") ? TimeSpan.FromHours(12) : TimeSpan.FromDays(7);
        foreach (var k in d.Where(kv => DateTimeOffset.Now - kv.Value > Keep(kv.Key)).Select(kv => kv.Key).ToList())
            d.Remove(k);
        return d.ContainsKey(key);
    }

    /// <summary>Sound + window to the front + "Dismiss alarm" pop-up.
    /// A failure you already dismissed (same key) only gets the quiet notification.</summary>
    public void StartAlarm(string title, string details, string? key = null)
    {
        if (key != null && IsDismissed(key)) return;
        _alarmKey = key;
        _alarming = true;
        _silenced = false;
        _alarmReason = title;
        _p.Sound.Stop();   // restart cleanly if a previous alarm was silenced
        if (S.AlarmEnabled) _p.Sound.Start(); else _p.Beep();
        _alarmStarted = DateTime.Now;
        _alarmCap.Start();
        _p.ShowAlarm((S.IsHeroToday ? "HERO · " : "") + title, details.Trim());
        Push();
    }

    // Alarm length: after it, only the sound stops; the pop-up and red bar stay until you dismiss them.
    void AlarmCapTick()
    {
        var limit = S.AlarmSeconds > 0 ? TimeSpan.FromSeconds(S.AlarmSeconds) : TimeSpan.FromMinutes(30); // never scream forever
        if (DateTime.Now - _alarmStarted < limit) return;
        _alarmCap.Stop();
        _p.Sound.Stop();
        _silenced = true;
        _p.AlarmSilenced(limit);
        Push();
    }

    public void StopAlarm()
    {
        _p.Sound.Stop();
        _alarming = false;
        _silenced = false;
        _testStop.Stop();
        _alarmCap.Stop();
        _p.HideAlarm();
        Push();
    }

    public void Acknowledge()
    {
        var key = _alarmKey;
        StopAlarm();
        W.Acknowledge();
        if (key != null)
        {
            S.DismissedAlarms[key] = DateTimeOffset.Now;   // remembered across restarts
            Store.SaveSettings(S);
            _alarmKey = null;
        }
        Toast(key != null ? "Alarm dismissed — this failure won't sound the alarm again" : "Alarm dismissed");
    }

    public void SetHero(bool on)
    {
        S.HeroDate = on ? DateTime.Today.ToString("yyyy-MM-dd") : "";
        Store.SaveSettings(S);
        Toast(on ? "Hero mode on for today — staging emails and staging deploy failures also sound the alarm" : "Hero mode off");
        if (on && W.CurrentFailed != null && W.FailingUnacked) PipelineFailed(W.CurrentFailed, string.Join(", ", W.FailedJobNames));
        Push();
    }

    public void GoTo(string page) => Post(new { type = "go", page });
}
