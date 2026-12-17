using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PipelineWatch;

class Settings
{
    public string Host { get; set; } = Config.DefaultHost;
    public string ProjectPath { get; set; } = Config.DefaultProjectPath;
    public string Branch { get; set; } = Config.DefaultBranch;
    public int PollSeconds { get; set; } = 60;
    // Token saved from the app, encrypted with Windows DPAPI (only your Windows account can read it).
    public string TokenProtected { get; set; } = "";
    public string HeroDate { get; set; } = "";       // yyyy-MM-dd of the day you're hero
    public string Theme { get; set; } = "System";    // System | Light | Dark
    public bool AlarmEnabled { get; set; } = true;   // siren when the pipeline goes red
    public int AlarmSeconds { get; set; } = 30;      // how long the sound plays; 0 = until dismissed (capped at 30 min)
    public string AlarmSoundFile { get; set; } = ""; // your own alarm sound (copy in the data folder); empty = built-in siren
    public string AlarmSoundName { get; set; } = ""; // original file name, for display
    public bool NotifyMrs { get; set; } = true;      // tray notification for each MR merged to the branch
    public bool ShowScheduled { get; set; }          // show scheduled runs (merge-back-train etc.) in the list
    public bool AutoStartConfigured { get; set; }    // first launch turns "Start with Windows" on once
    public string MailUser { get; set; } = "";       // Gmail address for staging-sync emails
    public string MailPassProtected { get; set; } = ""; // Google App Password, DPAPI-encrypted
    public DateTimeOffset? MailBaseline { get; set; } // emails before this are imported quietly (no alarm)
    public string MailFromFilter { get; set; } = "";  // optional: only staging emails whose sender contains this

    [JsonIgnore]
    public string MailPass { get => Secrets.Unprotect(MailPassProtected); set => MailPassProtected = Secrets.Protect(value); }
    [JsonIgnore] public bool MailConfigured => MailUser != "" && MailPassProtected != "";

    // Saved but can't be decrypted right now (e.g. Windows still starting up): wait and retry, don't ask again.
    [JsonIgnore] public bool TokenLocked => TokenProtected != "" && string.IsNullOrWhiteSpace(Config.GitLabToken) && SavedToken == "";
    [JsonIgnore] public bool MailLocked => MailPassProtected != "" && MailPass == "";

    public bool TaskbarButton { get; set; } = true;  // keep a taskbar button while running in the background

    // Staging deploys
    public string StagingEnv { get; set; } = "";     // GitLab environment name; empty = find "staging" automatically
    public bool NotifyDeploys { get; set; } = true;  // tray notification when a staging deploy starts/succeeds/fails
    public List<string> DeployAlerted { get; set; } = new(); // "deployId:event" already announced (survives restarts)

    // Alarms you've dismissed: the same failure doesn't sound the alarm again (key → when dismissed).
    public Dictionary<string, DateTimeOffset> DismissedAlarms { get; set; } = new();

    // Runners
    public bool RunnerSwitchSeen { get; set; }       // this PC has the gitlab-runner service: show its switch, also when it errors
    public List<KnownRunner> KnownRunners { get; set; } = new(); // runners seen on the project's jobs, so offline ones stay listed

    // Updates (GitHub releases)
    public bool AutoCheckUpdates { get; set; } = true;
    public string UpdateNotifiedTag { get; set; } = "";   // tray note shown once per new version
    public string GitHubTokenProtected { get; set; } = ""; // optional, for the private repo; DPAPI-encrypted

    [JsonIgnore]
    public string GitHubToken { get => Secrets.Unprotect(GitHubTokenProtected); set => GitHubTokenProtected = Secrets.Protect(value); }
    public DateTimeOffset? LastMergedAt { get; set; } // newest merge we've already told you about
    public long LastAlertedFailedId { get; set; }
    public long LastSeenFinishedId { get; set; }

    [JsonIgnore] public bool IsHeroToday => HeroDate == DateTime.Today.ToString("yyyy-MM-dd");
    [JsonIgnore] public bool HasSavedToken => !string.IsNullOrEmpty(SavedToken);
    [JsonIgnore] public string EffectiveToken => !string.IsNullOrWhiteSpace(Config.GitLabToken) ? Config.GitLabToken.Trim() : SavedToken;

