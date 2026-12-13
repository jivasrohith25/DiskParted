using System.Drawing.Drawing2D;
using DiskParted.Core;

namespace DiskParted.App;

/// <summary>What the user clicked: a disk (Seg == null) or a partition / unallocated space on it.</summary>
internal sealed record Selection(int Disk, Seg? Seg)
{
    public PartModel? Part => Seg?.Part;
    public bool IsFree => Seg is { IsFree: true };
    public bool IsDisk => Seg == null;
}

/// <summary>All disks stacked vertically, each drawn as a card holding a bar of partitions and unallocated space.</summary>
internal sealed class DiskMap : ScrollableControl
{
    private const int CardHeight = 104, LabelWidth = 168, Gap = 12, MinSeg = 70, Pad = 12;
    private List<DiskModel> _disks = new();
    private readonly List<(Rectangle Rect, Selection Sel)> _hits = new();
    private Selection? _selected;
    private Selection? _hover;
    private readonly ToolTip _tip = new() { InitialDelay = 500, ReshowDelay = 200 };

    public event EventHandler? SelectionChanged;
    public event EventHandler<MouseEventArgs>? ContextRequested;
    public event EventHandler? Activated;

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Selection? Selected
    {
        get => _selected;
        set { _selected = value; Invalidate(); SelectionChanged?.Invoke(this, EventArgs.Empty); }
    }

