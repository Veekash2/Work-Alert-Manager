namespace PipelineWatch;

/// <summary>All the monitoring logic: polls GitLab, decides red/green, keeps the log. No UI in here.</summary>
class Watcher
{
    public readonly Settings S = Store.LoadSettings();
    public readonly List<LogEntry> Log = Store.LoadLog();
    public List<Pipeline> Pipelines = new();
    public List<MergeRequest> Mrs = new();
    public readonly HashSet<long> NewMrIids = new();

    public Pipeline? CurrentFailed;
    public List<string> FailedJobNames = new();
    long _failedJobsFor;
    public bool FailingUnacked;

    public string Level = "grey";               // green | red | amber | blue | grey
    public string Title = "Not checked yet";
    public string Sub = "";
    public string? Error;
    public DateTime? LastChecked;

    public Pipeline? LastFailed;                 // most recent failed pipeline on the branch (any age)
    public string LastFailedWho = "";
    public MergeRequest? LastFailedMr;
    public List<string> LastFailedJobs = new();
    long _lastFailedInfoFor;

    // Staging deploys
    public string? StagingEnvName;
    public string? DeployError;
    public List<Deployment> DeploysRun = new();      // recent deploys that actually ran, newest first
    public List<Deployment> DeploysWaiting = new();  // builds waiting for the manual deploy button since the last run
    public List<Job> DeployChain = new();            // staging jobs of the last deploy's pipeline (plan → deploy → checks)
    long _chainFor; bool _chainDone;
    DateTime _nextDeploy = DateTime.MinValue;
    bool _deployBaselineDone;
    public event Action<string, Deployment, string>? DeployEvent; // kind (started|succeeded|failed|checkFailed), deploy, details

    public long SelectedId;
    public DateTime UserPickedAt = DateTime.MinValue;
    public List<Job> SelectedJobs = new();
    public long SelectedJobsFor;

    bool _polling;
    public bool Polling => _polling;

    public event Action<Pipeline, string>? FailureDetected;   // pipeline, details text
    public event Action<Pipeline>? Recovered;
    public event Action<List<MergeRequest>>? MrsMerged;
    public event Action<LogEntry>? StagingFailed;

    public string? MailError;
    public DateTime? MailChecked;
    DateTime _nextMail = DateTime.MinValue;
    bool _mailBusy;
    public event Action? Changed;

    public Watcher()
    {
        if (Log.Any(e => string.IsNullOrEmpty(e.Id))) { foreach (var e in Log.Where(e => string.IsNullOrEmpty(e.Id))) e.Id = Guid.NewGuid().ToString("N"); Store.SaveLog(Log); }
    }

    // ---------------------------------------------------------------- helpers
    public static string Kind(Pipeline p) => p.Source == "schedule" ? "schedule" : "build";

    public static string Friendly(string status) => status switch
    {
        "success" => "Passed",
        "manual" => "Passed*",
        "failed" => "Failed",
        "running" => "Running",
        "pending" or "created" or "preparing" or "waiting_for_resource" => "Queued",
        "canceled" => "Canceled",
        "skipped" => "Skipped",
        _ => status
    };

    static bool Done(Pipeline p) => (p.IsFinished || p.Status == "manual") && p.Status != "skipped";

    public MergeRequest? MrFor(string sha) => Mrs.FirstOrDefault(m => m.HasSha(sha));

    public Pipeline? PipelineFor(MergeRequest m) =>
        Pipelines.FirstOrDefault(p => m.HasSha(p.Sha) && p.Source != "schedule") ?? Pipelines.FirstOrDefault(p => m.HasSha(p.Sha));

    public bool IsVisible(Pipeline p) => Kind(p) == "build" || S.ShowScheduled || p.Status == "failed";

    void Raise() => Changed?.Invoke();

