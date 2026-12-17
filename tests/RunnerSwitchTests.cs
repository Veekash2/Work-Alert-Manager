using Xunit;

namespace PipelineWatch.Tests;

/// <summary>Stands in for WSL: a pretend service whose state the commands change. Never starts a process.</summary>
class FakeCommands : ICommandRunner
{
    public string Active = "active", Enabled = "enabled";
    public readonly List<string> Ran = new();
    public readonly Dictionary<string, Func<Task<CommandResult>>> Override = new();   // by systemctl verb

    public Task<CommandResult> Run(string file, IReadOnlyList<string> args, TimeSpan timeout)
    {
        Assert.Equal("wsl.exe", file);
        Assert.Equal(["-d", "Ubuntu", "-u", "root", "-e", "systemctl"], args.Take(6));
        Assert.Equal("gitlab-runner", args[^1]);
        var verb = args[6];
        Ran.Add(string.Join(" ", args.Skip(6)));
        if (Override.TryGetValue(verb, out var f)) return f();
        switch (verb)
        {
            case "is-active": return Result(Active == "active" ? 0 : 3, Active + "\n");
            case "is-enabled": return Result(Enabled == "enabled" ? 0 : 1, Enabled + "\n");
            case "enable": Enabled = "enabled"; break;
            case "disable": Enabled = "disabled"; break;
            case "start": Active = "active"; break;
            case "stop": Active = "deactivating"; break;
        }
        return Result(0, "");
    }

    public static Task<CommandResult> Result(int exit, string output, string error = "", bool timedOut = false) =>
        Task.FromResult(new CommandResult(exit, output, error, timedOut));

    public string[] Changes => Ran.Where(c => !c.StartsWith("is-")).ToArray();
}

public class RunnerSwitchTests
{
    readonly FakeCommands _wsl = new();
    readonly RunnerSwitch _runner;
    public RunnerSwitchTests() => _runner = new RunnerSwitch(_wsl);

    // ---------------------------------------------------------------- state mapping
    [Theory]
    [InlineData("active", "on", "On", true)]
    [InlineData("activating", "starting", "Starting", false)]
    [InlineData("deactivating", "finishing", "Finishing current job", false)]
    [InlineData("inactive", "off", "Off", true)]
    [InlineData("failed", "error", "Error", true)]
    public async Task ShowsWhatTheServiceReports(string word, string state, string label, bool canSwitch)
    {
        _wsl.Active = word;
        await _runner.Refresh();
        Assert.Equal((state, label, canSwitch), (_runner.State, _runner.Label, _runner.CanSwitch));
        Assert.Equal(state == "error", _runner.StateError != null);
    }

    [Fact]
    public void BeforeTheFirstCheckItClaimsNeitherOnNorOff()
    {
        Assert.Equal("checking", _runner.State);
        Assert.False(_runner.CanSwitch);
    }

    [Fact]
    public async Task InactiveAndDisabledAreNotErrorsDespiteTheirExitCodes()
    {
        (_wsl.Active, _wsl.Enabled) = ("inactive", "disabled");
        await _runner.Refresh();
        Assert.Equal(("off", "disabled"), (_runner.State, _runner.StartsWithPc));
        Assert.Null(_runner.StateError);
    }

    [Fact]
    public async Task UnreachableWslIsAnErrorWithItsMessage()
    {
        _wsl.Override["is-active"] = () => FakeCommands.Result(-1, "There is no distribution with the supplied name.\r\nError code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND\r\n");
        await _runner.Refresh();
        Assert.Equal("error", _runner.State);
        Assert.Contains("WSL_E_DISTRO_NOT_FOUND", _runner.StateError);
        Assert.False(_runner.CanSwitch);
    }

    [Fact]
    public async Task MissingWslIsAnErrorWithItsMessage()
    {
        _wsl.Override["is-active"] = () => throw new InvalidOperationException("cannot find wsl.exe");
        await _runner.Refresh();
        Assert.Equal(("error", "cannot find wsl.exe"), (_runner.State, _runner.StateError));
    }

    [Fact]
    public async Task StatusTimeoutIsAnErrorEvenIfAWordWasPrinted()
    {
        _wsl.Override["is-active"] = () => FakeCommands.Result(-1, "active\n", timedOut: true);
        await _runner.Refresh();
        Assert.Equal("error", _runner.State);
    }

    [Fact]
    public async Task AServiceThatDoesNotExistIsNotOff()
    {
        (_wsl.Active, _wsl.Enabled) = ("inactive", "not-found");
        await _runner.Refresh();
        Assert.Equal("error", _runner.State);
        Assert.False(_runner.CanSwitch);
    }

    // ---------------------------------------------------------------- turning off and on
    [Fact]
    public async Task TurningOffWithoutConfirmationRunsNothing()
    {
        await _runner.Refresh();
        Assert.False(await _runner.Set(on: false, confirmed: false));
        Assert.Empty(_wsl.Changes);
        Assert.Equal("on", _runner.State);
    }

