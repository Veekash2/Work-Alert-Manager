using System.Diagnostics;
using System.Text;

namespace PipelineWatch;

/// <summary>Runs a Windows system program hidden, without blocking the window, and gives up after the timeout.</summary>
class CommandRunner : ICommandRunner
{
    public async Task<CommandResult> Run(string file, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["WSL_UTF8"] = "1";   // wsl.exe's own messages are UTF-16 otherwise

        StringBuilder output = new(), error = new();
        static void Add(StringBuilder to, string? line) { if (line != null) lock (to) to.AppendLine(line); }
        static string Text(StringBuilder from) { lock (from) return from.ToString(); }

        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => Add(output, e.Data);
        p.ErrorDataReceived += (_, e) => Add(error, e.Data);
        // Starting a process can take a moment too: keep all of it off the UI thread.
        await Task.Run(p.Start);
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var cts = new CancellationTokenSource(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            // Finished, but something it started still holds the output open: what it printed is complete.
            if (!p.HasExited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return new CommandResult(-1, Text(output), Text(error), TimedOut: true);
            }
        }
        return new CommandResult(p.ExitCode, Text(output), Text(error));
    }
}
