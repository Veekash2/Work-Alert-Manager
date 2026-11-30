using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace PipelineWatch;

record ReleaseInfo(string Tag, Version Version, string PageUrl, string? AssetApiUrl, long AssetSize, string Notes, DateTimeOffset? Published,
                   string? DebApiUrl = null, long DebSize = 0);

/// <summary>Checks GitHub releases for a newer PipelineWatch.exe and can swap it in place.</summary>
static class Updater
{
    public const string Repo = "Veekash2/Work-Alert-Manager";
    // Each release carries both: the Windows exe and the Linux single-file binary.
    static string AssetName => OperatingSystem.IsWindows() ? "PipelineWatch.exe" : "PipelineWatch-linux-x64";
    const string DebAssetName = "pipelinewatch_amd64.deb";   // Linux installs from the .deb update through apt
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
        string? assetUrl = null, debUrl = null; long size = 0, debSize = 0;
        foreach (var a in r.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString();
            if (name == AssetName) { assetUrl = a.GetProperty("url").GetString(); size = a.GetProperty("size").GetInt64(); }
            if (name == DebAssetName) { debUrl = a.GetProperty("url").GetString(); debSize = a.GetProperty("size").GetInt64(); }
        }
        var tag = r.GetProperty("tag_name").GetString() ?? "";
        return new ReleaseInfo(tag, ParseVersion(tag), r.GetProperty("html_url").GetString() ?? "", assetUrl, size,
            r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            r.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetDateTimeOffset() : null,
            debUrl, debSize);
    }

    /// <summary>Downloads the new exe and swaps it in. The running exe can be renamed (not overwritten), so:
    /// current → PipelineWatch.old.exe, new → PipelineWatch.exe. Caller then restarts the app.</summary>
    public static async Task<string> Install(ReleaseInfo rel, string token)
    {
        if (!OperatingSystem.IsWindows() && InstalledFromDeb()) return await InstallDeb(rel, token);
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
        var head = new byte[4];
        await using (var f = File.OpenRead(newPath)) _ = await f.ReadAsync(head);
        // Windows programs start with "MZ", Linux ones with 0x7F "ELF".
        var looksRight = OperatingSystem.IsWindows() ? head[0] == 'M' && head[1] == 'Z'
                                                     : head[0] == 0x7F && head[1] == 'E' && head[2] == 'L' && head[3] == 'F';
        if (info.Length < 500_000 || !looksRight || (rel.AssetSize > 0 && info.Length != rel.AssetSize))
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

    // ------------------------------------------------------------------ Linux .deb installs
    /// <summary>Installed system-wide from the .deb (/opt/pipelinewatch, owned by root): update through apt.</summary>
    static bool InstalledFromDeb()
    {
        var exe = Environment.ProcessPath ?? "";
        return exe.StartsWith("/opt/pipelinewatch/", StringComparison.Ordinal) && File.Exists("/var/lib/dpkg/info/pipelinewatch.list");
    }

    /// <summary>Downloads the new .deb and installs it with apt, asking for the admin password through the
    /// system's normal prompt (pkexec / polkit). apt replaces /opt/pipelinewatch/PipelineWatch; the caller restarts it.</summary>
    static async Task<string> InstallDeb(ReleaseInfo rel, string token)
    {
        if (rel.DebApiUrl == null) throw new Exception($"Release {rel.Tag} has no {DebAssetName} attached.");
        var exe = Environment.ProcessPath!;
        var deb = Path.Combine(Path.GetTempPath(), $"pipelinewatch-{rel.Version}.deb");
        using (var resp = await Http.SendAsync(Req(rel.DebApiUrl, token, "application/octet-stream"), HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(deb);
            await resp.Content.CopyToAsync(fs);
        }
        var head = new byte[7];
        await using (var f = File.OpenRead(deb)) _ = await f.ReadAsync(head);
        if (System.Text.Encoding.ASCII.GetString(head) != "!<arch>" || (rel.DebSize > 0 && new FileInfo(deb).Length != rel.DebSize))
        {
            File.Delete(deb);
            throw new Exception("The download looks broken, so nothing was changed. Try again.");
        }

        var installer = OnPath("apt-get") ? new[] { "apt-get", "install", "-y", "--allow-downgrades", deb } : new[] { "dpkg", "-i", deb };
        string[] cmd;
        if (Environment.UserName == "root") cmd = installer;
        else if (OnPath("pkexec")) cmd = new[] { "pkexec" }.Concat(installer).ToArray();
        else throw new Exception($"Downloaded the update. Install it with:  sudo apt install {deb}");

        var (code, output) = await Task.Run(() => RunAndWait(cmd));
        if (code is 126 or 127 && cmd[0] == "pkexec") throw new Exception("Update cancelled — the admin password is needed to install it.");
        if (code != 0)
        {
            var lastLine = output.Trim().Split('\n').LastOrDefault() ?? "";
            throw new Exception($"Installing the update failed (exit {code}). {lastLine}  You can install it with: sudo apt install {deb}");
        }
        try { File.Delete(deb); } catch { }
        return exe;   // same path, now the new version
    }

    static (int, string) RunAndWait(string[] cmd)
    {
        var psi = new ProcessStartInfo(cmd[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
        psi.Environment["DEBIAN_FRONTEND"] = "noninteractive";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result + stderr);
    }

    static bool OnPath(string cmd) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/sbin:/usr/bin:/sbin:/bin").Split(':').Any(d => File.Exists(Path.Combine(d, cmd)));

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