    // ---------------------------------------------------------------- polling
    public async Task Poll()
    {
        // If start-up got an incomplete copy (Windows still busy after a restart), pick up the complete saved copy now.
        if (!Store.TryRecover(S) && Store.SettingsFromDefaults)
        {
            Level = "grey"; Title = "Reading your saved settings…"; Sub = "The settings file is busy — retrying every minute, no need to enter anything again."; Raise(); return;
        }
        _ = CheckMail();   // runs alongside; throttled to every 2 minutes
        _ = LoadRunners(); // likewise
        if (_polling) return;
        if (string.IsNullOrWhiteSpace(S.ProjectPath)) { Level = "grey"; Title = "Set your GitLab project in Settings"; Sub = ""; Raise(); return; }
        if (S.TokenLocked) { Level = "grey"; Title = "Unlocking your saved GitLab token…"; Sub = "Windows isn't ready yet — retrying every minute, no need to enter it again."; Raise(); return; }
        if (string.IsNullOrWhiteSpace(S.EffectiveToken)) { Level = "grey"; Title = "Add your GitLab token to start"; Sub = "Settings → Change token"; Raise(); return; }

        _polling = true;
        Raise();
        try
        {
            Pipelines = await GitLab.Pipelines(S);
            await CheckMergedMrs();
            await LoadLastFailure();
            await LoadDeploys();
            await Evaluate();
            SelectDefault();
            await LoadSelectedJobs();
            Error = null;
            LastChecked = DateTime.Now;
        }
        catch (Exception ex)
        {
            Error = ex is GitLabException ? ex.Message : $"Can't reach GitLab: {ex.Message}";
            if (CurrentFailed == null) { Level = "grey"; Title = "Can't check GitLab right now"; Sub = Error; }
        }
        finally
        {
            _polling = false;
            Raise();
        }
    }

    public async Task Select(long id)
    {
        SelectedId = id;
        UserPickedAt = DateTime.Now;
        Raise();
        await LoadSelectedJobs();
        Raise();
    }

    async Task LoadSelectedJobs()
    {
        var p = Pipelines.FirstOrDefault(x => x.Id == SelectedId);
        if (p == null) { SelectedJobs = new(); SelectedJobsFor = 0; return; }
        try
        {
            var jobs = await GitLab.Jobs(S, p.Id);
            if (p.Id == SelectedId) { SelectedJobs = jobs; SelectedJobsFor = p.Id; }
        }
        catch { /* keep what we had */ }
    }

    // Keeps your own pick for 10 minutes; otherwise follows the failing pipeline, or the newest merge build.
    void SelectDefault()
    {
        var keep = DateTime.Now - UserPickedAt < TimeSpan.FromMinutes(10) && Pipelines.Any(p => p.Id == SelectedId);
        if (!keep)
            SelectedId = CurrentFailed?.Id
                         ?? Pipelines.FirstOrDefault(p => Kind(p) == "build")?.Id
                         ?? Pipelines.FirstOrDefault()?.Id ?? 0;
    }