    [Fact]
    public async Task TurningOffDisablesThenStopsAndShowsTheRealState()
    {
        await _runner.Refresh();
        Assert.True(await _runner.Set(on: false, confirmed: true));
        Assert.Equal(["disable gitlab-runner", "stop --no-block gitlab-runner"], _wsl.Changes);
        Assert.Equal("finishing", _runner.State);   // not "off": the job is still running
        Assert.False(_runner.CanSwitch);
        _wsl.Active = "inactive";
        await _runner.Refresh();
        Assert.Equal("off", _runner.State);
    }

    [Fact]
    public async Task TurningOnEnablesThenStartsWithoutConfirmation()
    {
        (_wsl.Active, _wsl.Enabled) = ("inactive", "disabled");
        await _runner.Refresh();
        Assert.True(await _runner.Set(on: true, confirmed: false));
        Assert.Equal(["enable gitlab-runner", "start gitlab-runner"], _wsl.Changes);
        Assert.Equal("on", _runner.State);
    }

    [Fact]
    public async Task WhileStartingItIsLockedButStillShowsTheRealState()
    {
        (_wsl.Active, _wsl.Enabled) = ("inactive", "disabled");
        await _runner.Refresh();
        var start = new TaskCompletionSource<CommandResult>();
        _wsl.Override["start"] = () => { _wsl.Active = "activating"; return start.Task; };

        var change = _runner.Set(on: true, confirmed: false);
        Assert.True(_runner.Busy);
        await _runner.Refresh();
        Assert.Equal("starting", _runner.State);
        Assert.False(await _runner.Set(on: false, confirmed: true));   // a second click does nothing
        Assert.Equal(["enable gitlab-runner", "start gitlab-runner"], _wsl.Changes);

        _wsl.Active = "active";
        start.SetResult(new CommandResult(0, "", ""));
        await change;
        Assert.Equal(("on", false, true), (_runner.State, _runner.Busy, _runner.CanSwitch));
    }

    // ---------------------------------------------------------------- command failures
    [Fact]
    public async Task IfDisableFailsItDoesNotStopAndShowsTheErrorWithTheReReadState()
    {
        await _runner.Refresh();
        _wsl.Override["disable"] = () => FakeCommands.Result(1, "", "Access denied");
        await _runner.Set(on: false, confirmed: true);
        Assert.Equal(["disable gitlab-runner"], _wsl.Changes);
        Assert.Equal(("on", "disable failed: Access denied"), (_runner.State, _runner.CommandError));
        Assert.StartsWith("is-", _wsl.Ran[^1]);   // re-read after the failure
        await _runner.Refresh();
        Assert.NotNull(_runner.CommandError);     // still shown after a regular refresh
    }

    [Fact]
    public async Task IfStopFailsItStaysOnAndSaysSo()
    {
        await _runner.Refresh();
        _wsl.Override["stop"] = () => FakeCommands.Result(1, "", "Connection timed out");
        await _runner.Set(on: false, confirmed: true);
        Assert.Equal(("on", "disabled"), (_runner.State, _runner.StartsWithPc));
        Assert.Contains("Connection timed out", _runner.CommandError);
    }

    [Fact]
    public async Task IfStartFailsItShowsBothTheErrorAndTheFailedServiceAndCanBeRetried()
    {
        _wsl.Active = "inactive";
        await _runner.Refresh();
        _wsl.Override["start"] = () => { _wsl.Active = "failed"; return FakeCommands.Result(1, "", "Job for gitlab-runner.service failed"); };
        await _runner.Set(on: true, confirmed: false);
        Assert.Equal("error", _runner.State);
        Assert.Contains("Job for gitlab-runner.service failed", _runner.CommandError);

        _wsl.Override.Clear();
        Assert.True(await _runner.Set(on: true, confirmed: false));
        Assert.Equal("on", _runner.State);
        Assert.Null(_runner.CommandError);
    }

    [Fact]
    public async Task AStartThatTimesOutIsReportedAndClearsOnceTheServiceIsUp()
    {
        _wsl.Active = "inactive";
        await _runner.Refresh();
        _wsl.Override["start"] = () => { _wsl.Active = "activating"; return FakeCommands.Result(-1, "", timedOut: true); };
        await _runner.Set(on: true, confirmed: false);
        Assert.Equal("starting", _runner.State);
        Assert.Contains("no answer after 5 min", _runner.CommandError);
        _wsl.Active = "active";
        await _runner.Refresh();
        Assert.Equal("on", _runner.State);
        Assert.Null(_runner.CommandError);
    }

    [Fact]
    public async Task ARegularTickIsSkippedWhileAReadIsStillRunning()
    {
        var slow = new TaskCompletionSource<CommandResult>();
        _wsl.Override["is-active"] = () => slow.Task;
        var first = _runner.Refresh();
        await _runner.Refresh(skipIfReading: true);
        Assert.Single(_wsl.Ran);
        slow.SetResult(new CommandResult(0, "active\n", ""));
        await first;
        Assert.Equal("on", _runner.State);
    }
}
