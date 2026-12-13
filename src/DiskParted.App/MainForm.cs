using System.Diagnostics;
using DiskParted.Core;

namespace DiskParted.App;

internal sealed partial class MainForm : Form
{
    public const string AppName = "DiskParted";

    private readonly MenuStrip _menu = new() { Padding = new Padding(6, 3, 0, 1), BackColor = Theme.Surface };
    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(22, 22), Padding = new Padding(8, 4, 8, 4), BackColor = Theme.Surface };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, BorderStyle = BorderStyle.None, OwnerDraw = true, BackColor = Theme.Surface };
    private readonly DiskMap _map = new() { Dock = DockStyle.Fill };
    private readonly InfoCard _card = new() { Dock = DockStyle.Top };
    private readonly FlowLayoutPanel _actions = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(8, 4, 4, 8), BackColor = Theme.Surface };
    private readonly ListBox _pending = new() { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawVariable, BackColor = Theme.Surface };
    private readonly Label _pendingEmpty = new() { Dock = DockStyle.Fill, Text = "No changes yet.\nChanges you make are listed here and only carried out when you click Apply.", ForeColor = Theme.Muted, Padding = new Padding(14, 6, 10, 0), BackColor = Theme.Surface };
    private readonly Label _pendingTitle = new() { Dock = DockStyle.Top, Height = 34, Text = "PENDING CHANGES", Font = Theme.Caps, ForeColor = Theme.Muted, Padding = new Padding(14, 12, 0, 0), BackColor = Theme.Surface };
    private readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = Theme.MonoFont, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, ForeColor = Theme.Text };
    private readonly Panel _logPanel = new() { Dock = DockStyle.Bottom, Height = 150, Visible = false, BackColor = Theme.Surface, Padding = new Padding(12, 6, 12, 6) };
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft, Text = "Reading disks ...", ForeColor = Theme.Muted };
    private readonly ToolStripStatusLabel _logToggle = new() { IsLink = true, LinkBehavior = LinkBehavior.HoverUnderline, Text = "Show log", ActiveLinkColor = Theme.Accent, LinkColor = Theme.Accent };
    private ToolStripButton _applyBtn = null!, _undoBtn = null!, _discardBtn = null!;

    private StorageSnapshot _snap = new();
    private World _base = new();
    private World _world = new();
    private readonly List<PendingOp> _ops = new();
    private bool _syncing;

    public MainForm(string? selectLetter = null)
    {
        Text = AppName;
        Font = Theme.UiFont;
        BackColor = Theme.Canvas;
        Width = 1320; Height = 880;
        MinimumSize = new Size(1040, 660);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = (Environment.ProcessPath is { } exe ? Icon.ExtractAssociatedIcon(exe) : null) ?? AppIcon.Create();
        var renderer = new FlatRenderer();
        _menu.Renderer = _tools.Renderer = renderer;

        foreach (var (name, w) in new[] { ("Partition", 240), ("File system", 100), ("Capacity", 95), ("Used", 165), ("Free", 95), ("Type", 150), ("Status", 220) })
            _list.Columns.Add(name, w);
        _list.SmallImageList = new ImageList { ImageSize = new Size(1, 30) };   // sets the row height
        typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(_list, true);
        _list.DrawColumnHeader += DrawListHeader;
        _list.DrawItem += (_, e) => e.DrawDefault = false;
        _list.DrawSubItem += DrawListCell;

        _pending.MeasureItem += MeasurePending;
        _pending.DrawItem += DrawPending;

        BuildMenus();
        BuildToolbar();

        // Sidebar: selection card, actions, then pending changes.
        var sideSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = Theme.Border, SplitterWidth = 1, FixedPanel = FixedPanel.Panel2 };
        sideSplit.Panel1.BackColor = sideSplit.Panel2.BackColor = Theme.Surface;
        sideSplit.Panel1.Controls.Add(_actions);
        sideSplit.Panel1.Controls.Add(_card);
        sideSplit.Panel2.Controls.Add(_pending);
        sideSplit.Panel2.Controls.Add(_pendingEmpty);
        sideSplit.Panel2.Controls.Add(_pendingTitle);

        // Content: partition table on top, disk map below, optional log.
        var listCard = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(10, 6, 10, 4) };
        listCard.Controls.Add(_list);
        var content = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = Theme.Border, SplitterWidth = 1 };
        content.Panel1.Controls.Add(listCard);
        content.Panel2.Controls.Add(_map);

        _logPanel.Controls.Add(_log);
        _logPanel.Controls.Add(new Label { Dock = DockStyle.Top, Height = 22, Text = "LOG", Font = Theme.Caps, ForeColor = Theme.Muted });
        var logBorder = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Theme.Border, Visible = false };

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(content);
        right.Controls.Add(logBorder);
        right.Controls.Add(_logPanel);

        var main = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, BackColor = Theme.Border, SplitterWidth = 1 };
        main.Panel1.BackColor = Theme.Surface;
        main.Panel1.Controls.Add(sideSplit);
        main.Panel2.Controls.Add(right);

        var status = new StatusStrip { Renderer = renderer, SizingGrip = false, Padding = new Padding(10, 2, 10, 2) };
        status.Items.Add(_status);
        status.Items.Add(_logToggle);
        _logToggle.Click += (_, _) =>
        {
            _logPanel.Visible = logBorder.Visible = !_logPanel.Visible;
            _logToggle.Text = _logPanel.Visible ? "Hide log" : "Show log";
        };

        Controls.Add(main);
        Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border });
        Controls.Add(_tools);
        Controls.Add(_menu);
        Controls.Add(status);
        MainMenuStrip = _menu;

        Load += (_, _) =>
        {
            main.SplitterDistance = 272;
            sideSplit.SplitterDistance = Math.Max(240, sideSplit.Height - 190);
            content.SplitterDistance = (int)(content.Height * 0.46);
        };
        _map.SelectionChanged += (_, _) => { if (!_syncing) SyncListFromMap(); UpdateActions(); };
        _map.ContextRequested += (_, e) => ShowContextMenu(_map, e.Location);
        _map.Activated += (_, _) => DefaultAction();
        _list.SelectedIndexChanged += (_, _) => { if (!_syncing) SyncMapFromList(); };
        _list.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) ShowContextMenu(_list, e.Location); };
        _list.DoubleClick += (_, _) => DefaultAction();
        _list.Resize += (_, _) => FitColumns();
        _pending.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) UndoLast(); };
        _pending.Resize += (_, _) => _pending.Invalidate();
        _actions.SizeChanged += (_, _) =>
        {
            int w = ActionWidth();
            foreach (Control c in _actions.Controls) c.Width = w;
        };
        FormClosing += (_, e) =>
        {
            if (_ops.Count > 0 && MessageBox.Show(this, $"{_ops.Count} pending change(s) have not been applied. Exit anyway?", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                e.Cancel = true;
        };
        Shown += async (_, _) =>
        {
            await RefreshAsync();
            if (selectLetter != null && _world.Disks.SelectMany(d => d.Segments().Select(s => (d, s))).FirstOrDefault(t => t.s.Part?.Letter == selectLetter) is { d: not null } hit)
                _map.Selected = new Selection(hit.d.Number, hit.s);
            OfferResume();
        };
    }

    // ===================================================== drawing: partition table and pending list

    private void FitColumns()
    {
        if (_list.Columns.Count < 7) return;
        int fixedW = 0;
        for (int i = 0; i < 6; i++) fixedW += _list.Columns[i].Width;
        _list.Columns[6].Width = Math.Max(140, _list.ClientSize.Width - fixedW - 2);
    }

    private void DrawListHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        var g = e.Graphics;
        using (var b = new SolidBrush(Theme.Surface)) g.FillRectangle(b, e.Bounds);
        using (var p = new Pen(Theme.Border)) g.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        TextRenderer.DrawText(g, e.Header!.Text.ToUpperInvariant(), Theme.Caps, Rectangle.Inflate(e.Bounds, -8, 0), Theme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }

    private void DrawListCell(object? sender, DrawListViewSubItemEventArgs e)
    {
        var g = e.Graphics;
        var item = e.Item!;
        var r = e.Bounds;
        var sel = (Selection)item.Tag!;
        var part = sel.Part;
        bool selected = item.Selected;
        using (var b = new SolidBrush(selected ? Theme.AccentLight : Theme.Surface)) g.FillRectangle(b, r);
        if (selected && e.ColumnIndex == 0) using (var ab = new SolidBrush(Theme.Accent)) g.FillRectangle(ab, r.X, r.Y + 5, 3, r.Height - 10);
        var color = sel.IsFree ? Theme.Muted : part!.Changed ? Theme.Pending : Theme.Text;
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        switch (e.ColumnIndex)
        {
            case 0:
            {
                var sw = sel.IsFree ? Theme.Faint : Theme.KindColor(part!);
                var dot = new Rectangle(r.X + 12, r.Y + r.Height / 2 - 5, 10, 10);
                if (sel.IsFree) Theme.DrawRound(g, sw, 1.5f, dot, 3);
                else Theme.FillRound(g, sw, dot, 3);
                TextRenderer.DrawText(g, e.SubItem!.Text, sel.IsFree ? Theme.UiFont : Theme.UiBold, new Rectangle(r.X + 30, r.Y, r.Width - 32, r.Height), color, flags);
                break;
            }
            case 3 when part is { Used: >= 0 } && part.Size > 0:
            {
                double f = (double)part.Used / part.Size;
                Theme.UsageBar(g, new Rectangle(r.X + 8, r.Y + r.Height / 2 - 3, 64, 6), f, Theme.KindColor(part));
                TextRenderer.DrawText(g, e.SubItem!.Text, Theme.UiFont, new Rectangle(r.X + 80, r.Y, r.Width - 82, r.Height), color, flags);
                break;
            }
            default:
                TextRenderer.DrawText(g, e.SubItem!.Text, Theme.UiFont, Rectangle.Inflate(r, -8, 0), e.ColumnIndex == 6 && !selected && part is { Changed: false } ? Theme.Muted : color, flags);
                break;
        }
        using (var p = new Pen(Color.FromArgb(240, 242, 245))) g.DrawLine(p, r.Left, r.Bottom - 1, r.Right, r.Bottom - 1);
    }

    private void MeasurePending(object? sender, MeasureItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _pending.Items.Count) return;
        var size = TextRenderer.MeasureText(_pending.Items[e.Index]!.ToString(), Theme.UiFont, new Size(Math.Max(60, _pending.ClientSize.Width - 52), 0), TextFormatFlags.WordBreak);
        e.ItemHeight = Math.Min(255, Math.Max(32, size.Height + 14));
    }

    private void DrawPending(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        var g = e.Graphics;
        var r = e.Bounds;
        bool sel = (e.State & DrawItemState.Selected) != 0;
        using (var b = new SolidBrush(sel ? Theme.AccentLight : Theme.Surface)) g.FillRectangle(b, r);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var badge = new Rectangle(r.X + 12, r.Y + 7, 20, 20);
        using (var bb = new SolidBrush(Theme.Pending)) g.FillEllipse(bb, badge);
        TextRenderer.DrawText(g, (e.Index + 1).ToString(), Theme.SmallBold, badge, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, _pending.Items[e.Index]!.ToString(), Theme.UiFont, new Rectangle(r.X + 40, r.Y + 7, r.Width - 50, r.Height - 10), Theme.Text, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
    }

    // ===================================================== state

    private void Log(string line)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(line)); return; }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }

    private async Task RefreshAsync()
    {
        _status.Text = "Reading disks ...";
        UseWaitCursor = true;
        try
        {
            var snap = await Task.Run(StorageSnapshot.Query);
            _snap = snap;
            _base = World.FromSnapshot(snap);
            Recompute();
            _status.Text = $"{_base.Disks.Count} disk(s)  ·  Nothing is written to a disk until you click Apply.";
        }
        catch (Exception ex)
        {
            Log("Could not read the disks: " + ex.Message);
            _status.Text = "Could not read the disks. " + ex.Message;
        }
        finally { UseWaitCursor = false; }
    }

    private void Recompute()
    {
        var keep = _map.Selected;
        var (w, failedAt, err) = Executor.Simulate(_base, _ops);
        if (err != null)
        {
            Log($"Pending operation {failedAt + 1} no longer fits the disks and was removed along with the ones after it: {err}");
            _ops.RemoveRange(failedAt, _ops.Count - failedAt);
            (w, _, _) = Executor.Simulate(_base, _ops);
        }
        _world = w;

        _pending.Items.Clear();
        foreach (var op in _ops) _pending.Items.Add(op.Title);
        _pendingEmpty.Visible = _ops.Count == 0;
        _pending.Visible = _ops.Count > 0;
        _pendingTitle.Text = _ops.Count > 0 ? $"PENDING CHANGES  ({_ops.Count})" : "PENDING CHANGES";
        _applyBtn.Enabled = _undoBtn.Enabled = _discardBtn.Enabled = _ops.Count > 0;
        _applyBtn.Text = _ops.Count > 0 ? $"Apply {_ops.Count} change{(_ops.Count == 1 ? "" : "s")}" : "Apply";

        FillList();
        _map.SetDisks(_world.Disks);
        // keep the selection on the same thing if it still exists
        Selection? sel = null;
        if (keep != null && _world.Disks.FirstOrDefault(d => d.Number == keep.Disk) is { } dk)
        {
            if (keep.IsDisk) sel = keep;
            else
            {
                var segs = dk.Segments();
                var match = segs.FirstOrDefault(s => s.Offset == keep.Seg!.Offset && s.IsFree == keep.IsFree)
                            ?? segs.FirstOrDefault(s => keep.Seg!.Offset >= s.Offset && keep.Seg.Offset < s.End);
                sel = match != null ? new Selection(dk.Number, match) : new Selection(dk.Number, null);
            }
        }
        _syncing = true;
        _map.Selected = sel;
        _syncing = false;
        SyncListFromMap();
        UpdateActions();
    }

    private void FillList()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Groups.Clear();
        foreach (var d in _world.Disks)
        {
            string media = d.MediaType is "SSD" or "HDD" ? d.MediaType : d.IsVirtual ? "Virtual" : d.BusType ?? "";
            var g = new ListViewGroup($"Disk {d.Number}  ·  {d.Name}  ·  {Format.Size(d.Size)}  ·  {(d.IsRaw ? "not initialized" : d.Style)}{(media != "" ? "  ·  " + media : "")}{(d.IsOffline ? "  ·  OFFLINE" : "")}");
            _list.Groups.Add(g);
            foreach (var s in d.Segments())
            {
                ListViewItem item;
                if (s.IsFree)
                    item = new ListViewItem(new[] { "Unallocated", "", Format.Size(s.Size), "", "", "", "" }, g);
                else
                {
                    var p = s.Part!;
                    var flags = new List<string>();
                    if (p.IsBoot) flags.Add("Windows");
                    if (p.IsSystem) flags.Add("boot");
                    if (p.IsActive) flags.Add("active");
                    if (p.IsHidden) flags.Add("hidden");
                    if (p.HasPageFile) flags.Add("page file");
                    if (p.Changed) flags.Add("pending change");
                    if (p.Offset % Units.MiB != 0) flags.Add("not 1 MB aligned");
                    item = new ListViewItem(new[]
                    {
                        p.Name, p.FileSystemText, Format.Size(p.Size),
                        p.Used >= 0 ? Format.Size(p.Used) : "", p.Used >= 0 ? Format.Size(p.Free) : "",
                        p.Kind, string.Join(", ", flags),
                    }, g);
                }
                item.Tag = new Selection(d.Number, s);
                _list.Items.Add(item);
            }
        }
        _list.EndUpdate();
        FitColumns();
    }

    private void SyncListFromMap()
    {
        _syncing = true;
        var sel = _map.Selected;
        foreach (ListViewItem it in _list.Items)
        {
            var s = (Selection)it.Tag!;
            bool on = sel is { Seg: not null } && s.Disk == sel.Disk && s.Seg!.Offset == sel.Seg.Offset && s.IsFree == sel.IsFree;
            it.Selected = on;
            if (on) it.EnsureVisible();
        }
        _syncing = false;
    }

    private void SyncMapFromList()
    {
        _syncing = true;
        if (_list.SelectedItems.Count > 0) _map.Selected = (Selection)_list.SelectedItems[0].Tag!;
        _syncing = false;
        UpdateActions();
    }

    private DiskModel? SelDisk => _map.Selected is { } s ? _world.Disks.FirstOrDefault(d => d.Number == s.Disk) : null;
    private PartModel? SelPart => _map.Selected?.Part;
    private Seg? SelFree => _map.Selected is { IsFree: true } s ? s.Seg : null;

    /// <summary>Checks an operation against the preview and queues it.</summary>
    private bool AddOp(PendingOp op)
    {
        try
        {
            op.Apply(_world.Clone());
        }
        catch (OpException ex)
        {
            MessageBox.Show(this, ex.Message, "Cannot do that", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        _ops.Add(op);
        Log("Queued: " + op.Title);
        Recompute();
        return true;
    }

    private string? TryOps(params PendingOp[] ops)
    {
        var w = _world.Clone();
        try { foreach (var o in ops) o.Apply(w); return null; }
        catch (OpException ex) { return ex.Message; }
    }

    private void UndoLast()
    {
        if (_ops.Count == 0) return;
        Log("Undone: " + _ops[^1].Title);
        _ops.RemoveAt(_ops.Count - 1);
        Recompute();
    }

    private void DiscardAll()
    {
        if (_ops.Count == 0) return;
        if (MessageBox.Show(this, $"Discard all {_ops.Count} pending operations?", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _ops.Clear();
        Log("All pending operations discarded.");
        Recompute();
    }

    private async void Apply()
    {
        if (_ops.Count == 0) return;
        if (MoveEngine.Pending() != null) { MessageBox.Show(this, "An earlier partition move is unfinished. Resume it first (Tools > Resume unfinished move).", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        using (var c = new ConfirmApplyDialog(_ops)) if (c.ShowDialog(this) != DialogResult.OK) return;
        var ops = _ops.ToList();
        var baseWorld = _base;
        bool canCancel = ops.All(o => o is not (MoveResizeOp or MergePartitionsOp or ConvertDiskStyleOp));
        using var dlg = new RunDialog($"Applying {ops.Count} operation(s)", canCancel, Log);
        dlg.Run(this, d =>
        {
            var ctx = new ExecContext { Log = d.Log, Progress = d.Progress, AllowForceDismount = d.AskForceDismount, Cancel = d.Token };
            Executor.Run(baseWorld, ops, ctx, (i, op) => d.Step($"{i + 1} of {ops.Count}: {op.Title}"));
        });
        _ops.Clear();
        await RefreshAsync();
        if (dlg.Error != null) Log("The list was cleared because the disks may be partly changed. Check them and queue the remaining changes again.");
    }

    /// <summary>Runs something right away (not queued) in a progress window.</summary>
    private async Task RunNow(string title, bool canCancel, Action<RunDialog> work, bool refresh = true)
    {
        using var dlg = new RunDialog(title, canCancel, Log);
        dlg.Run(this, work);
        if (refresh) await RefreshAsync();
    }

    private void OfferResume()
    {
        MoveJournal? j;
        try { j = MoveEngine.Pending(); }
        catch (Exception ex) { Log("Could not read the move journal: " + ex.Message); return; }
        if (j == null) return;
        var answer = MessageBox.Show(this,
            $"A move of {j.PartitionLabel} did not finish ({Format.Size(j.CopiedBytes)} of {Format.Size(j.Length)} copied, step {j.Phase}).\n\n" +
            "That drive is unreadable until the move is resumed. Resume now?",
            "Unfinished move", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (answer == DialogResult.Yes) ResumeMove();
        else Log("Unfinished move left as is. Use Tools > Resume unfinished move.");
    }

    private async void ResumeMove()
    {
        var j = MoveEngine.Pending();
        if (j == null) { MessageBox.Show(this, "There is no unfinished move.", AppName); return; }
        await RunNow("Resuming move", false, d => new MoveEngine(d.Log, d.Progress).Resume(j));
    }

    // ===================================================== helpers

    private IEnumerable<string> FreeLetters(string? keep = null)
    {
        var used = _world.Disks.SelectMany(d => d.Parts).Select(p => p.Letter).Where(l => l.Length == 1).ToHashSet();
        foreach (var d in DriveInfo.GetDrives()) used.Add(d.Name[..1].ToUpperInvariant());
        if (keep != null) used.Remove(keep);
        for (char c = 'C'; c <= 'Z'; c++) if (!used.Contains(c.ToString())) yield return c.ToString();
    }

    private static string LetterChoice(string s) => s == "(next free)" ? "*" : s == "(none)" ? "" : s;

    private PartitionInfo? RealPartition(int disk, PartModel p) => p.Changed ? null : _snap.Find(disk, p.Offset);

    private bool Warn(string text) => MessageBox.Show(this, text, AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK;
    private void Info(string text) => MessageBox.Show(this, text, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);

    private bool NeedsApplyFirst(int disk)
    {
        if (_ops.Count == 0 || !_world.Disk(disk).Parts.Any(p => p.Changed)) return false;
        Info("This disk has pending changes. Apply them first, then use this tool.");
        return true;
    }
}
