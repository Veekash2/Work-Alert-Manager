using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace PipelineWatch;

record ReleaseInfo(string Tag, Version Version, string PageUrl, string? AssetApiUrl, long AssetSize, string Notes, DateTimeOffset? Published);

/// <summary>Checks GitHub releases for a newer PipelineWatch.exe and can swap it in place.</summary>
static class Updater
{
    public const string Repo = "Veekash2/Work-Alert-Manager";
    // Each release carries both: the Windows exe and the Linux single-file binary.
    static string AssetName => OperatingSystem.IsWindows() ? "PipelineWatch.exe" : "PipelineWatch-linux-x64";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            return ParseVersion(v.Split('+')[0]);
        }
    }

    static Version ParseVersion(string s)
    {
        s = s.Trim().TrimStart('v', 'V');
        var core = s.Split('-')[0];
        return Version.TryParse(core.Count(c => c == '.') == 0 ? core + ".0" : core, out var v) ? v : new Version(0, 0);
    }

    /// <summary>Token for the private repo: the one saved in Settings, else the logged-in GitHub CLI.</summary>
    public static string ResolveToken(string saved) => !string.IsNullOrWhiteSpace(saved) ? saved.Trim() : GhCliToken() ?? "";

    static string? GhCliToken()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("gh", "auth token")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            });
            if (p == null) return null;
            var t = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
            return p.ExitCode == 0 && t.Length > 10 ? t : null;
        }
        catch { return null; } // gh not installed
    }

    static HttpRequestMessage Req(string url, string token, string accept)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        r.Headers.UserAgent.Add(new ProductInfoHeaderValue("PipelineWatch", Current.ToString()));
        r.Headers.Accept.ParseAdd(accept);
        if (token != "") r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return r;
    }

    public static async Task<ReleaseInfo> Latest(string token)
    {
        using var resp = await Http.SendAsync(Req($"https://api.github.com/repos/{Repo}/releases/latest", token, "application/vnd.github+json"));
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new Exception(token == "" ? "The repo is private: add a GitHub token in Settings → Updates." : "No release found (or the token can't see the repo).");
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new Exception("GitHub rejected the token (401). Make a new one in Settings → Updates.");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var r = doc.RootElement;
        string? assetUrl = null; long size = 0;
        foreach (var a in r.GetProperty("assets").EnumerateArray())
            if (a.GetProperty("name").GetString() == AssetName) { assetUrl = a.GetProperty("url").GetString(); size = a.GetProperty("size").GetInt64(); }
        var tag = r.GetProperty("tag_name").GetString() ?? "";
        return new ReleaseInfo(tag, ParseVersion(tag), r.GetProperty("html_url").GetString() ?? "", assetUrl, size,
            r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            r.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetDateTimeOffset() : null);
    }

    /// <summary>Downloads the new exe and swaps it in. The running exe can be renamed (not overwritten), so:
    /// current → PipelineWatch.old.exe, new → PipelineWatch.exe. Caller then restarts the app.</summary>
    public static async Task<string> Install(ReleaseInfo rel, string token)
    {
        if (rel.AssetApiUrl == null) throw new Exception($"Release {rel.Tag} has no {AssetName} attached.");
        var exe = Environment.ProcessPath ?? throw new Exception("Can't find my own exe.");
        var dir = Path.GetDirectoryName(exe)!;
        var newPath = Path.Combine(dir, "PipelineWatch.new.exe");
        var oldPath = Path.Combine(dir, "PipelineWatch.old.exe");

        // Asset API URL + octet-stream → GitHub redirects to a signed download link (the token isn't sent there).
        using (var resp = await Http.SendAsync(Req(rel.AssetApiUrl, token, "application/octet-stream"), HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(newPath);
            await resp.Content.CopyToAsync(fs);
        }

        var info = new FileInfo(newPath);
        var head = new byte[2];
        await using (var f = File.OpenRead(newPath)) _ = await f.ReadAsync(head);
        if (info.Length < 500_000 || head[0] != 'M' || head[1] != 'Z' || (rel.AssetSize > 0 && info.Length != rel.AssetSize))
        {
            File.Delete(newPath);
            throw new Exception("The download looks broken, so nothing was changed. Try again.");
        }

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(newPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                          UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        try
        {
            if (File.Exists(oldPath)) File.Delete(oldPath);
            File.Move(exe, oldPath);                 // allowed while running (Windows and Linux)
        }
        catch (UnauthorizedAccessException)
        {
            File.Delete(newPath);
            throw new Exception("No permission to replace the app here (installed system-wide, e.g. from the .deb). Install the new version from the Releases page instead.");
        }
        try { File.Move(newPath, exe); }
        catch { File.Move(oldPath, exe); throw; } // put the original back if anything goes wrong
        return exe;
    }

    /// <summary>Removes the previous version left behind by an update.</summary>
    public static void CleanupOld()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            if (dir == null) return;
            foreach (var f in new[] { "PipelineWatch.old.exe", "PipelineWatch.new.exe" })
            {
                var p = Path.Combine(dir, f);
                if (File.Exists(p)) File.Delete(p);
            }
        }
        catch { /* still locked by the old process for a moment; next start cleans up */ }
    }
}
