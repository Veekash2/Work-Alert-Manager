using System.Diagnostics;
using Photino.NET;

namespace PipelineWatch;

/// <summary>Linux entry point: one window (Photino / WebKitGTK) showing the same dashboard as on Windows.</summary>
static class LinuxProgram
{
    [STAThread]
    static void Main(string[] args)
    {
        Directory.CreateDirectory(Store.Folder);

        // One copy at a time. Starting it again asks the running copy to show its window.
        var lockPath = Store.PathIn("instance.lock");
        FileStream? instanceLock = null;
        var wait = args.Contains("--restarted") ? 40 : 1;   // after an update the old copy may still be closing
        for (var i = 0; i < wait && instanceLock == null; i++)
        {
            try { instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { if (i < wait - 1) Thread.Sleep(250); }
        }
        if (instanceLock == null)
        {
            File.WriteAllText(Store.PathIn("show.request"), DateTime.Now.ToString("O"));
            Console.WriteLine("Pipeline Watch is already running — showing its window.");
            return;
        }

        var logic = new LogicThread();            // all app logic runs on this one thread
        var host = new LinuxHost(logic);
        var window = host.CreateWindow(args.Contains("--minimized"));
        logic.Post(() => host.StartCore());
        window.WaitForClose();                    // runs the GTK main loop until the app quits

        host.Shutdown();
        instanceLock.Dispose();
    }
}

/// <summary>A single background thread with its own SynchronizationContext, so async code and timers
/// always continue on it — the shared core expects one thread, like the Windows UI thread.</summary>
sealed class LogicThread : SynchronizationContext
{
    readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _queue = new();

    public LogicThread()
    {
        var t = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (cb, state) in _queue.GetConsumingEnumerable())
                try { cb(state); } catch (Exception ex) { Console.Error.WriteLine(ex); }
        }) { IsBackground = true, Name = "PipelineWatch logic" };
        t.Start();
    }

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
    public override void Send(SendOrPostCallback d, object? state) => Post(d, state);
    public void Post(Action a) => Post(_ => a(), null);
    public void Post(Func<Task> a) => Post(_ => { _ = a(); }, null);
}

/// <summary>Timer that ticks on the logic thread.</summary>
sealed class LinuxTimer : IUiTimer
{
    readonly LogicThread _logic;
    readonly Action _tick;
    readonly Timer _t;
    public LinuxTimer(LogicThread logic, int intervalMs, Action tick)
    {
        _logic = logic; _tick = tick; Interval = intervalMs;
        _t = new Timer(_ => _logic.Post(() => { if (Enabled) _tick(); }));
    }
    public int Interval { get; set; }
    public bool Enabled { get; private set; }
    public void Start() { Enabled = true; _t.Change(Interval, Interval); }
    public void Stop() { Enabled = false; _t.Change(Timeout.Infinite, Timeout.Infinite); }
}
