namespace PipelineWatch;

/// <summary>
/// Always-on-top pop-up shown while the alarm sounds: what went wrong + a big "Dismiss alarm" button.
/// A separate native window, so it appears even when the dashboard is minimised or on another page.
/// </summary>
class AlarmPopup : Form
{
    readonly Label _title = new() { Dock = DockStyle.Top, Height = 46, Font = new Font("Segoe UI Semibold", 15f), ForeColor = Color.White, TextAlign = ContentAlignment.BottomLeft, Padding = new Padding(22, 0, 22, 0) };
    readonly Label _details = new() { Dock = DockStyle.Top, Height = 74, Font = new Font("Segoe UI", 10.5f), ForeColor = Color.FromArgb(225, 225, 230), Padding = new Padding(22, 8, 22, 0) };
    readonly Label _since = new() { Dock = DockStyle.Top, Height = 22, Font = new Font("Segoe UI", 9f), ForeColor = Color.FromArgb(160, 160, 168), Padding = new Padding(22, 0, 22, 0) };
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    readonly Panel _stripe = new() { Dock = DockStyle.Top, Height = 6, BackColor = Color.FromArgb(217, 54, 54) };
    DateTime _started = DateTime.Now;
    bool _flash, _silent;

    public event Action? Dismissed;
    public event Action? OpenDashboard;

    public AlarmPopup()
    {
        Text = "Pipeline Watch — Alarm";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(460, 250);
        BackColor = Color.FromArgb(28, 28, 32);
        KeyPreview = true;

        var dismiss = new Button
        {
            Text = "🔕  Dismiss alarm", Font = new Font("Segoe UI Semibold", 13f),
            BackColor = Color.FromArgb(217, 54, 54), ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
            Size = new Size(260, 52), Location = new Point(22, 178), Cursor = Cursors.Hand
        };
        dismiss.FlatAppearance.BorderSize = 0;
        dismiss.Click += (_, _) => Dismiss();

        var open = new Button
        {
            Text = "Open dashboard", Font = new Font("Segoe UI", 10f),
            BackColor = Color.FromArgb(44, 44, 50), ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
            Size = new Size(140, 52), Location = new Point(296, 178), Cursor = Cursors.Hand
        };
        open.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 78);
        open.Click += (_, _) => OpenDashboard?.Invoke();

        Controls.Add(dismiss);
        Controls.Add(open);
        Controls.Add(_since);
        Controls.Add(_details);
        Controls.Add(_title);
        Controls.Add(_stripe);
        AcceptButton = dismiss;

        KeyDown += (_, e) => { if (e.KeyCode is Keys.Escape or Keys.Enter or Keys.Space) Dismiss(); };
        _tick.Tick += (_, _) =>
        {
            if (_silent) return;
            var s = (int)(DateTime.Now - _started).TotalSeconds;
            _since.Text = $"Sounding for {(s >= 60 ? $"{s / 60}m {s % 60}s" : $"{s}s")}  ·  Esc or Enter also dismisses";
            _flash = !_flash;
            _stripe.BackColor = _flash ? Color.FromArgb(255, 80, 80) : Color.FromArgb(150, 20, 20);
        };
        // Closing with the X also dismisses — nobody should have to hunt for how to stop it.
        FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Dismiss(); } };
    }

    public void ShowAlarm(string title, string details)
    {
        _title.Text = "🚨  " + title;
        _details.Text = details.Length > 220 ? details[..219] + "…" : details;
        _started = DateTime.Now;
        _silent = false;
        // bottom-right of the screen with the mouse, above the taskbar
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Right - Width - 24, area.Bottom - Height - 24);
        _tick.Start();
        if (!Visible) Show();
        TopMost = true;
        Activate();
        BringToFront();
    }

    /// <summary>The alarm length is up: the sound has stopped, but the pop-up stays until dismissed.</summary>
    public void Silenced(TimeSpan after)
    {
        _silent = true;
        _stripe.BackColor = Color.FromArgb(150, 20, 20);
        var t = after.TotalSeconds < 60 ? $"{(int)after.TotalSeconds} s" : $"{(int)after.TotalMinutes} min";
        _since.Text = $"🔇 Sound stopped after {t}  ·  dismiss when you've seen it";
    }

    public void HideAlarm()
    {
        _tick.Stop();
        if (Visible) Hide();
    }

    void Dismiss()
    {
        HideAlarm();
        Dismissed?.Invoke();
    }
}