    // Two kinds of pipelines run on the branch: merge/push builds (the real build + tests) and scheduled runs
    // (merge-back-train). Each kind is judged by its own latest result, so a green scheduled run can't hide a
    // red merge build. "manual" = everything ran, a manual deploy is waiting → counts as passed.
    async Task Evaluate()
    {
        var latestPerKind = Pipelines.Where(Done).GroupBy(Kind).Select(g => g.First()).ToList();
        var latest = latestPerKind.Where(p => p.Status == "failed").OrderByDescending(p => p.Id).FirstOrDefault()
                     ?? latestPerKind.FirstOrDefault(p => Kind(p) == "build")
                     ?? latestPerKind.FirstOrDefault();
        var running = Pipelines.FirstOrDefault(p => !Done(p) && !p.IsFinished);

        var lastBuild = latestPerKind.FirstOrDefault(p => Kind(p) == "build");
        var lastSched = latestPerKind.FirstOrDefault(p => Kind(p) == "schedule");
        var parts = new List<string>();
        if (lastBuild != null)
        {
            var mr = MrFor(lastBuild.Sha);
            parts.Add($"Last merge build {Friendly(lastBuild.Status).ToLower()} at {lastBuild.UpdatedAt?.LocalDateTime:HH:mm}" + (mr != null ? $" — !{mr.Iid} by {mr.Accountable}" : ""));
        }
        if (lastSched != null) parts.Add($"Scheduled runs {Friendly(lastSched.Status).ToLower()} at {lastSched.UpdatedAt?.LocalDateTime:HH:mm}");
        if (running != null) parts.Add($"#{running.Id} {Friendly(running.Status).ToLower()}…");
        Sub = string.Join("  ·  ", parts);

        if (latest == null) { Level = "blue"; Title = $"No finished pipelines on {S.Branch} yet"; return; }

        if (latest.Status == "failed")
        {
            CurrentFailed = latest;
            if (_failedJobsFor != latest.Id)
            {
                var fj = await GitLab.FailedJobs(S, latest.Id);
                FailedJobNames = fj.Where(j => !j.AllowFailure).Select(j => j.Name).Distinct().ToList();
                _failedJobsFor = latest.Id;
            }
            var what = Kind(latest) == "schedule" ? "scheduled run" : "merge build";
            Level = "red";
            Title = $"{S.Branch} {what} is failing";

            if (latest.Id != S.LastAlertedFailedId)
            {
                S.LastAlertedFailedId = latest.Id;
                Store.SaveSettings(S);
                var culprit = MrFor(latest.Sha);
                var who = culprit?.Accountable ?? "";
                if (who == "") { var trig = await GitLab.PipelineUser(S, latest.Id); who = trig != "" ? $"{trig} (triggered)" : ""; }
                var jobText = (FailedJobNames.Count > 0 ? "Failed jobs: " + string.Join(", ", FailedJobNames) : "")
                              + (who != "" ? $"\n👤 {who}" : "")
                              + (culprit != null ? $"\n{culprit.Label}" : "");
                if (!Log.Any(e => e.PipelineId == latest.Id))
                {
                    Log.Insert(0, new LogEntry
                    {
                        Kind = "Pipeline",
                        Title = $"{what} #{latest.Id} failed" + (culprit != null ? $" — {culprit.Label}" : ""),
                        Url = latest.WebUrl,
                        Note = FailedJobNames.Count > 0 ? "Failed jobs: " + string.Join(", ", FailedJobNames) : "",
                        Who = who,
                        PipelineId = latest.Id,
                        HeroAtTime = S.IsHeroToday,
                        Time = latest.UpdatedAt?.LocalDateTime ?? DateTime.Now
                    });
                    Store.SaveLog(Log);
                }
                FailingUnacked = true;
                FailureDetected?.Invoke(latest, jobText);
            }
        }
        else
        {
            var wasFailing = CurrentFailed != null;
            CurrentFailed = null;
            FailedJobNames = new();
            FailingUnacked = false;
            if (latest.Status is "success" or "manual") { Level = "green"; Title = $"{S.Branch} is healthy — nothing failing"; }
            else { Level = "amber"; Title = $"Last pipeline #{latest.Id} was {latest.Status}"; }

            if (wasFailing && latest.Status is "success" or "manual")
            {
                foreach (var e in Log.Where(e => e.Kind == "Pipeline" && !e.Resolved)) { e.Resolved = true; e.ResolvedAt = DateTime.Now; }
                Store.SaveLog(Log);
                Recovered?.Invoke(latest);
            }
        }
        S.LastSeenFinishedId = latest.Id;
    }

    // ---------------------------------------------------------------- staging-sync emails
    public async Task CheckMail(bool force = false)
    {
        if (!S.MailConfigured || _mailBusy) return;
        if (S.MailLocked) { MailError = "Unlocking your saved App Password… (retrying)"; Raise(); return; }
        if (!force && DateTime.Now < _nextMail) return;
        _mailBusy = true;
        _nextMail = DateTime.Now.AddMinutes(2);
        try
        {
            var user = S.MailUser; var pass = S.MailPass;
            var from = S.MailFromFilter;
            var mails = await Task.Run(() => MailWatch.Fetch(user, pass, DateTime.Today.AddDays(-7), from));
            var firstRun = S.MailBaseline == null;   // first connect: import the last week quietly, no alarm
            var fresh = new List<LogEntry>();
            foreach (var m in mails.OrderBy(m => m.Date))
            {
                if (Log.Any(e => e.MessageId == m.MessageId)) continue;
                var details = new List<string>();
                if (m.Account != "") details.Add($"Account: {m.Account}");
                if (m.BehindBy != "") details.Add($"Behind by: {m.BehindBy}");
                if (m.NotCompleted != "") details.Add($"Did not complete: {m.NotCompleted}");
                if (m.AccountId != "") details.Add($"Account id: {m.AccountId}");
                var e = new LogEntry
                {
                    Kind = "Staging sync",
                    Title = $"Staging: {m.Summary}" + (m.Account != "" ? $" — {m.Account}" : ""),
                    Note = string.Join("\n", details),
                    Time = m.Date.LocalDateTime,
                    MessageId = m.MessageId,
                    FromEmail = true,
                    Url = "https://mail.google.com/mail/u/0/#search/" + Uri.EscapeDataString("rfc822msgid:" + m.MessageId),
                    HeroAtTime = !firstRun && S.IsHeroToday
                };
                Log.Insert(0, e);
                if (!firstRun && m.Date >= S.MailBaseline!.Value.AddHours(-1)) fresh.Add(e);
            }
            if (firstRun) { S.MailBaseline = DateTimeOffset.Now; Store.SaveSettings(S); }
            Store.SaveLog(Log);
            MailError = null;
            MailChecked = DateTime.Now;
            foreach (var e in fresh) StagingFailed?.Invoke(e);
        }
        catch (Exception ex) { MailError = ex.Message; }
        finally { _mailBusy = false; Raise(); }
    }