    [JsonIgnore]
    public string SavedToken { get => Secrets.Unprotect(TokenProtected); set => TokenProtected = Secrets.Protect(value); }
}

class LogEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Time { get; set; } = DateTime.Now;
    public string Kind { get; set; } = "";           // "Pipeline" or "Staging sync"
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Note { get; set; } = "";
    public bool Resolved { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public long PipelineId { get; set; }
    public bool HeroAtTime { get; set; }
    public string Who { get; set; } = "";            // MR author / merger / pipeline trigger
    public string MessageId { get; set; } = "";      // email Message-ID for staging-sync entries (dedupe)
    public bool FromEmail { get; set; }
}

static class Store
{
    // Where the data lives:
    //   Windows: a visible "Pipeline Watch data" folder on your Desktop (primary), mirrored to the old hidden
    //            %APPDATA%\PipelineWatch folder (spare copy). Startup uses whichever copy is most complete.
    //   Linux:   ~/.config/PipelineWatch (DoNotVerify: ~/.config may not exist yet).
    static readonly string? SpareDir = OperatingSystem.IsWindows() ? Path.Combine(AppDataRoot(), "PipelineWatch") : null;
    static readonly string Dir = ResolveDir();

    static string AppDataRoot()
    {
        var p = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!string.IsNullOrEmpty(p)) return p;
        var home = Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrEmpty(home) ? Path.GetTempPath() : Path.Combine(home, ".config");
    }

    static string ResolveDir()
    {
        if (!OperatingSystem.IsWindows()) return Path.Combine(AppDataRoot(), "PipelineWatch");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(desktop)) return SpareDir!;
        var dir = Path.Combine(desktop, "Pipeline Watch data");
        try
        {
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                // First run with the Desktop folder: bring the existing data over (the old folder stays as a spare copy).
                if (Directory.Exists(SpareDir))
                    foreach (var f in Directory.GetFiles(SpareDir))
                    {
                        var name = Path.GetFileName(f);
                        if (name.EndsWith(".tmp") || name.Contains(".unreadable-")) continue;
                        try { File.Copy(f, Path.Combine(dir, name), false); } catch { }
                    }
                File.WriteAllText(Path.Combine(dir, "README.txt"),
                    "Pipeline Watch keeps its settings and failure log here. Please don't delete this folder.\r\n" +
                    "Your GitLab token, Gmail App Password and GitHub token are stored encrypted (Windows DPAPI):\r\n" +
                    "they only work for your Windows account on this PC.\r\n" +
                    "A spare copy is kept in %APPDATA%\\PipelineWatch.\r\n");
            }
            return dir;
        }
        catch { return SpareDir!; }   // Desktop not writable: use the old place
    }

    static readonly string SettingsFile = Path.Combine(Dir, "settings.json");
    static readonly string LogFile = Path.Combine(Dir, "log.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static string Folder => Dir;
    public static string PathIn(string fileName) => Path.Combine(Dir, fileName);

    /// <summary>Appends a line to diagnostics.log in the data folder (kept small).</summary>
    public static void Diag(string message)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var path = Path.Combine(Dir, "diagnostics.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                File.WriteAllLines(path, File.ReadAllLines(path).TakeLast(500));
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [v{typeof(Store).Assembly.GetName().Version}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>True while every saved copy exists but couldn't be read — the app runs on defaults
    /// and keeps trying to recover them (and never saves over them).</summary>
    public static bool SettingsFromDefaults { get; private set; }

    // Every place a settings copy may be, best first.
    static IEnumerable<string> SettingsCandidates()
    {
        yield return SettingsFile;
        yield return BackupOf(SettingsFile);
        if (SpareDir != null && !string.Equals(SpareDir, Dir, StringComparison.OrdinalIgnoreCase))
        {
            yield return Path.Combine(SpareDir, "settings.json");
            yield return Path.Combine(SpareDir, "settings.backup.json");
        }
    }

    // How complete a copy is: the token matters most, then the project, then Gmail.
    static int Score(Settings s) => (s.TokenProtected != "" ? 4 : 0) + (s.ProjectPath != "" ? 2 : 0) + (s.MailUser != "" ? 1 : 0);

    /// <summary>Reads every saved copy (retrying locked files) and returns the most complete one.</summary>
    static (Settings? best, string? from, int found, List<string> notes) ReadBestSettings(bool patient)
    {
        Settings? best = null; string? from = null; var found = 0; var notes = new List<string>();
        foreach (var file in SettingsCandidates())
        {
            if (!File.Exists(file)) continue;
            found++;
            Settings? s = null;
            for (var attempt = 0; attempt < (patient && file == SettingsFile ? 8 : 2); attempt++)
            {
                try
                {
                    var text = File.ReadAllText(file);
                    s = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<Settings>(text);
                    if (s == null) notes.Add($"{file}: empty");
                    break;
                }
                catch (JsonException ex) { notes.Add($"{file}: damaged ({ex.Message})"); if (file == SettingsFile) Damaged.Add(file); break; }
                catch (Exception ex) { notes.Add($"{file}: {ex.GetType().Name} {ex.Message}"); Thread.Sleep(250 * (attempt + 1)); }
            }
            if (s == null) { if (file == SettingsFile) Unreadable.Add(file); continue; }
            if (best == null || Score(s) > Score(best)) { best = s; from = file; }
        }
        return (best, from, found, notes);
    }

    public static Settings LoadSettings()
    {
        var (best, from, found, notes) = ReadBestSettings(patient: true);
        SettingsFromDefaults = best == null && found > 0;
        Diag($"load: {(best != null ? $"using {from} (token={best.TokenProtected != ""}, project='{best.ProjectPath}', gmail={best.MailUser != ""})" : found > 0 ? "NO copy readable - running on defaults, will retry" : "nothing saved yet (first run)")}"
             + (notes.Count > 0 ? " | " + string.Join(" | ", notes) : ""));
        var s = best ?? new Settings();
        if (string.IsNullOrWhiteSpace(s.ProjectPath)) s.ProjectPath = Config.DefaultProjectPath;
        if (string.IsNullOrWhiteSpace(s.Host)) s.Host = Config.DefaultHost;
        if (string.IsNullOrWhiteSpace(s.Branch)) s.Branch = Config.DefaultBranch;
        if (string.IsNullOrWhiteSpace(s.Theme)) s.Theme = "System";
        // The alarm sound moved along with the data folder.
        if (s.AlarmSoundFile != "" && !File.Exists(s.AlarmSoundFile) && File.Exists(PathIn(Path.GetFileName(s.AlarmSoundFile))))
            s.AlarmSoundFile = PathIn(Path.GetFileName(s.AlarmSoundFile));
        else if (s.AlarmSoundFile != "" && SpareDir != null && s.AlarmSoundFile.StartsWith(SpareDir, StringComparison.OrdinalIgnoreCase) && File.Exists(PathIn(Path.GetFileName(s.AlarmSoundFile))))
            s.AlarmSoundFile = PathIn(Path.GetFileName(s.AlarmSoundFile));
        // Loaded from a spare/backup copy? Heal the main copy so every place holds the complete settings again.
        if (best != null && !string.Equals(from, SettingsFile, StringComparison.OrdinalIgnoreCase))
        {
            Unreadable.Remove(SettingsFile);
            Save(SettingsFile, s);
            Diag($"healed {SettingsFile} from {from}");
        }
        return s;
    }

    public static void SaveSettings(Settings s)
    {
        // Running on defaults because no copy could be read? Recover first — never wipe saved tokens.
        if (SettingsFromDefaults && !TryRecover(s))
        {
            if (!Damaged.Contains(SettingsFile)) { Diag("save skipped: saved copies still unreadable"); return; }
            Unreadable.Add(SettingsFile);                   // genuinely damaged: keep a copy aside, then save fresh
            SettingsFromDefaults = false;
        }
        Save(SettingsFile, s);
    }

    /// <summary>
    /// Re-reads the saved copies and, if one is more complete than what the app has in memory (e.g. the start-up
    /// read happened while Windows was still busy), copies it in. Returns true if the app now has good settings.
    /// </summary>
    public static bool TryRecover(Settings s)
    {
        var current = SettingsFromDefaults ? -1 : Score(s);
        if (current >= 7) return true;   // already has token, project and Gmail
        try
        {
            var (best, from, _, _) = ReadBestSettings(patient: false);
            if (best == null) return !SettingsFromDefaults;
            if (Score(best) <= current) return true;
            foreach (var p in typeof(Settings).GetProperties())
                if (p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(JsonIgnoreAttribute)))
                    p.SetValue(s, p.GetValue(best));
            Diag($"recovered settings from {from} (token={best.TokenProtected != ""}, project='{best.ProjectPath}', gmail={best.MailUser != ""})");
            SettingsFromDefaults = false;
            Unreadable.Remove(SettingsFile);
            Save(SettingsFile, s);   // write the complete settings back everywhere
            return true;
        }
        catch { return !SettingsFromDefaults; }
    }

    public static List<LogEntry> LoadLog()
    {
        var log = Load<List<LogEntry>>(LogFile);
        if (log == null && SpareDir != null) log = Load<List<LogEntry>>(Path.Combine(SpareDir, "log.json"));
        return log ?? new List<LogEntry>();
    }
    public static void SaveLog(List<LogEntry> l) => Save(LogFile, l);

    // Files that exist but couldn't be read at start-up. They're set aside (never overwritten) on the next save.
    static readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> Damaged = new(StringComparer.OrdinalIgnoreCase);   // readable but not valid JSON
    static string BackupOf(string file) => Path.ChangeExtension(file, ".backup.json");

    /// <summary>
    /// Reads a JSON file robustly. Right after Windows starts, the file can be briefly locked (antivirus,
    /// backup or sync tools), so it retries. If the file can't be read or is damaged, the last good backup is
    /// used. Returns null only when there is genuinely nothing saved yet.
    /// </summary>
    static T? Load<T>(string file) where T : class
    {
        if (File.Exists(file))
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    var text = File.ReadAllText(file);
                    if (!string.IsNullOrWhiteSpace(text)) return JsonSerializer.Deserialize<T>(text);
                    Damaged.Add(file);                      // empty file = damaged
                    break;
                }
                catch (JsonException) { Damaged.Add(file); break; } // damaged: retrying won't help
                catch (Exception) when (attempt < 7) { Thread.Sleep(250 * (attempt + 1)); } // locked/busy: wait and retry
                catch (Exception) { break; }
            }
            Unreadable.Add(file);
        }
        // Main file missing or unreadable → fall back to the last good copy.
        try
        {
            var bak = BackupOf(file);
            if (File.Exists(bak)) return JsonSerializer.Deserialize<T>(File.ReadAllText(bak));
        }
        catch { }
        return null;
    }

    static void Save<T>(string file, T value)
    {
        Directory.CreateDirectory(Dir);
        // Never write over a file we couldn't read: keep it aside so nothing in it is lost.
        if (Unreadable.Remove(file) && File.Exists(file))
            try { File.Copy(file, Path.ChangeExtension(file, $".unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true); } catch { }

        var json = JsonSerializer.Serialize(value, Opts);
        var tmp = file + ".tmp";
        try
        {
            File.WriteAllText(tmp, json);
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, file, true); break; }
                catch (IOException) when (attempt < 5) { Thread.Sleep(200 * (attempt + 1)); }
            }
            try { File.Copy(file, BackupOf(file), true); } catch { } // last good copy
        }
        catch (Exception ex) { Diag($"save of {Path.GetFileName(file)} to the main folder failed: {ex.Message}"); }

        // Spare copy in the old hidden folder (Windows), so one busy/synced folder can never lose your data.
        if (SpareDir != null && !string.Equals(SpareDir, Dir, StringComparison.OrdinalIgnoreCase))
            try
            {
                Directory.CreateDirectory(SpareDir);
                var spare = Path.Combine(SpareDir, Path.GetFileName(file));
                File.WriteAllText(spare + ".tmp", json);
                File.Move(spare + ".tmp", spare, true);
            }
            catch (Exception ex) { Diag($"spare copy of {Path.GetFileName(file)} failed: {ex.Message}"); }
    }
}

