using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DiskParted.App;

internal static class Theme
{
    public static readonly Font UiFont = new("Segoe UI", 9f);
    public static readonly Font UiBold = new("Segoe UI Semibold", 9f);
    public static readonly Font Heading = new("Segoe UI Semibold", 11f);
    public static readonly Font Title = new("Segoe UI Semibold", 13f);
    public static readonly Font Small = new("Segoe UI", 8.25f);
    public static readonly Font SmallBold = new("Segoe UI Semibold", 8.25f);
    public static readonly Font Caps = new("Segoe UI Semibold", 7.75f);
    public static readonly Font MonoFont = new("Consolas", 9f);

    // Palette
    public static readonly Color Accent = Color.FromArgb(0, 120, 110);        // teal, matches the icon
    public static readonly Color AccentDark = Color.FromArgb(0, 94, 86);
    public static readonly Color AccentLight = Color.FromArgb(225, 242, 240);
    public static readonly Color AccentSoft = Color.FromArgb(240, 249, 248);
    public static readonly Color Canvas = Color.FromArgb(243, 245, 247);
    public static readonly Color Surface = Color.White;
    public static readonly Color Border = Color.FromArgb(225, 229, 234);
    public static readonly Color Text = Color.FromArgb(31, 41, 55);
    public static readonly Color Muted = Color.FromArgb(107, 114, 128);
    public static readonly Color Faint = Color.FromArgb(156, 163, 175);
    public static readonly Color Pending = Color.FromArgb(217, 119, 6);       // amber
    public static readonly Color Danger = Color.FromArgb(200, 40, 40);
    public static readonly Color Sidebar = Surface;

    public static Color FsColor(string fs) => fs switch
    {
        "NTFS" => Color.FromArgb(37, 99, 235),
        "FAT32" or "FAT" => Color.FromArgb(22, 163, 74),
        "exFAT" => Color.FromArgb(8, 145, 178),
        "ReFS" => Color.FromArgb(124, 58, 237),
        "BitLocker" => Color.FromArgb(71, 85, 105),
        "" or "RAW" => Color.FromArgb(156, 163, 175),
        _ => Color.FromArgb(180, 83, 9),
    };

    public static Color KindColor(Core.PartModel p) =>
        p.IsEfi ? Color.FromArgb(202, 138, 4) :
        p.IsMsr ? Color.FromArgb(120, 128, 140) :
        p.IsRecovery ? Color.FromArgb(219, 39, 119) :
        FsColor(p.FileSystem);