    public LogEntry? LastStaging => Log.Where(e => e.Kind == "Staging sync").OrderByDescending(e => e.Time).FirstOrDefault();

    // ---------------------------------------------------------------- staging deploys
    static bool JobActive(Job j) => j.Status is "running" or "pending" or "preparing" or "waiting_for_resource";

    // ---------------------------------------------------------------- runners
    public string? RunnersError;
    DateTime _nextRunners = DateTime.MinValue;
    bool _runnersBusy;

    /// <summary>Updates the runner list from the newest jobs. A runner that takes no jobs any more (offline) drops out
    /// of those, so its status is then read through the last job it ran.</summary>
    async Task LoadRunners()
    {
        if (_runnersBusy || DateTime.Now < _nextRunners || string.IsNullOrWhiteSpace(S.ProjectPath) || string.IsNullOrWhiteSpace(S.EffectiveToken)) return;
        _runnersBusy = true;
        _nextRunners = DateTime.Now.AddMinutes(2);
        var known = S.KnownRunners;
        try
        {
            var save = false;
            var seen = new HashSet<long>();
            var pages = known.Count == 0 ? 10 : 1;   // the first time, look further back
            for (var page = 1; page <= pages; page++)
            {
                var jobs = await GitLab.RecentJobs(S, page);
                foreach (var j in jobs.Where(j => j.Runner != null).OrderByDescending(j => j.Id))
                {
                    if (!seen.Add(j.Runner!.Id)) continue;
                    var k = known.FirstOrDefault(x => x.Id == j.Runner.Id);
                    if (k == null) { known.Add(k = new KnownRunner { Id = j.Runner.Id }); save = true; }
                    save |= j.StartedAt - k.LastJobAt > TimeSpan.FromHours(1);   // no need to save every single job
                    Update(k, j);
                    k.LastJobId = j.Id;
                    k.LastJobAt = j.StartedAt ?? k.LastJobAt;
                }
                if (jobs.Count < 100) break;
            }
            foreach (var k in known.Where(k => !seen.Contains(k.Id)).ToList())
                try { Update(k, await GitLab.JobRunner(S, k.LastJobId)); }
                catch (GitLabException) { k.Live = null; }   // job deleted: status unknown until it runs another
            save |= known.RemoveAll(k => k.LastJobAt < DateTimeOffset.Now.AddDays(-30)) > 0;
            if (save) Store.SaveSettings(S);
            RunnersError = null;
        }
        catch (Exception ex) { RunnersError = ex.Message; }
        finally { _runnersBusy = false; }
        Raise();

        static void Update(KnownRunner k, RunnerJob j)
        {
            k.Live = j.Runner;   // null when the runner was removed from GitLab
            k.ContactedAt = j.Manager?.ContactedAt ?? k.ContactedAt;
            if (j.Runner == null) return;
            k.Name = string.IsNullOrWhiteSpace(j.Runner.Description) ? $"#{k.Id}" : j.Runner.Description.Trim();
            k.Type = j.Runner.Type ?? "";
        }
    }

    public void ResetDeploys() { StagingEnvName = null; DeploysRun = new(); DeploysWaiting = new(); DeployChain = new(); _chainFor = 0; _nextDeploy = DateTime.MinValue; }

