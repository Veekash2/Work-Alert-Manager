namespace PipelineWatch;

/// <summary>What a finished (or failed, or timed-out) command printed.</summary>
record CommandResult(int ExitCode, string Output, string Error, bool TimedOut = false);

/// <summary>Runs one program with its arguments passed as an array (never as a shell string). Faked in the tests.</summary>
interface ICommandRunner
{
    Task<CommandResult> Run(string file, IReadOnlyList<string> args, TimeSpan timeout);
}

/// <summary>
/// Turns the GitLab runner on this Windows PC off and on by stopping/starting its systemd service in WSL, so to
/// GitLab the PC looks offline (its pause API would show the runner as "paused" instead).
/// The state is always what systemd reports, never what was last clicked.
/// </summary>
class RunnerSwitch
{
    public const string ConfirmOff = "Stop taking jobs? A running job gets up to 30 minutes to finish. The runner stays off after a restart until you turn it back on.";
    public const string OffNote = "GitLab can keep showing the runner as online for up to about 2 hours after its last contact.";

    const string Wsl = "wsl.exe";
    const string Service = "gitlab-runner";

    // The only commands this class can run. Nothing from the dashboard ever ends up in them.
    static string[] Systemctl(params string[] args) => ["-d", "Ubuntu", "-u", "root", "-e", "systemctl", .. args];
    static readonly string[] IsActive = Systemctl("is-active", Service);
    static readonly string[] IsEnabled = Systemctl("is-enabled", Service);
    static readonly string[] Disable = Systemctl("disable", Service);
    static readonly string[] Stop = Systemctl("stop", "--no-block", Service);
    static readonly string[] Enable = Systemctl("enable", Service);
    static readonly string[] Start = Systemctl("start", Service);

    static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);   // WSL may have to boot first
    static readonly TimeSpan ChangeTimeout = TimeSpan.FromMinutes(1);
    static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(5);     // start waits for Docker

    readonly ICommandRunner _run;
    readonly SemaphoreSlim _reading = new(1, 1);
    bool? _target;   // what the last click asked for, until the service gets there

    public RunnerSwitch(ICommandRunner run) => _run = run;

    public string State { get; private set; } = "checking";   // checking | on | starting | finishing | off | error
    public string? StateError { get; private set; }           // why State is "error"
    public string? CommandError { get; private set; }         // the last off/on command that failed
    public string? StartsWithPc { get; private set; }         // systemd's word: enabled, disabled, …
    public bool Busy { get; private set; }                    // an off/on command is running

    public bool InProgress => Busy || State is "starting" or "finishing";
    public bool ServiceFailed { get; private set; }           // systemd says "failed" (WSL itself is fine)
    public bool CanSwitch => !InProgress && (State is "on" or "off" || ServiceFailed);

    public event Action? Changed;

    public string Label => State switch
    {
        "on" => "On",
        "starting" => "Starting",
        "finishing" => "Finishing current job",
        "off" => "Off",
        "error" => "Error",
        _ => "Checking…"
    };

    /// <summary>Re-reads the service. A regular tick is skipped while another read is still running.</summary>
    public async Task Refresh(bool skipIfReading = false)
    {
        if (!await _reading.WaitAsync(skipIfReading ? 0 : Timeout.Infinite)) return;
        try
        {
            // Both exit non-zero for "inactive"/"disabled": the printed word is the answer, not the exit code.
            var active = await Try(IsActive, StatusTimeout);
            var (state, error) = Map(active);
            string? startsWithPc = null;
            if (state != "error" || Word(active) == "failed")
            {
                startsWithPc = Word(await Try(IsEnabled, StatusTimeout));
                // systemd calls a service that doesn't exist "inactive" too; that isn't "Off".
                if (startsWithPc == "not-found") (state, error) = ("error", $"There is no {Service} service in the WSL distro Ubuntu.");
            }
            State = state;
            StateError = error;
            StartsWithPc = startsWithPc;
            ServiceFailed = state == "error" && Word(active) == "failed" && startsWithPc != "not-found";
            if (_target != null && State == (_target.Value ? "on" : "off")) { CommandError = null; _target = null; }
        }
        finally { _reading.Release(); }
        Changed?.Invoke();
    }

    static string Word(CommandResult r) => r.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";

    static (string state, string? error) Map(CommandResult r) => r.TimedOut
        ? ("error", "WSL did not answer in time.")
        : Word(r) switch
        {
            "active" => ("on", null),
            "activating" => ("starting", null),
            "deactivating" => ("finishing", null),
            "inactive" => ("off", null),
            "failed" => ("error", $"The {Service} service has failed. Turn it on to try again, or see: journalctl -u {Service}"),
            _ => ("error", Message(r))
        };

    /// <summary>Turns the runner on or off. Turning off is refused unless the user confirmed it.</summary>
    public async Task<bool> Set(bool on, bool confirmed)
    {
        if (!CanSwitch || (!on && !confirmed)) return false;
        Busy = true;
        _target = on;
        CommandError = null;
        Changed?.Invoke();
        try
        {
            (string what, string[] args, TimeSpan timeout)[] steps = on
                ? [("enable", Enable, ChangeTimeout), ("start", Start, StartTimeout)]
                : [("disable", Disable, ChangeTimeout), ("stop", Stop, ChangeTimeout)];
            foreach (var (what, args, timeout) in steps)
            {
                var r = await Try(args, timeout);
                if (r.ExitCode == 0 && !r.TimedOut) continue;
                CommandError = $"{what} failed: " + (r.TimedOut ? $"no answer after {timeout.TotalMinutes:0} min." : Message(r));
                break;
            }
        }
        finally { Busy = false; }
        await Refresh();
        return true;
    }

    static string Message(CommandResult r)
    {
        var text = (r.Error.Trim() + "\n" + r.Output.Trim()).Trim();
        return text != "" ? text : $"no message (exit code {r.ExitCode}).";
    }

    async Task<CommandResult> Try(string[] args, TimeSpan timeout)
    {
        try { return await _run.Run(Wsl, args, timeout); }
        catch (Exception ex) { return new CommandResult(-1, "", ex.Message); }   // e.g. WSL isn't installed
    }
}
