namespace PipelineWatch;

static class Program
{
    public const string ShowEventName = "PipelineWatch_ShowWindow";

    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(false, "PipelineWatch_SingleInstance");
        // After a restart the old instance may still be closing, so wait for it briefly.
        var wait = args.Contains("--restarted") ? TimeSpan.FromSeconds(10) : TimeSpan.Zero;
        bool owned;
        try { owned = mutex.WaitOne(wait); } catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            // Already running (probably hidden in the tray): ask that instance to open its window.
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); }
            catch { MessageBox.Show("Pipeline Watch is already running. Look for the coloured dot in the system tray.", "Pipeline Watch"); }
            return;
        }

        ApplicationConfiguration.Initialize();
#pragma warning disable WFO5001 // dark mode API is marked experimental
        Application.SetColorMode(Store.LoadSettings().Theme switch
        {
            "Dark" => SystemColorMode.Dark,
            "Light" => SystemColorMode.Classic,
            _ => SystemColorMode.System
        });
#pragma warning restore WFO5001
        Application.Run(new MainForm());
        mutex.ReleaseMutex();
    }
}