    async Task LoadDeploys()
    {
        if (DateTime.Now < _nextDeploy) return;
        _nextDeploy = DateTime.Now.AddMinutes(DeploysRun.FirstOrDefault()?.Status == "running" ? 0.5 : 2);
        try
        {
            StagingEnvName ??= S.StagingEnv.Trim() != "" ? S.StagingEnv.Trim() : await GitLab.FindEnvironment(S, "staging");
            if (StagingEnvName == null) { DeployError = "No 'staging' environment found in GitLab. Set its name in Settings → Staging deploys."; return; }

            // Newest deployments are mostly "blocked" (waiting for someone to press deploy); the real runs can be older.
            var page = await GitLab.Deployments(S, StagingEnvName, null, 40);
            var ran = page.Where(d => d.Ran).ToList();
            if (ran.Count < 6)
            {
                ran.AddRange(await GitLab.Deployments(S, StagingEnvName, "success", 5));
                ran.AddRange(await GitLab.Deployments(S, StagingEnvName, "failed", 5));
            }
            DeploysRun = ran.DistinctBy(d => d.Id).OrderByDescending(d => d.Id).Take(8).ToList();
            var last = DeploysRun.FirstOrDefault();
            DeploysWaiting = page.Where(d => d.Status == "blocked" && (last == null || d.Id > last.Id)).ToList();

            // The staging job chain of the last real deploy (plan-staging → … → smoke-journey-staging).
            if (last?.Job?.Pipeline != null && (last.Id != _chainFor || !_chainDone))
            {
                var jobs = await GitLab.Jobs(S, last.Job.Pipeline.Id);
                DeployChain = jobs.Where(j => j.Name.Contains("staging", StringComparison.OrdinalIgnoreCase)).OrderBy(j => j.Id).ToList();
                _chainFor = last.Id;
                _chainDone = last.Effective != "running" && !DeployChain.Any(JobActive);
            }
            DeployError = null;
            if (last != null) Announce(last);
        }
        catch (Exception ex) { DeployError = ex.Message; }
    }

    /// <summary>Post-deploy checks that failed (jobs after the deploy job in the same pipeline).</summary>
    public List<Job> FailedDeployChecks(Deployment d) =>
        DeployChain.Where(j => _chainFor == d.Id && d.Job != null && j.Id > d.Job.Id && j.Status == "failed" && !j.AllowFailure).ToList();

    void Announce(Deployment d)
    {
        var events = new List<(string key, string kind, string details)>();
        var mr = MrFor(d.Sha);
        var what = mr != null ? $"{mr.Label} — {mr.Who}" : $"commit {d.Sha[..Math.Min(8, d.Sha.Length)]}";
        var by = d.User?.Name ?? "someone";
        switch (d.Effective)
        {
            case "running": events.Add(($"{d.Id}:started", "started", $"Started by {by}\n{what}")); break;
            case "success": events.Add(($"{d.Id}:succeeded", "succeeded", $"Deployed by {by}" + (d.WarningOnly ? " (the deploy job reported warnings — allowed)" : "") + $"\n{what}")); break;
            case "failed": events.Add(($"{d.Id}:failed", "failed", $"Deploy started by {by} failed\n{what}")); break;
        }
        foreach (var j in FailedDeployChecks(d))
            events.Add(($"{d.Id}:check:{j.Name}", "checkFailed", $"{j.Name} failed after the deploy by {by}\n{what}"));

        var baseline = !_deployBaselineDone && S.DeployAlerted.Count == 0;   // very first run: remember, don't announce
        _deployBaselineDone = true;
        var changed = false;
        foreach (var (key, kind, details) in events)
        {
            if (S.DeployAlerted.Contains(key)) continue;
            S.DeployAlerted.Add(key);
            changed = true;
            if (baseline) continue;

            if (kind is "failed" or "checkFailed")
            {
                Log.Insert(0, new LogEntry
                {
                    Kind = "Staging deploy",
                    Title = kind == "failed" ? $"Deploy to staging failed — {what}" : $"Staging deployed, but {details.Split(' ')[0]} failed — {what}",
                    Who = $"{by} (deployed)" + (mr != null && mr.Who != by ? $" · change by {mr.Who}" : ""),
                    Url = kind == "failed" ? d.Job?.WebUrl ?? "" : DeployChain.FirstOrDefault(j => details.StartsWith(j.Name))?.WebUrl ?? d.Job?.WebUrl ?? "",
                    Time = (d.Finished ?? d.Started ?? DateTimeOffset.Now).LocalDateTime,
                    HeroAtTime = S.IsHeroToday
                });
                Store.SaveLog(Log);
            }
            else if (kind == "succeeded" && !FailedDeployChecks(d).Any())
            {
                foreach (var e in Log.Where(e => e.Kind == "Staging deploy" && !e.Resolved)) { e.Resolved = true; e.ResolvedAt = DateTime.Now; }
                Store.SaveLog(Log);
            }
            DeployEvent?.Invoke(kind, d, details);
        }
        if (S.DeployAlerted.Count > 60) S.DeployAlerted.RemoveRange(0, S.DeployAlerted.Count - 60);
        if (changed) Store.SaveSettings(S);
    }

