using System.Media;
using System.Runtime.InteropServices;
using System.Text;

namespace PipelineWatch;

/// <summary>
/// The alarm sound, looped until stopped: your own audio file (MP3/WAV/WMA/M4A, played through Windows'
/// built-in media player via MCI) or, if none is set or it can't play, a siren generated in memory.
/// </summary>
static class Alarm
{
    static SoundPlayer? _player;
    static MemoryStream? _wav;
    static bool _mciOpen;
    const string Alias = "pipelinewatch_alarm";
    public static bool Playing { get; private set; }

    /// <summary>Your own alarm sound (a copy in %APPDATA%\PipelineWatch), or null for the built-in siren.</summary>
    public static string? CustomPath { get; set; }

    public static void Start()
    {
        if (Playing) return;
        if (CustomPath != null && File.Exists(CustomPath) && TryPlayFile(CustomPath, loop: true)) { Playing = true; return; }
        try
        {
            _wav ??= SirenWav.Build();
            _wav.Position = 0;
            _player ??= new SoundPlayer(_wav);
            _player.Load();
            _player.PlayLooping();
            Playing = true;
        }
        catch { SystemSounds.Hand.Play(); }
    }

    public static void Stop()
    {
        _player?.Stop();
        CloseFile();
        Playing = false;
    }

    /// <summary>Checks Windows can play a file (used before accepting it as the alarm sound).</summary>
    public static bool CanPlay(string path)
    {
        var ok = Mci($"open \"{path}\" type mpegvideo alias pipelinewatch_probe") == 0;
        Mci("close pipelinewatch_probe");
        return ok;
    }

    static bool TryPlayFile(string path, bool loop)
    {
        CloseFile();
        if (Mci($"open \"{path}\" type mpegvideo alias {Alias}") != 0) return false;
        _mciOpen = true;
        Mci($"setaudio {Alias} volume to 1000");
        if (Mci($"play {Alias}" + (loop ? " repeat" : "")) != 0) { CloseFile(); return false; }
        return true;
    }

    static void CloseFile()
    {
        if (!_mciOpen) return;
        Mci($"stop {Alias}");
        Mci($"close {Alias}");
        _mciOpen = false;
    }

    static int Mci(string command) => mciSendString(command, new StringBuilder(128), 128, IntPtr.Zero);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    static extern int mciSendString(string command, StringBuilder? returnValue, int returnLength, IntPtr hwndCallback);

}