    public DiskMap()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        AutoScroll = true;
        BackColor = Theme.Canvas;
    }

    public void SetDisks(List<DiskModel> disks)
    {
        _disks = disks;
        AutoScrollMinSize = new Size(0, disks.Count * (CardHeight + Gap) + Gap);
        Invalidate();
    }

    private Selection? HitTest(Point client)
    {
        var p = new Point(client.X - AutoScrollPosition.X, client.Y - AutoScrollPosition.Y);
        // Segments are added after their disk label, so search from the end to prefer the most specific hit.
        for (int i = _hits.Count - 1; i >= 0; i--) if (_hits[i].Rect.Contains(p)) return _hits[i].Sel;
        return null;
    }

    private static bool Same(Selection? a, Selection? b) =>
        a != null && b != null && a.Disk == b.Disk && (a.Seg == null) == (b.Seg == null) &&
        (a.Seg == null || (a.Seg.Offset == b.Seg!.Offset && a.Seg.Size == b.Seg.Size && a.IsFree == b.IsFree));

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (HitTest(e.Location) is not { } sel) return;
        Selected = sel;
        if (e.Button == MouseButtons.Right) ContextRequested?.Invoke(this, e);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && HitTest(e.Location) != null) Activated?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var h = HitTest(e.Location);
        if (Same(h, _hover) || (h == null && _hover == null)) return;
        _hover = h;
        Cursor = h != null ? Cursors.Hand : Cursors.Default;
        _tip.SetToolTip(this, h == null ? "" : TipText(h));
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover == null) return;
        _hover = null;
        Invalidate();
    }

    private string TipText(Selection s)
    {
        var d = _disks.FirstOrDefault(x => x.Number == s.Disk);
        if (d == null) return "";
        if (s.IsDisk) return $"Disk {d.Number}: {d.Name}\n{Format.Size(d.Size)}, {d.Style}";
        if (s.IsFree) return $"Unallocated: {Format.Size(s.Seg!.Size)}";
        var p = s.Part!;
        return $"{p.Name}\n{Format.Size(p.Size)} {p.FileSystemText}  ·  {p.Kind}" + (p.Used >= 0 ? $"\n{Format.Size(p.Used)} used, {Format.Size(p.Free)} free" : "");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _hits.Clear();
        int y = Gap;
        int width = ClientSize.Width - Gap * 2;
        foreach (var d in _disks)
        {
            DrawDisk(g, d, new Rectangle(Gap, y, width, CardHeight));
            y += CardHeight + Gap;
        }
        if (_disks.Count == 0)
            TextRenderer.DrawText(g, "Reading disks ...", Theme.UiFont, new Point(24, 24), Theme.Muted);
    }

    private void DrawDisk(Graphics g, DiskModel d, Rectangle card)
    {
        bool diskSel = _selected is { IsDisk: true } s0 && s0.Disk == d.Number;
        bool diskHover = _hover is { IsDisk: true } h0 && h0.Disk == d.Number;
        Theme.FillRound(g, Theme.Surface, card, 10);
        Theme.DrawRound(g, diskSel ? Theme.Accent : Theme.Border, diskSel ? 2 : 1, card, 10);

        // Disk label
        var lr = new Rectangle(card.X + 4, card.Y + 4, LabelWidth - 4, card.Height - 8);
        if (diskSel || diskHover) Theme.FillRound(g, diskSel ? Theme.AccentLight : Theme.AccentSoft, lr, 8);
        g.DrawImage(Theme.Glyph(Theme.Icons.Disk, 22, d.IsOffline ? Theme.Faint : Theme.Accent), lr.X + 10, lr.Y + 10);
        TextRenderer.DrawText(g, $"Disk {d.Number}", Theme.Heading, new Rectangle(lr.X + 38, lr.Y + 8, lr.Width - 40, 24), Theme.Text, TextFormatFlags.EndEllipsis);
        string media = d.MediaType is "SSD" or "HDD" ? d.MediaType : d.IsVirtual ? "Virtual" : d.BusType ?? "";
        string kind = string.Join("  ·  ", new[] { d.IsRaw ? "Not initialized" : d.Style, media }.Where(x => !string.IsNullOrEmpty(x)));
        TextRenderer.DrawText(g, kind, Theme.Small, new Rectangle(lr.X + 10, lr.Y + 40, lr.Width - 12, 18), Theme.Muted, TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, Format.Size(d.Size), Theme.SmallBold, new Rectangle(lr.X + 10, lr.Y + 58, lr.Width - 12, 18), Theme.Text, TextFormatFlags.EndEllipsis);
        string state = d.IsOffline ? "OFFLINE" : d.IsReadOnly ? "READ-ONLY" : "";
        if (state != "") TextRenderer.DrawText(g, state, Theme.Caps, new Rectangle(lr.X + 10, lr.Y + 76, lr.Width - 12, 16), Theme.Danger, TextFormatFlags.EndEllipsis);
        _hits.Add((card, new Selection(d.Number, null)));

        // Segments
        var segs = d.Segments();
        var area = new Rectangle(card.X + LabelWidth + 4, card.Y + Pad, card.Width - LabelWidth - 4 - Pad, card.Height - Pad * 2);
        if (segs.Count == 0)
        {
            TextRenderer.DrawText(g, d.IsRaw ? "Not initialized. Select the disk and choose Initialize." : "No partitions.", Theme.UiFont, area, Theme.Muted, TextFormatFlags.VerticalCenter);
            return;
        }
        const int segGap = 6;
        int spare = Math.Max(0, area.Width - MinSeg * segs.Count - segGap * (segs.Count - 1));
        double total = segs.Sum(s => (double)s.Size);
        int x = area.X;
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            int sw = i == segs.Count - 1 ? area.Right - x : MinSeg + (int)(spare * (s.Size / total));
            var r = new Rectangle(x, area.Y, Math.Max(sw, 12), area.Height);
            DrawSegment(g, d, s, r);
            _hits.Add((r, new Selection(d.Number, s)));
            x += sw + segGap;
        }
    }

    private void DrawSegment(Graphics g, DiskModel d, Seg s, Rectangle r)
    {
        var me = new Selection(d.Number, s);
        bool sel = Same(_selected, me), hover = Same(_hover, me);
        const float rad = 7;
        if (s.IsFree)
        {
            using (var path = Theme.Round(r, rad))
            using (var hb = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(232, 234, 238), sel ? Theme.AccentSoft : Color.FromArgb(250, 250, 251)))
                g.FillPath(hb, path);
            using (var path = Theme.Round(r, rad))
            using (var pen = new Pen(sel ? Theme.Accent : hover ? Theme.Faint : Color.FromArgb(209, 213, 219), sel ? 2 : 1) { DashStyle = sel ? DashStyle.Solid : DashStyle.Dash })
                g.DrawPath(pen, path);
            TextRenderer.DrawText(g, $"Unallocated\n{Format.Size(s.Size)}", Theme.Small, Rectangle.Inflate(r, -8, -8), Theme.Muted, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            return;
        }

        var p = s.Part!;
        var color = Theme.KindColor(p);
        Theme.FillRound(g, sel ? Theme.Tint(color, 0.16) : hover ? Theme.Tint(color, 0.11) : Theme.Tint(color, 0.07), r, rad);
        // Used space fills from the left, like Explorer's drive bars.
        if (p.Used >= 0 && p.Size > 0)
        {
            double used = Math.Clamp((double)p.Used / p.Size, 0, 1);
            var state = g.Save();
            using (var clip = Theme.Round(r, rad)) g.SetClip(clip);
            using (var ub = new SolidBrush(Theme.Tint(color, sel ? 0.28 : 0.2))) g.FillRectangle(ub, r.X, r.Bottom - 5, (int)(r.Width * used), 5);
            g.Restore(state);
        }
        // colored top edge
        var top = g.Save();
        using (var clip = Theme.Round(r, rad)) g.SetClip(clip);
        using (var cb = new SolidBrush(color)) g.FillRectangle(cb, r.X, r.Y, r.Width, 4);
        g.Restore(top);

        string flags = (p.IsBoot ? "Windows  " : "") + (p.IsSystem ? "Boot  " : "") + (p.IsActive ? "Active  " : "") + (p.IsHidden ? "Hidden" : "");
        var tr = new Rectangle(r.X + 8, r.Y + 9, r.Width - 12, r.Height - 16);
        TextRenderer.DrawText(g, p.Name, Theme.SmallBold, new Rectangle(tr.X, tr.Y, tr.Width, 17), Theme.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(g, $"{Format.Size(p.Size)} {p.FileSystemText}".Trim(), Theme.Small, new Rectangle(tr.X, tr.Y + 17, tr.Width, 16), Theme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        string third = p.Used >= 0 ? $"{Format.Size(p.Free)} free" : "";
        if (third != "") TextRenderer.DrawText(g, third, Theme.Small, new Rectangle(tr.X, tr.Y + 33, tr.Width, 16), Theme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        if (flags != "" && r.Height > 70) TextRenderer.DrawText(g, flags.Trim().ToUpperInvariant(), Theme.Caps, new Rectangle(tr.X, tr.Y + (third != "" ? 49 : 33), tr.Width, 14), color, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

        if (p.Changed)
        {
            using var path = Theme.Round(Rectangle.Inflate(r, -1, -1), rad);
            using var pen = new Pen(Theme.Pending, 2) { DashStyle = DashStyle.Dash };
            g.DrawPath(pen, path);
        }
        if (sel) Theme.DrawRound(g, Theme.Accent, 2, Rectangle.Inflate(r, 1, 1), rad + 1);
        else if (hover) Theme.DrawRound(g, Theme.Tint(color, 0.6), 1, r, rad);
    }
}
