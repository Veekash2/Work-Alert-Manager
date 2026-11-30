using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace PipelineWatch;

/// <summary>Draws the app's icon (a pulse line on a rounded square) and keeps the tray icon visible.</summary>
static class AppIcons
{
    /// <summary>Rounded square in the status colour with a white pulse line — readable at 16 px.</summary>
    public static Bitmap Draw(int size, Color fill)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        float pad = size * 0.04f, r = size * 0.24f, w = size - 2 * pad;
        using (var path = Rounded(pad, pad, w, w, r))
        using (var b = new SolidBrush(fill))
            g.FillPath(b, path);

        // pulse: flat — spike up — dip — flat
        float s = size;
        var pts = new[]
        {
            new PointF(s * .14f, s * .55f), new PointF(s * .34f, s * .55f), new PointF(s * .44f, s * .24f),
            new PointF(s * .57f, s * .78f), new PointF(s * .66f, s * .50f), new PointF(s * .86f, s * .50f)
        };
        using var pen = new Pen(Color.White, Math.Max(1.6f, s * .10f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(pen, pts);
        return bmp;
    }

    static GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>
    /// Windows 11 puts new tray icons in the hidden "^" overflow. Show ours next to the clock, once.
    /// If you later hide it yourself (IsPromoted = 0), that choice is respected.
    /// Also removes entries left behind by copies of the exe that no longer exist.
    /// </summary>
    public static void PromoteTrayIcon()
    {
        try
        {
            var me = Environment.ProcessPath;
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", writable: true);
            if (root == null || me == null) return;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name, writable: true);
                var path = k?.GetValue("ExecutablePath") as string;
                if (k == null || path == null || !Path.GetFileName(path).Equals("PipelineWatch.exe", StringComparison.OrdinalIgnoreCase)) continue;

                if (string.Equals(path, me, StringComparison.OrdinalIgnoreCase))
                {
                    if (k.GetValue("IsPromoted") == null) k.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                }
                else if (!File.Exists(path))
                {
                    k.Close();
                    root.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                }
            }
        }
        catch { /* cosmetic only */ }
    }
}
