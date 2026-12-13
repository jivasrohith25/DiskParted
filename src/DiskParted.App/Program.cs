using System.Drawing.Drawing2D;

namespace DiskParted.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            ErrorLog.Write(e.Exception);
            MessageBox.Show(e.Exception.Message + $"\n\nDetails were saved to {ErrorLog.Path}", MainForm.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) ErrorLog.Write(ex); };
        // --select X opens the app with drive X: selected.
        string? select = args.Length == 2 && args[0] == "--select" ? args[1].TrimEnd(':', '\\').ToUpperInvariant() : null;
        Application.Run(new MainForm(select));
    }
}

/// <summary>Unexpected errors go to a text file users can attach to a bug report.</summary>
internal static class ErrorLog
{
    public static string Path => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DiskParted-errors.log");
    public static void Write(Exception ex)
    {
        try { File.AppendAllText(Path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}"); } catch { }
    }
}

/// <summary>The app icon, drawn in code: a disk bar split into partitions.</summary>
internal static class AppIcon
{
    public static Icon Create(int size = 64)
    {
        using var bmp = Draw(size);
        return Icon.FromHandle(bmp.GetHicon());
    }

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float r = size * 0.2f;
        using (var path = Rounded(new RectangleF(1, 1, size - 2, size - 2), r))
        using (var b = new SolidBrush(Theme.Accent))
            g.FillPath(b, path);
        float pad = size * 0.16f, h = size * 0.34f, y = (size - h) / 2;
        float w = size - 2 * pad;
        using (var b1 = new SolidBrush(Color.White)) g.FillRectangle(b1, pad, y, w * 0.38f, h);
        using (var b2 = new SolidBrush(Color.FromArgb(255, 200, 120))) g.FillRectangle(b2, pad + w * 0.44f, y, w * 0.56f, h);
        using (var pen = new Pen(Color.White, Math.Max(1, size / 32f)))
        {
            float ay = y + h + size * 0.1f;
            g.DrawLine(pen, pad + w * 0.1f, ay, pad + w * 0.75f, ay);
            g.DrawLine(pen, pad + w * 0.75f, ay, pad + w * 0.62f, ay - size * 0.06f);
            g.DrawLine(pen, pad + w * 0.75f, ay, pad + w * 0.62f, ay + size * 0.06f);
        }
        return bmp;
    }

    private static GraphicsPath Rounded(RectangleF rc, float r)
    {
        var p = new GraphicsPath();
        p.AddArc(rc.X, rc.Y, r * 2, r * 2, 180, 90);
        p.AddArc(rc.Right - r * 2, rc.Y, r * 2, r * 2, 270, 90);
        p.AddArc(rc.Right - r * 2, rc.Bottom - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(rc.X, rc.Bottom - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }
}
