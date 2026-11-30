using System.Diagnostics;

namespace PipelineWatch;

/// <summary>
/// Alarm sound on Linux: your own file or the built-in siren, looped through whichever player is installed
/// (PipeWire pw-play, PulseAudio paplay, mpv, ffplay, VLC, aplay).
/// </summary>
sealed class LinuxSound : IAlarmSound
{
    Process? _proc;
    volatile bool _playing;
    readonly object _gate = new();

    public string? CustomPath { get; set; }
    public bool Playing => _playing;

    // Players that handle compressed audio (mp3, m4a, ogg…) and ones that are fine for WAV.
    static readonly (string Cmd, string[] Args)[] AnyFormat =
    {
        ("mpv", new[] { "--no-video", "--really-quiet" }),
        ("ffplay", new[] { "-nodisp", "-autoexit", "-loglevel", "quiet" }),
        ("cvlc", new[] { "--play-and-exit", "--quiet" }),
        ("pw-play", Array.Empty<string>()),
        ("paplay", Array.Empty<string>()),
    };
    static readonly (string Cmd, string[] Args)[] WavOnly =
    {
        ("pw-play", Array.Empty<string>()),
        ("paplay", Array.Empty<string>()),
        ("aplay", new[] { "-q" }),
    };

    public bool CanPlay(string path) => PlayerFor(path) != null;

    public void Start()
    {
        if (_playing) return;
        var file = CustomPath != null && File.Exists(CustomPath) && PlayerFor(CustomPath) != null ? CustomPath : SirenFile();
        var player = PlayerFor(file);
        if (player == null) { Console.Error.WriteLine("No audio player found (install pulseaudio-utils, pipewire or mpv)."); return; }
        _playing = true;
        new Thread(() =>
        {
            while (_playing)   // loop until stopped
            {
                Process? p;
                try
                {
                    var psi = new ProcessStartInfo(player.Value.Cmd) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var a in player.Value.Args) psi.ArgumentList.Add(a);
                    psi.ArgumentList.Add(file);
                    p = Process.Start(psi);
                }
                catch { break; }
                if (p == null) break;
                lock (_gate) _proc = p;
                p.WaitForExit();
                if (_playing) Thread.Sleep(150);
            }
        }) { IsBackground = true, Name = "alarm sound" }.Start();
    }

    public void Stop()
    {
        _playing = false;
        lock (_gate)
        {
            try { if (_proc is { HasExited: false }) _proc.Kill(); } catch { }
            _proc = null;
        }
    }

    static (string Cmd, string[] Args)? PlayerFor(string path)
    {
        var wav = path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
        foreach (var p in wav ? WavOnly.Concat(AnyFormat) : AnyFormat)
            if (OnPath(p.Cmd)) return p;
        return null;
    }

    static bool OnPath(string cmd) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':').Any(d => File.Exists(Path.Combine(d, cmd)));

    static string SirenFile()
    {
        var path = Store.PathIn("siren.wav");
        if (!File.Exists(path))
        {
            using var ms = SirenWav.Build();
            using var f = File.Create(path);
            ms.CopyTo(f);
        }
        return path;
    }
}
