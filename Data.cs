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
    // Windows: %APPDATA%\PipelineWatch.  Linux: ~/.config/PipelineWatch (DoNotVerify: ~/.config may not exist yet).
    static readonly string Dir = Path.Combine(AppDataRoot(), "PipelineWatch");

    static string AppDataRoot()
    {
        var p = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!string.IsNullOrEmpty(p)) return p;
        var home = Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrEmpty(home) ? Path.GetTempPath() : Path.Combine(home, ".config");
    }
    static readonly string SettingsFile = Path.Combine(Dir, "settings.json");
    static readonly string LogFile = Path.Combine(Dir, "log.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static string Folder => Dir;
    public static string PathIn(string fileName) => Path.Combine(Dir, fileName);

    /// <summary>True while the settings file exists but couldn't be read and no backup existed —
    /// the app is running on defaults and keeps trying to recover the real file.</summary>
    public static bool SettingsFromDefaults { get; private set; }

    public static Settings LoadSettings()
    {
        var loaded = Load<Settings>(SettingsFile);
        SettingsFromDefaults = loaded == null && File.Exists(SettingsFile);
        var s = loaded ?? new Settings();
        if (string.IsNullOrWhiteSpace(s.ProjectPath)) s.ProjectPath = Config.DefaultProjectPath;
        if (string.IsNullOrWhiteSpace(s.Host)) s.Host = Config.DefaultHost;
        if (string.IsNullOrWhiteSpace(s.Branch)) s.Branch = Config.DefaultBranch;
        if (string.IsNullOrWhiteSpace(s.Theme)) s.Theme = "System";
        return s;
    }
    public static void SaveSettings(Settings s)
    {
        // Running on defaults because the real file was unreadable? Recover it first — never wipe saved tokens.
        if (SettingsFromDefaults && !TryRecover(s))
        {
            if (!Damaged.Contains(SettingsFile)) return;   // only locked: don't touch it, try again later
            Unreadable.Add(SettingsFile);                   // genuinely damaged: keep a copy aside, then save fresh
            SettingsFromDefaults = false;
        }
        Save(SettingsFile, s);
    }

    /// <summary>Re-reads the real settings file and copies everything from it into <paramref name="s"/>.</summary>
    public static bool TryRecover(Settings s)
    {
        if (!SettingsFromDefaults) return true;
        try
        {
            var real = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile));
            if (real == null) return false;
            foreach (var p in typeof(Settings).GetProperties())
                if (p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(JsonIgnoreAttribute)))
                    p.SetValue(s, p.GetValue(real));
            SettingsFromDefaults = false;
            Unreadable.Remove(SettingsFile);
            return true;
        }
        catch { return false; }
    }
    public static List<LogEntry> LoadLog() => Load<List<LogEntry>>(LogFile) ?? new List<LogEntry>();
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

        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Opts));
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(tmp, file, true); break; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(200 * (attempt + 1)); }
        }
        try { File.Copy(file, BackupOf(file), true); } catch { } // last good copy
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