class Pipeline
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("sha")] public string Sha { get; set; } = "";
    [JsonPropertyName("web_url")] public string WebUrl { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }

    public static readonly HashSet<string> Finished = new() { "success", "failed", "canceled", "skipped" };
    public bool IsFinished => Finished.Contains(Status);
}

class Job
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("stage")] public string Stage { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("web_url")] public string WebUrl { get; set; } = "";
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("allow_failure")] public bool AllowFailure { get; set; }
    [JsonPropertyName("failure_reason")] public string? FailureReason { get; set; }
}

class GlEnvironment
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

class GlUser
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
}

class MergeRequest
{
    [JsonPropertyName("iid")] public long Iid { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("web_url")] public string WebUrl { get; set; } = "";
    [JsonPropertyName("author")] public GlUser? Author { get; set; }
    [JsonPropertyName("merge_user")] public GlUser? MergeUser { get; set; }
    [JsonPropertyName("merged_at")] public DateTimeOffset? MergedAt { get; set; }
    [JsonPropertyName("sha")] public string? Sha { get; set; }
    [JsonPropertyName("merge_commit_sha")] public string? MergeCommitSha { get; set; }
    [JsonPropertyName("squash_commit_sha")] public string? SquashCommitSha { get; set; }

    public bool HasSha(string sha) => sha.Length > 0 && (sha == MergeCommitSha || sha == SquashCommitSha || sha == Sha);
    public string Label => $"!{Iid} {Title}";
    public string Who => Author?.Name ?? "";
    public string Merger => MergeUser?.Name ?? "";
    public string Accountable => Merger != "" && Merger != Who ? $"{Who} (merged by {Merger})" : Who;
}