    /// <summary>Mixes <paramref name="c"/> with white; amount 0 = white, 1 = the color.</summary>
    public static Color Tint(Color c, double amount) => Color.FromArgb(
        (int)(255 - (255 - c.R) * amount), (int)(255 - (255 - c.G) * amount), (int)(255 - (255 - c.B) * amount));

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 1) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
    {
        using var path = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    public static void DrawRound(Graphics g, Color c, float width, RectangleF r, float radius)
    {
        using var path = Round(r, radius);
        using var pen = new Pen(c, width);
        g.DrawPath(pen, path);
    }

    /// <summary>A usage bar: track plus a filled part.</summary>
    public static void UsageBar(Graphics g, Rectangle r, double fraction, Color fill)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        FillRound(g, Color.FromArgb(229, 231, 235), r, r.Height / 2f);
        if (fraction > 0)
        {
            var f = new RectangleF(r.X, r.Y, Math.Max(r.Height, (float)(r.Width * Math.Clamp(fraction, 0, 1))), r.Height);
            FillRound(g, fraction > 0.9 ? Danger : fill, f, r.Height / 2f);
        }
        g.SmoothingMode = old;
    }

    // ===================================================== dialogs

    public static void Primary(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.BackColor = Accent;
        b.ForeColor = Color.White;
        b.Font = UiBold;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 104, 96);
        b.FlatAppearance.MouseDownBackColor = AccentDark;
        b.MinimumSize = new Size(Math.Max(b.MinimumSize.Width, 96), 32);
        b.Cursor = Cursors.Hand;
        b.EnabledChanged += (_, _) => { b.BackColor = b.Enabled ? Accent : Color.FromArgb(226, 232, 232); };
    }

    public static void Secondary(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
        b.BackColor = Surface;
        b.ForeColor = Text;
        b.FlatAppearance.MouseOverBackColor = Canvas;
        b.MinimumSize = new Size(Math.Max(b.MinimumSize.Width, 96), 32);
        b.Cursor = Cursors.Hand;
    }

    /// <summary>White dialog with a title band and a footer for the buttons.</summary>
    public static void Dialog(Form f, string? heading, string? intro, FlowLayoutPanel? buttons)
    {
        f.BackColor = Surface;
        f.Font = UiFont;
        f.ShowIcon = false;
        if (buttons != null)
        {
            buttons.BackColor = Canvas;
            buttons.Padding = new Padding(12, 10, 12, 10);
            foreach (var b in buttons.Controls.OfType<Button>())
                if (b.DialogResult == DialogResult.OK || b == f.AcceptButton) Primary(b); else Secondary(b);
        }
        if (heading == null) return;
        var band = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(18, 14, 18, intro == null ? 8 : 12), BackColor = Surface };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        flow.Controls.Add(new Label { Text = heading, Font = Title, ForeColor = Text, AutoSize = true, Margin = new Padding(0, 0, 0, 4) });
        if (intro != null) flow.Controls.Add(new Label { Text = intro, ForeColor = Muted, AutoSize = true, MaximumSize = new Size(Math.Max(420, f.MinimumSize.Width - 50), 0), Margin = new Padding(0) });
        band.Controls.Add(flow);
        f.Controls.Add(band);
    }

    // ===================================================== icons (Windows' own icon font)

    private static readonly string IconFontName =
        new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }.FirstOrDefault(n => new FontFamily(n).Name == n) ?? "Segoe UI Symbol";
    private static readonly Dictionary<(string, int, int), Bitmap> GlyphCache = new();

    public static Bitmap Glyph(string glyph, int size, Color color)
    {
        var key = (glyph, size, color.ToArgb());
        if (GlyphCache.TryGetValue(key, out var bmp)) return bmp;
        bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        using (var f = new Font(IconFontName, size * 0.72f, GraphicsUnit.Pixel))
        using (var b = new SolidBrush(color))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(glyph, f, b, new RectangleF(0, 1, size, size), sf);
        }
        GlyphCache[key] = bmp;
        return bmp;
    }

    public static class Icons
    {
        public const string Apply = "", Undo = "", Discard = "", Refresh = "";
        public const string Resize = "", Add = "", Delete = "", Format = "", Merge = "", Split = "";
        public const string Migrate = "", Clone = "", Recover = "", Health = "", Disk = "";
        public const string Letter = "", Label = "", Hide = "", Settings = "", Info = "", Search = "";
        public const string Convert = "", Wipe = "", Speed = "", Check = "", Folder = "", Lock = "";
        public const string Power = "", Align = "", Star = "", Warning = "";
    }

    /// <summary>An icon for an action, chosen from its text.</summary>
    public static string IconFor(string text)
    {
        string t = text.ToLowerInvariant();
        (string Key, string Icon)[] map =
        {
            ("resize", Icons.Resize), ("merge", Icons.Merge), ("add to", Icons.Merge), ("split", Icons.Split), ("allocate", Icons.Merge),
            ("clone", Icons.Clone), ("migrate", Icons.Migrate), ("create", Icons.Add), ("initialize", Icons.Add),
            ("delete", Icons.Delete), ("wipe free", Icons.Wipe), ("wipe", Icons.Wipe), ("format", Icons.Format),
            ("drive letter", Icons.Letter), ("label", Icons.Label), ("hide", Icons.Hide), ("unhide", Icons.Hide), ("active", Icons.Star),
            ("type", Icons.Settings), ("serial", Icons.Label), ("align", Icons.Align), ("convert", Icons.Convert),
            ("check", Icons.Check), ("optimize", Icons.Speed), ("surface", Icons.Search), ("speed", Icons.Speed),
            ("explore", Icons.Folder), ("properties", Icons.Info), ("lost", Icons.Recover), ("health", Icons.Health),
            ("online", Icons.Power), ("offline", Icons.Power), ("read-only", Icons.Lock), ("detach", Icons.Disk),
        };
        foreach (var (k, i) in map) if (t.Contains(k)) return i;
        return Icons.Disk;
    }
}