    async Task LoadLastFailure()
    {
        try
        {
            LastFailed = await GitLab.LastFailedPipeline(S);
            if (LastFailed == null || LastFailed.Id == _lastFailedInfoFor) return;
            // Details only change when there's a new failure, so look them up once.
            LastFailedMr = MrFor(LastFailed.Sha) ?? (Kind(LastFailed) == "build" ? await GitLab.MrForCommit(S, LastFailed.Sha) : null);
            LastFailedWho = LastFailedMr?.Accountable ?? "";
            if (LastFailedWho == "") { var trig = await GitLab.PipelineUser(S, LastFailed.Id); LastFailedWho = trig != "" ? $"{trig} (triggered)" : ""; }
            LastFailedJobs = (await GitLab.FailedJobs(S, LastFailed.Id)).Where(j => !j.AllowFailure).Select(j => j.Name).Distinct().ToList();
            _lastFailedInfoFor = LastFailed.Id;
        }
        catch { /* nice-to-have */ }
    }

    async Task CheckMergedMrs()
    {
        try { Mrs = await GitLab.MergedMrs(S); }
        catch { return; } // MR list is a nice-to-have; never break pipeline watching
        var newest = Mrs.Where(m => m.MergedAt != null).Max(m => m.MergedAt);
        if (newest == null) return;
        if (S.LastMergedAt == null) { S.LastMergedAt = newest; Store.SaveSettings(S); return; } // first run: no flood

        var fresh = Mrs.Where(m => m.MergedAt > S.LastMergedAt).OrderBy(m => m.MergedAt).ToList();
        if (fresh.Count == 0) return;
        S.LastMergedAt = newest;
        Store.SaveSettings(S);
        foreach (var m in fresh) NewMrIids.Add(m.Iid);
        if (S.NotifyMrs) MrsMerged?.Invoke(fresh);
    }

    // ---------------------------------------------------------------- user actions
    public void Acknowledge() { FailingUnacked = false; Raise(); }

    public void LogStaging(string note)
    {
        Log.Insert(0, new LogEntry { Kind = "Staging sync", Title = "Staging sync failed (urgent email)", Note = note.Trim(), HeroAtTime = S.IsHeroToday });
        Store.SaveLog(Log); Raise();
    }

    public void Resolve(string id, bool resolved)
    {
        var e = Log.FirstOrDefault(x => x.Id == id); if (e == null) return;
        e.Resolved = resolved; e.ResolvedAt = resolved ? DateTime.Now : null;
        Store.SaveLog(Log); Raise();
    }

    public void SetNote(string id, string note)
    {
        var e = Log.FirstOrDefault(x => x.Id == id); if (e == null) return;
        e.Note = note; Store.SaveLog(Log); Raise();
    }

    public void SetWho(string id, string who)
    {
        var e = Log.FirstOrDefault(x => x.Id == id); if (e == null) return;
        e.Who = who; Store.SaveLog(Log); Raise();
    }

    public void DeleteLog(string id)
    {
        Log.RemoveAll(x => x.Id == id); Store.SaveLog(Log); Raise();
    }

    /// <summary>Clears the Failure log (or only the resolved entries). Returns how many were removed.</summary>
    public int ClearLog(bool onlyResolved)
    {
        var n = Log.RemoveAll(x => !onlyResolved || x.Resolved);
        Store.SaveLog(Log); Raise();
        return n;
    }

    public void SaveTarget(string host, string project, string branch, int poll)
    {
        host = string.IsNullOrWhiteSpace(host) ? Config.DefaultHost : host.Trim();
        branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();
        project = project.Trim();
        if (host != S.Host || project != S.ProjectPath || branch != S.Branch)
        {
            S.LastAlertedFailedId = 0; S.LastSeenFinishedId = 0; S.LastMergedAt = null;
            CurrentFailed = null; Pipelines = new(); Mrs = new(); SelectedJobs = new();
            ResetDeploys(); S.DeployAlerted.Clear(); _deployBaselineDone = false;
            S.KnownRunners = new(); _nextRunners = DateTime.MinValue;
        }
        S.Host = host; S.ProjectPath = project; S.Branch = branch; S.PollSeconds = Math.Clamp(poll, 15, 3600);
        Store.SaveSettings(S);
    }
}