/// <summary>A runner the project has used. Its live status is read through its last job: listing a project's
/// runners needs the Maintainer role, reading jobs doesn't.</summary>
class KnownRunner
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public long LastJobId { get; set; }
    public DateTimeOffset? LastJobAt { get; set; }
    [JsonIgnore] public GlRunner? Live { get; set; }
    [JsonIgnore] public DateTimeOffset? ContactedAt { get; set; }
}

class GlRunner
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("runner_type")] public string? Type { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }              // online | offline | stale | never_contacted
    [JsonPropertyName("paused")] public bool Paused { get; set; }
    [JsonPropertyName("job_execution_status")] public string? Activity { get; set; } // active | idle
}

class GlRunnerManager
{
    [JsonPropertyName("contacted_at")] public DateTimeOffset? ContactedAt { get; set; }
}

/// <summary>A job, for the runner that ran it.</summary>
class RunnerJob
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [JsonPropertyName("runner")] public GlRunner? Runner { get; set; }
    [JsonPropertyName("runner_manager")] public GlRunnerManager? Manager { get; set; }
}

class PipeRef
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("web_url")] public string WebUrl { get; set; } = "";
}

class DeployJob
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("web_url")] public string WebUrl { get; set; } = "";
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [JsonPropertyName("finished_at")] public DateTimeOffset? FinishedAt { get; set; }
    [JsonPropertyName("allow_failure")] public bool AllowFailure { get; set; }
    [JsonPropertyName("pipeline")] public PipeRef? Pipeline { get; set; }
}