/// <summary>Flat look for menus, the toolbar and the status bar. Items tagged "primary" are drawn as filled accent buttons.</summary>
internal sealed class FlatRenderer : ToolStripProfessionalRenderer
{
    public FlatRenderer() : base(new FlatColors()) { RoundedEdges = false; }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is ToolStripDropDown) { base.OnRenderToolStripBackground(e); return; }
        using var b = new SolidBrush(e.ToolStrip is StatusStrip ? Theme.Canvas : Theme.Surface);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is ToolStripDropDown) { using var p0 = new Pen(Theme.Border); e.Graphics.DrawRectangle(p0, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1); return; }
        using var p = new Pen(Theme.Border);
        if (e.ToolStrip is StatusStrip) e.Graphics.DrawLine(p, 0, 0, e.ToolStrip.Width, 0);
        else if (e.ToolStrip is not MenuStrip) e.Graphics.DrawLine(p, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1, 2, e.Item.Width - 3, e.Item.Height - 5);
        if (Equals(e.Item.Tag, "primary"))
        {
            var c = !e.Item.Enabled ? Color.FromArgb(226, 232, 232) : e.Item.Pressed ? Theme.AccentDark : e.Item.Selected ? Color.FromArgb(0, 104, 96) : Theme.Accent;
            Theme.FillRound(g, c, r, 5);
        }
        else if (e.Item.Enabled && (e.Item.Selected || e.Item.Pressed))
            Theme.FillRound(g, e.Item.Pressed ? Color.FromArgb(205, 234, 231) : Theme.AccentLight, r, 5);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        if (Equals(e.Item.Tag, "primary")) e.TextColor = e.Item.Enabled ? Color.White : Theme.Faint;
        else if (!e.Item.Enabled) e.TextColor = Theme.Faint;
        else if (e.Item is ToolStripStatusLabel { IsLink: true }) e.TextColor = Theme.Accent;
        else e.TextColor = Theme.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.Item.IsOnDropDown ? new RectangleF(3, 0, e.Item.Width - 5, e.Item.Height - 1) : new RectangleF(0, 1, e.Item.Width - 1, e.Item.Height - 2);
        Theme.FillRound(g, Theme.AccentLight, r, 4);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var p = new Pen(Theme.Border);
        if (e.Vertical) e.Graphics.DrawLine(p, e.Item.Width / 2, 8, e.Item.Width / 2, e.Item.Height - 8);
        else e.Graphics.DrawLine(p, 28, e.Item.Height / 2, e.Item.Width - 4, e.Item.Height / 2);
    }

    private sealed class FlatColors : ProfessionalColorTable
    {
        public override Color MenuBorder => Theme.Border;
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color MenuItemSelected => Theme.AccentLight;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemPressedGradientBegin => Theme.Surface;
        public override Color MenuItemPressedGradientEnd => Theme.Surface;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Surface;
    }
}

/// <summary>A flat sidebar button: icon and text, highlighted on hover.</summary>
internal sealed class ActionButton : Control
{
    private bool _hover;
    public string Glyph { get; set; } = Theme.Icons.Disk;
    public bool Danger { get; set; }

    public ActionButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true;
        Height = 30;
        Cursor = Cursors.Hand;
        Font = Theme.UiFont;
        Margin = new Padding(0);
        AccessibleRole = AccessibleRole.PushButton;
    }

    public void PerformClick() { if (Enabled) OnClick(EventArgs.Empty); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Enter or Keys.Space) { e.Handled = true; PerformClick(); }
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override AccessibleObject CreateAccessibilityInstance() => new ActionAccessible(this);

    private sealed class ActionAccessible(ActionButton owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override string DefaultAction => "Press";
        public override void DoDefaultAction() => owner.PerformClick();
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if ((_hover || Focused) && Enabled) Theme.FillRound(g, Theme.AccentLight, new RectangleF(2, 1, Width - 5, Height - 3), 5);
        if (Focused && ShowFocusCues) Theme.DrawRound(g, Theme.Accent, 1, new RectangleF(2, 1, Width - 5, Height - 3), 5);
        var color = !Enabled ? Theme.Faint : Danger ? Theme.Danger : Theme.Accent;
        g.DrawImage(Theme.Glyph(Glyph, 16, color), 12, (Height - 16) / 2);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(38, 0, Width - 42, Height), Enabled ? Theme.Text : Theme.Faint,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }
}

/// <summary>Summary of the selected disk, partition or free space, shown at the top of the sidebar.</summary>
internal sealed class InfoCard : Control
{
    public string Heading { get; set; } = "Nothing selected";
    public string Line1 { get; set; } = "Click a disk, a partition or unallocated space.";
    public string Line2 { get; set; } = "";
    public double Usage { get; set; } = -1;
    public Color Swatch { get; set; } = Theme.Faint;
    public string Glyph { get; set; } = Theme.Icons.Disk;

    public InfoCard()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 104;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var card = new RectangleF(10, 10, Width - 21, Height - 15);
        Theme.FillRound(g, Theme.AccentSoft, card, 8);
        Theme.DrawRound(g, Theme.Border, 1, card, 8);
        Theme.FillRound(g, Theme.Tint(Swatch, 0.18), new RectangleF(20, 20, 32, 32), 7);
        g.DrawImage(Theme.Glyph(Glyph, 20, Swatch), 26, 26);
        int tx = 62, tw = Width - tx - 18;
        TextRenderer.DrawText(g, Heading, Theme.UiBold, new Rectangle(tx, 18, tw, 20), Theme.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(g, Line1, Theme.Small, new Rectangle(tx, 37, tw, 18), Theme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        if (Usage >= 0)
        {
            Theme.UsageBar(g, new Rectangle(20, 64, Width - 40, 6), Usage, Swatch);
            TextRenderer.DrawText(g, Line2, Theme.Small, new Rectangle(20, 74, Width - 40, 18), Theme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
        else
            TextRenderer.DrawText(g, Line2, Theme.Small, new Rectangle(20, 62, Width - 40, 30), Theme.Muted, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
    }
}