/// <summary>A GitLab deployment to an environment (here: staging). "blocked" = waiting for the manual deploy button.</summary>
class Deployment
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }
    [JsonPropertyName("sha")] public string Sha { get; set; } = "";
    [JsonPropertyName("user")] public GlUser? User { get; set; }
    [JsonPropertyName("deployable")] public DeployJob? Job { get; set; }

    public bool Ran => Status is "running" or "success" or "failed" or "canceled";

    /// <summary>The deploy job is "allowed to fail": GitLab then marks the deployment failed although the
    /// rollout went out — it's only a warning (e.g. a couple of 502s during the switchover).</summary>
    public bool WarningOnly => Status == "failed" && Job?.AllowFailure == true;

    /// <summary>Status as people mean it: a warning-only "failed" is a successful deploy.</summary>
    public string Effective => WarningOnly ? "success" : Status;
    public DateTimeOffset? Started => Job?.StartedAt ?? CreatedAt;
    public DateTimeOffset? Finished => Job?.FinishedAt ?? (Status is "success" or "failed" or "canceled" ? UpdatedAt : null);
}

class PipelineDetail
{
    [JsonPropertyName("user")] public GlUser? User { get; set; }
}

class GitLabException(string message) : Exception(message);

static class GitLab
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    static async Task<T> Get<T>(Settings s, string relative)
    {
        var url = $"{s.Host.TrimEnd('/')}/api/v4/projects/{Uri.EscapeDataString(s.ProjectPath.Trim())}{relative}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("PRIVATE-TOKEN", s.EffectiveToken);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("PipelineWatch", "1.0"));
        using var resp = await Http.SendAsync(req);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new GitLabException("Token rejected (401). Check the token and that it has read_api scope.");
        if (resp.StatusCode == HttpStatusCode.NotFound) throw new GitLabException($"Project '{s.ProjectPath}' not found (404). Check the path and that your token can see it.");
        if (!resp.IsSuccessStatusCode) throw new GitLabException($"GitLab returned {(int)resp.StatusCode} {resp.ReasonPhrase}.");
        var body = await resp.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(body) ?? throw new GitLabException("Empty response from GitLab.");
    }

    public static Task<List<Pipeline>> Pipelines(Settings s) =>
        Get<List<Pipeline>>(s, $"/pipelines?ref={Uri.EscapeDataString(s.Branch.Trim())}&per_page=60&order_by=id&sort=desc");

    public static async Task<List<Job>> FailedJobs(Settings s, long pipelineId)
    {
        try { return await Get<List<Job>>(s, $"/pipelines/{pipelineId}/jobs?scope[]=failed&per_page=50"); }
        catch { return new List<Job>(); }
    }

    /// <summary>All (latest, non-retried) jobs of a pipeline.</summary>
    public static async Task<List<Job>> Jobs(Settings s, long pipelineId)
    {
        var all = new List<Job>();
        for (int page = 1; page <= 5; page++)
        {
            var batch = await Get<List<Job>>(s, $"/pipelines/{pipelineId}/jobs?per_page=100&page={page}");
            all.AddRange(batch);
            if (batch.Count < 100) break;
        }
        return all;
    }

    /// <summary>The most recent failed pipeline on the branch, however long ago.</summary>
    public static async Task<Pipeline?> LastFailedPipeline(Settings s) =>
        (await Get<List<Pipeline>>(s, $"/pipelines?ref={Uri.EscapeDataString(s.Branch.Trim())}&status=failed&per_page=1&order_by=id&sort=desc")).FirstOrDefault();

    /// <summary>The MR that brought a commit in (works for old commits too).</summary>
    public static async Task<MergeRequest?> MrForCommit(Settings s, string sha)
    {
        try { return (await Get<List<MergeRequest>>(s, $"/repository/commits/{sha}/merge_requests")).FirstOrDefault(m => m.MergedAt != null); }
        catch { return null; }
    }

    public static async Task<string> PipelineUser(Settings s, long pipelineId)
    {
        try { return (await Get<PipelineDetail>(s, $"/pipelines/{pipelineId}")).User?.Name ?? ""; }
        catch { return ""; }
    }

    /// <summary>The project's newest jobs, with the runner that ran each.</summary>
    public static Task<List<RunnerJob>> RecentJobs(Settings s, int page) => Get<List<RunnerJob>>(s, $"/jobs?per_page=100&page={page}");
    public static Task<RunnerJob> JobRunner(Settings s, long jobId) => Get<RunnerJob>(s, $"/jobs/{jobId}");

    public static Task<List<Deployment>> Deployments(Settings s, string env, string? status, int perPage) =>
        Get<List<Deployment>>(s, $"/deployments?environment={Uri.EscapeDataString(env)}&order_by=id&sort=desc&per_page={perPage}" + (status != null ? $"&status={status}" : ""));

    public static async Task<string?> FindEnvironment(Settings s, string search)
    {
        var envs = await Get<List<GlEnvironment>>(s, $"/environments?search={Uri.EscapeDataString(search)}&per_page=20");
        return envs.FirstOrDefault(e => e.Name.Equals(search, StringComparison.OrdinalIgnoreCase))?.Name
               ?? envs.FirstOrDefault(e => e.Name.EndsWith("/" + search, StringComparison.OrdinalIgnoreCase))?.Name
               ?? envs.FirstOrDefault()?.Name;
    }

    public static Task<List<MergeRequest>> MergedMrs(Settings s) =>
        Get<List<MergeRequest>>(s, $"/merge_requests?state=merged&target_branch={Uri.EscapeDataString(s.Branch.Trim())}&order_by=merged_at&sort=desc&per_page=30");
}
