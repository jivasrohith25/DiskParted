using System.Diagnostics;
using DiskParted.Core;

namespace DiskParted.App;

internal sealed record ActionItem(string Text, Action Run, bool Enabled = true, string? Tip = null)
{
    /// <summary>A section heading: a separator in menus, a caption in the sidebar.</summary>
    public bool IsHeader { get; init; }
    public bool Danger { get; init; }
    public static ActionItem H(string text) => new(text, () => { }) { IsHeader = true };
}

internal sealed partial class MainForm
{
    // ===================================================== menus, toolbar, sidebar

    private void BuildMenus()
    {
        ToolStripMenuItem M(string text, Action? run = null, Keys keys = Keys.None)
        {
            var i = new ToolStripMenuItem(text) { ShortcutKeys = keys };
            if (run != null) i.Click += (_, _) => run();
            return i;
        }

        var file = M("&File");
        file.DropDownItems.AddRange(new ToolStripItem[]
        {
            M("&Refresh", async () => { if (_ops.Count == 0 || Warn("Refreshing keeps the pending list but checks it against the disks again.")) await RefreshAsync(); }, Keys.F5),
            new ToolStripSeparator(),
            M("E&xit", Close),
        });

        var ops = M("&Operations");
        ops.DropDownItems.AddRange(new ToolStripItem[]
        {
            M("&Apply pending operations", Apply, Keys.Control | Keys.Enter),
            M("&Undo last operation", UndoLast, Keys.Control | Keys.Z),
            M("&Discard all operations", DiscardAll),
        });

        var part = M("&Partition");
        part.DropDownOpening += (_, _) => FillMenu(part, PartitionActions().Concat(FreeSpaceActions()).ToList(), "Select a partition or unallocated space first.");
        part.DropDownItems.Add("(none)");

        var disk = M("&Disk");
        disk.DropDownOpening += (_, _) => FillMenu(disk, DiskActions(), "Select a disk first.");
        disk.DropDownItems.Add("(none)");

        var wiz = M("&Wizards");
        wiz.DropDownItems.AddRange(new ToolStripItem[]
        {
            M("&Migrate Windows to another disk ...", () => MigrateOs(null)),
            M("&Clone disk ...", () => CloneDisk(null)),
            M("Clone &partition ...", () => ClonePartition(null)),
            M("&Allocate free space between partitions ...", () => AllocateSpace(null)),
            M("Partition &recovery (find lost partitions) ...", () => RecoverPartitions(null)),
        });

        var tools = M("&Tools");
        tools.DropDownItems.AddRange(new ToolStripItem[]
        {
            M("Disk &health ...", () => Health(SelDisk?.Number)),
            M("Disk &surface test ...", () => SurfaceTest(SelDisk?.Number, null)),
            M("Disk s&peed test ...", () => SpeedTest(null)),
            new ToolStripSeparator(),
            M("&Repair Windows boot files ...", RepairBoot),
            M("Restore a saved &partition table ...", RestoreLayout),
            M("Resume unfinished &move", ResumeMove),
            new ToolStripSeparator(),
            M("Create a practice &virtual disk ...", CreateVhd),
            M("&Attach a virtual disk file ...", AttachVhd),
            M("Open the &log/backup folder", () => Process.Start("explorer.exe", Path.GetDirectoryName(MoveJournal.DefaultPath)!)),
        });

        var help = M("&Help");
        help.DropDownItems.AddRange(new ToolStripItem[]
        {
            M("&Safety notes", ShowSafety),
            M("&About", ShowAbout),
        });

        _menu.Items.AddRange(new ToolStripItem[] { file, ops, part, disk, wiz, tools, help });
    }

    private void FillMenu(ToolStripMenuItem menu, List<ActionItem?> items, string empty)
    {
        menu.DropDownItems.Clear();
        foreach (var a in items)
        {
            if (a == null || a.IsHeader) { if (menu.DropDownItems.Count > 0 && menu.DropDownItems[^1] is not ToolStripSeparator) menu.DropDownItems.Add(new ToolStripSeparator()); continue; }
            var mi = new ToolStripMenuItem(a.Text) { Enabled = a.Enabled, ToolTipText = a.Tip, Image = Theme.Glyph(Theme.IconFor(a.Text), 16, a.Danger ? Theme.Danger : Theme.Accent) };
            mi.Click += (_, _) => a.Run();
            menu.DropDownItems.Add(mi);
        }
        while (menu.DropDownItems.Count > 0 && menu.DropDownItems[^1] is ToolStripSeparator) menu.DropDownItems.RemoveAt(menu.DropDownItems.Count - 1);
        if (menu.DropDownItems.Count == 0) menu.DropDownItems.Add(new ToolStripMenuItem(empty) { Enabled = false });
    }

    private void BuildToolbar()
    {
        ToolStripButton B(string text, string glyph, Action run, string tip)
        {
            var b = new ToolStripButton(text, Theme.Glyph(glyph, 22, Theme.Accent)) { ToolTipText = tip, TextImageRelation = TextImageRelation.ImageAboveText, Padding = new Padding(6, 2, 6, 2), AutoSize = true };
            b.Click += (_, _) => run();
            return b;
        }
        ToolStripButton Need(string text, string glyph, Func<bool> ok, string what, Action run, string tip) =>
            B(text, glyph, () => { if (ok()) run(); else Info($"Select {what} first."); }, tip);

        _applyBtn = new ToolStripButton("Apply", Theme.Glyph(Theme.Icons.Apply, 18, Color.White))
        {
            Tag = "primary", Alignment = ToolStripItemAlignment.Right, TextImageRelation = TextImageRelation.ImageBeforeText,
            Font = Theme.UiBold, Padding = new Padding(14, 10, 16, 10), Margin = new Padding(8, 4, 4, 4), ToolTipText = "Carry out the pending changes (Ctrl+Enter)",
        };
        _applyBtn.Click += (_, _) => Apply();
        _discardBtn = B("Discard", Theme.Icons.Discard, DiscardAll, "Remove all pending changes");
        _discardBtn.Alignment = ToolStripItemAlignment.Right;
        _undoBtn = B("Undo", Theme.Icons.Undo, UndoLast, "Remove the last pending change (Ctrl+Z)");
        _undoBtn.Alignment = ToolStripItemAlignment.Right;

        _tools.Items.AddRange(new ToolStripItem[]
        {
            B("Refresh", Theme.Icons.Refresh, async () => await RefreshAsync(), "Read the disks again (F5)"),
            new ToolStripSeparator(),
            Need("Resize/Move", Theme.Icons.Resize, () => SelPart != null, "a partition", ResizeMove, "Resize or move the selected partition"),
            Need("Create", Theme.Icons.Add, () => SelFree != null, "unallocated space", CreatePartition, "Create a partition in the selected unallocated space"),
            Need("Delete", Theme.Icons.Delete, () => SelPart != null, "a partition", DeletePartition, "Delete the selected partition"),
            Need("Format", Theme.Icons.Format, () => SelPart != null, "a partition", FormatPartition, "Format the selected partition"),
            Need("Merge", Theme.Icons.Merge, () => SelPart != null, "a partition", Merge, "Merge a partition with unallocated space or another partition"),
            Need("Split", Theme.Icons.Split, () => SelPart != null, "a partition", Split, "Split the selected partition in two"),
            new ToolStripSeparator(),
            B("Migrate OS", Theme.Icons.Migrate, () => MigrateOs(null), "Copy Windows to another disk (SSD upgrade)"),
            B("Clone Disk", Theme.Icons.Clone, () => CloneDisk(SelDisk?.Number), "Copy a whole disk"),
            B("Recovery", Theme.Icons.Recover, () => RecoverPartitions(SelDisk?.Number), "Find deleted partitions"),
            B("Health", Theme.Icons.Health, () => Health(SelDisk?.Number), "Disk health and wear"),
            _applyBtn, _discardBtn, _undoBtn,
        });
    }

    private void UpdateActions()
    {
        var sel = _map.Selected;
        UpdateCard(sel);
        _actions.SuspendLayout();
        foreach (Control c in _actions.Controls.Cast<Control>().ToList()) c.Dispose();
        _actions.Controls.Clear();
        var items = sel == null ? new List<ActionItem?>() :
            sel.IsDisk ? DiskActions() :
            sel.IsFree ? FreeSpaceActions().Concat(DiskActions()).ToList() :
            PartitionActions();
        int w = ActionWidth();
        foreach (var a in items)
        {
            if (a == null) continue;
            if (a.IsHeader)
            {
                _actions.Controls.Add(new Label { Text = a.Text.ToUpperInvariant(), Font = Theme.Caps, ForeColor = Theme.Muted, AutoSize = false, Width = w, Height = 28, TextAlign = ContentAlignment.BottomLeft, Padding = new Padding(4, 0, 0, 4), Margin = new Padding(0) });
                continue;
            }
            var b = new ActionButton { Text = a.Text, Enabled = a.Enabled, Width = w, Glyph = Theme.IconFor(a.Text), Danger = a.Danger };
            if (a.Tip != null) new ToolTip().SetToolTip(b, a.Tip);
            b.Click += (_, _) => a.Run();
            _actions.Controls.Add(b);
        }
        _actions.ResumeLayout();
    }

    /// <summary>Button width that always leaves room for the vertical scrollbar, so no horizontal one appears.</summary>
    private int ActionWidth() => Math.Max(150, _actions.Width - _actions.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4);

    private void UpdateCard(Selection? sel)
    {
        var d = sel != null ? _world.Disks.FirstOrDefault(x => x.Number == sel.Disk) : null;
        if (sel == null || d == null)
        {
            _card.Heading = "Nothing selected"; _card.Line1 = "Click a disk, partition or free space"; _card.Line2 = "Right-click anything for its options. Double-click a partition to resize it.";
            _card.Usage = -1; _card.Swatch = Theme.Faint; _card.Glyph = Theme.Icons.Disk;
        }
        else if (sel.IsDisk)
        {
            _card.Heading = $"Disk {d.Number}"; _card.Line1 = d.Name;
            long used = d.Parts.Sum(p => p.Size);
            _card.Usage = d.Size > 0 ? (double)used / d.Size : -1;
            _card.Line2 = $"{Format.Size(d.Size)}  ·  {(d.IsRaw ? "not initialized" : d.Style)}  ·  {Format.Size(Math.Max(0, d.Size - used))} unallocated";
            _card.Swatch = Theme.Accent; _card.Glyph = Theme.Icons.Disk;
        }
        else if (sel.IsFree)
        {
            _card.Heading = "Unallocated space"; _card.Line1 = $"{Format.Size(sel.Seg!.Size)} on disk {d.Number}";
            _card.Line2 = "Create a partition here, or add it to a partition beside it."; _card.Usage = -1;
            _card.Swatch = Theme.Muted; _card.Glyph = Theme.Icons.Add;
        }
        else
        {
            var p = sel.Part!;
            _card.Heading = p.Name; _card.Line1 = $"{Format.Size(p.Size)} {p.FileSystemText}  ·  {p.Kind}  ·  disk {d.Number}";
            _card.Usage = p.Used >= 0 && p.Size > 0 ? (double)p.Used / p.Size : -1;
            _card.Line2 = p.Used >= 0 ? $"{Format.Size(p.Used)} used  ·  {Format.Size(p.Free)} free" : p.Changed ? "Pending change" : "";
            _card.Swatch = Theme.KindColor(p); _card.Glyph = p.IsBoot ? Theme.Icons.Migrate : Theme.Icons.Disk;
        }
        _card.Invalidate();
    }

    private void ShowContextMenu(Control c, Point at)
    {
        var items = _map.Selected == null ? new List<ActionItem?>() : _map.Selected.IsDisk ? DiskActions() : _map.Selected.IsFree ? FreeSpaceActions() : PartitionActions();
        if (items.Count == 0) return;
        var menu = new ContextMenuStrip();
        var holder = new ToolStripMenuItem();
        FillMenu(holder, items, "");
        menu.Items.AddRange(holder.DropDownItems.Cast<ToolStripItem>().ToArray());
        menu.Show(c, at);
    }

    private void DefaultAction()
    {
        if (SelPart != null) ResizeMove();
        else if (SelFree != null) CreatePartition();
    }

    private List<ActionItem?> PartitionActions()
    {
        var list = new List<ActionItem?>();
        if (SelPart is not { } p || SelDisk is not { } d) return list;
        bool hasLetter = p.Letter.Length == 1 && p.Letter != "?";
        bool real = !p.Changed;
        list.Add(ActionItem.H("Layout"));
        list.Add(new("Resize / Move partition", ResizeMove));
        list.Add(new("Merge partitions", Merge));
        list.Add(new("Split partition", Split, p.FileSystem is "NTFS" or ""));
        list.Add(new("Allocate free space", () => AllocateSpace(p)));
        list.Add(new("Clone partition", () => ClonePartition(p)));
        list.Add(ActionItem.H("Create and erase"));
        list.Add(new("Delete partition", DeletePartition, !p.IsBoot && !p.IsSystem) { Danger = true });
        list.Add(new("Format partition", FormatPartition, !p.IsBoot && !p.IsSystem));
        list.Add(new("Wipe partition", WipePartition, !p.IsBoot && !p.IsSystem) { Danger = true });
        list.Add(ActionItem.H("Settings"));
        list.Add(new("Change drive letter", ChangeLetter, !p.IsBoot));
        list.Add(new("Change label", ChangeLabel, p.FileSystem != ""));
        list.Add(new(p.IsHidden ? "Unhide partition" : "Hide partition", () => AddOp(new HideOp(d.Number, p.Offset, !p.IsHidden)), !p.IsBoot && !p.IsSystem));
        if (d.IsMbr) list.Add(new("Set active", () => AddOp(new SetActiveOp(d.Number, p.Offset)), !p.IsActive && !p.IsLogical));
        list.Add(new("Change partition type", ChangeType, !p.IsBoot && !p.IsSystem));
        list.Add(new("Change serial number", ChangeSerial, p.FileSystem is "NTFS" or "FAT32" or "FAT" or "exFAT" && !p.IsBoot && !p.IsSystem));
        list.Add(new("Align partition (4K/1 MB)", AlignPartition, p.Offset % Units.MiB != 0));
        if (p.FileSystem is "FAT32" or "FAT") list.Add(new("Convert to NTFS", () => ConvertFs("NTFS")));
        if (p.FileSystem == "NTFS") list.Add(new("Convert to FAT32", () => ConvertFs("FAT32"), !p.IsBoot));
        list.Add(ActionItem.H("Check and tools"));
        list.Add(new("Check partition (chkdsk)", CheckPartition, real && p.FileSystem != ""));
        list.Add(new("Optimize / TRIM", Optimize, real && hasLetter));
        list.Add(new("Wipe free space", WipeFreeSpace, real && hasLetter));
        list.Add(new("Surface test", () => SurfaceTest(d.Number, p), real));
        list.Add(new("Speed test", () => SpeedTest(p.Letter), real && hasLetter));
        list.Add(new("Explore", () => Process.Start("explorer.exe", p.Letter + @":\"), real && hasLetter));
        list.Add(new("Properties", ShowProperties));
        return list;
    }

    private List<ActionItem?> FreeSpaceActions()
    {
        var list = new List<ActionItem?>();
        if (SelFree is not { } f || SelDisk is not { } d) return list;
        var segs = d.Segments();
        int i = segs.FindIndex(s => s.Offset == f.Offset && s.IsFree);
        var left = i > 0 ? segs[i - 1].Part : null;
        var right = i >= 0 && i + 1 < segs.Count ? segs[i + 1].Part : null;
        list.Add(ActionItem.H("Unallocated space"));
        list.Add(new("Create partition", CreatePartition, !d.IsRaw));
        if (left != null) list.Add(new($"Add to {left.Name} (on the left)", () => ExtendInto(left, f)));
        if (right != null) list.Add(new($"Add to {right.Name} (on the right)", () => ExtendInto(right, f)));
        list.Add(new("Find lost partitions here", () => RecoverPartitions(d.Number)));
        return list;
    }

    private List<ActionItem?> DiskActions()
    {
        var list = new List<ActionItem?>();
        if (SelDisk is not { } d) return list;
        bool win = d.HasWindows;
        list.Add(ActionItem.H($"Disk {d.Number}"));
        if (d.IsRaw)
        {
            list.Add(new("Initialize as GPT", () => AddOp(new InitializeDiskOp(d.Number, "GPT"))));
            list.Add(new("Initialize as MBR", () => AddOp(new InitializeDiskOp(d.Number, "MBR"))));
        }
        list.Add(new("Clone disk", () => CloneDisk(d.Number), !d.IsRaw));
        list.Add(new(win ? "Migrate Windows to another disk" : "Migrate Windows to this disk", () => MigrateOs(win ? null : d.Number)));
        if (d.IsMbr) list.Add(new("Convert to GPT", () => ConvertStyle(true)));
        if (d.IsGpt) list.Add(new("Convert to MBR", () => ConvertStyle(false), !win));
        list.Add(ActionItem.H("Erase and recover"));
        list.Add(new("Delete all partitions", () => { if (Warn($"Delete every partition on disk {d.Number}? (Queued; nothing happens until Apply.)")) AddOp(new DeleteAllPartitionsOp(d.Number)); }, !win && d.Parts.Count > 0) { Danger = true });
        list.Add(new("Wipe disk", WipeDisk, !win) { Danger = true });
        list.Add(new("Find lost partitions", () => RecoverPartitions(d.Number), !d.IsRaw));
        list.Add(ActionItem.H("Status and tools"));
        list.Add(new(d.IsOffline ? "Set online" : "Set offline", () => AddOp(new DiskOnlineOp(d.Number, !d.IsOffline, null)), !win));
        list.Add(new(d.IsReadOnly ? "Clear read-only" : "Set read-only", () => AddOp(new DiskOnlineOp(d.Number, null, !d.IsReadOnly)), !win));
        list.Add(new("Disk health", () => Health(d.Number)));
        list.Add(new("Surface test", () => SurfaceTest(d.Number, null)));
        if (d.IsVirtual) list.Add(new("Detach virtual disk", () => DetachVhd(d.Number), !win));
        list.Add(new("Properties", () => Health(d.Number)));
        return list;
    }

    // ===================================================== partition dialogs

    private void CreatePartition()
    {
        if (SelFree is not { } f || SelDisk is not { } d) return;
        if (d.IsRaw) { Info("Initialize the disk first (Disk menu)."); return; }
        var dlg = new InputDialog("Create partition", $"Unallocated space: {Format.Size(f.Size)} on {d}.");
        var size = dlg.AddSizeMb("Size", f.Size, f.Size);
        var where = dlg.AddChoice("Position", new[] { "At the start of the free space", "At the end of the free space" });
        var fs = dlg.AddChoice("File system", FormatOp.FileSystems.Append("Unformatted"), "NTFS");
        var label = dlg.AddText("Label", "New Volume");
        var letter = dlg.AddChoice("Drive letter", new[] { "(next free)", "(none)" }.Concat(FreeLetters()));
        var cluster = dlg.AddChoice("Cluster size", new[] { "Default", "4096", "8192", "16384", "32768", "65536" });
        PendingOp Make()
        {
            long sz = Math.Min(size(), f.Size);
            long off = where().StartsWith("At the end") ? Units.AlignDown(f.End - sz) : Units.AlignUp(f.Offset);
            if (off + sz > f.End) sz = Units.AlignDown(f.End - off, d.SectorSize);
            return new CreatePartitionOp(d.Number, off, sz, fs() == "Unformatted" ? "" : fs(), label(), LetterChoice(letter()), cluster() == "Default" ? 0 : int.Parse(cluster()));
        }
        dlg.Check = () => TryOps(Make());
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(Make());
    }

    private void ResizeMove()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        using var dlg = new ResizeMoveDialog(d, p);
        dlg.Check = (off, size) => TryOps(new MoveResizeOp(d.Number, p.Offset, off, size));
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(new MoveResizeOp(d.Number, p.Offset, dlg.NewOffset, dlg.NewSize));
    }

    private void ExtendInto(PartModel p, Seg free)
    {
        var d = SelDisk!;
        PendingOp op = free.Offset >= p.End
            ? new MoveResizeOp(d.Number, p.Offset, p.Offset, Units.AlignDown(free.End - p.Offset, d.SectorSize))
            : new MoveResizeOp(d.Number, p.Offset, Units.AlignUp(free.Offset), p.End - Units.AlignUp(free.Offset));
        if (free.Offset < p.Offset && !Warn($"Adding space on the LEFT of {p.Name} moves all of its data ({Format.Size(p.Size)}). This can take a long time, and the drive is offline while it runs. Continue?")) return;
        AddOp(op);
    }

    private void Merge()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var segs = d.Segments();
        int i = segs.FindIndex(s => s.Part == p);
        var options = new List<(string Text, Func<PendingOp> Make)>();
        if (i > 0 && segs[i - 1].IsFree) { var f = segs[i - 1]; options.Add(($"Unallocated space on the left ({Format.Size(f.Size)}) — moves the data", () => new MoveResizeOp(d.Number, p.Offset, Units.AlignUp(f.Offset), p.End - Units.AlignUp(f.Offset)))); }
        if (i + 1 < segs.Count && segs[i + 1].IsFree) { var f = segs[i + 1]; options.Add(($"Unallocated space on the right ({Format.Size(f.Size)})", () => new MoveResizeOp(d.Number, p.Offset, p.Offset, Units.AlignDown(f.End - p.Offset, d.SectorSize)))); }
        foreach (var other in new[] { i > 0 ? segs[i - 1] : null, i + 1 < segs.Count ? segs[i + 1] : null, i > 1 && segs[i - 1].IsFree ? segs[i - 2] : null, i + 2 < segs.Count && segs[i + 1].IsFree ? segs[i + 2] : null })
            if (other?.Part is { } o && o != p) options.Add(($"Partition {o.Name} ({Format.Size(o.Size)}) — its files are copied into a folder on {p.Name}", () => new MergePartitionsOp(d.Number, p.Offset, o.Offset, MergeFolder(o))));
        if (options.Count == 0) { Info("There is no unallocated space or partition next to this one to merge with."); return; }
        var dlg = new InputDialog($"Merge into {p.Name}", $"{p.Name} keeps its data and grows. Choose what to merge into it:");
        var choice = dlg.AddChoice("Merge with", options.Select(o => o.Text));
        dlg.Check = () => TryOps(options.First(o => o.Text == choice()).Make());
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(options.First(o => o.Text == choice()).Make());
    }

    private static string MergeFolder(PartModel o) => $"Merged from {(o.Letter.Length == 1 && o.Letter != "?" ? o.Letter : "partition")}";

    private void Split()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        long min = p.Used >= 0 ? Units.AlignUp(p.Used + 64 * Units.MiB) : Units.MiB;
        var dlg = new InputDialog($"Split {p.Name}", $"{p.Name} keeps its data in the first part; the second part becomes a new empty {p.FileSystem} partition.");
        var first = dlg.AddSizeMb("Size of the first part", p.Size - 2 * Units.MiB, Math.Max(min, p.Size / 2), min);
        var label = dlg.AddText("Label of the new part", "New Volume");
        var letter = dlg.AddChoice("Drive letter of the new part", new[] { "(next free)", "(none)" }.Concat(FreeLetters()));
        dlg.Check = () => TryOps(new SplitPartitionOp(d.Number, p.Offset, first(), label(), LetterChoice(letter())));
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(new SplitPartitionOp(d.Number, p.Offset, first(), label(), LetterChoice(letter())));
    }

    private void DeletePartition()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog("Delete partition", $"Delete {p.Name} ({Format.Size(p.Size)}, {p.FileSystem})? Its files will be gone (a quick delete can often be undone with Partition Recovery; a wipe cannot).");
        var wipe = dlg.AddCheck("Also overwrite its data with zeros (cannot be recovered)", false);
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(new DeletePartitionOp(d.Number, p.Offset, wipe()));
    }

    private void FormatPartition()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog($"Format {p.Name}", "Formatting erases everything on the partition.");
        var fs = dlg.AddChoice("File system", FormatOp.FileSystems, p.FileSystem is "NTFS" or "FAT32" or "exFAT" or "ReFS" ? p.FileSystem : "NTFS");
        var label = dlg.AddText("Label", p.Label);
        var cluster = dlg.AddChoice("Cluster size", new[] { "Default", "512", "1024", "2048", "4096", "8192", "16384", "32768", "65536" });
        dlg.AddNote("FAT32 above 32 GB is supported (Windows' own format refuses it). FAT32 cannot hold files of 4 GB or more.");
        PendingOp Make() => new FormatOp(d.Number, p.Offset, fs(), label(), cluster() == "Default" ? 0 : int.Parse(cluster()));
        dlg.Check = () => TryOps(Make());
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(Make());
    }

    private void WipePartition()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog($"Wipe {p.Name}", $"Overwrites all {Format.Size(p.Size)} of the partition. Nothing on it can be recovered afterwards.");
        var method = dlg.AddChoice("Method", Enum.GetValues<BlockMover.WipeMethod>().Select(WipePartitionOp.MethodName));
        if (dlg.ShowDialog(this) == DialogResult.OK)
            AddOp(new WipePartitionOp(d.Number, p.Offset, Enum.GetValues<BlockMover.WipeMethod>().First(m => WipePartitionOp.MethodName(m) == method())));
    }

    private void WipeDisk()
    {
        if (SelDisk is not { } d) return;
        var dlg = new InputDialog($"Wipe disk {d.Number}", $"Overwrites all {Format.Size(d.Size)} of {d.Name}, including the partition table. Nothing on it can be recovered afterwards.");
        var method = dlg.AddChoice("Method", Enum.GetValues<BlockMover.WipeMethod>().Select(WipePartitionOp.MethodName));
        if (dlg.ShowDialog(this) == DialogResult.OK)
            AddOp(new WipeDiskOp(d.Number, Enum.GetValues<BlockMover.WipeMethod>().First(m => WipePartitionOp.MethodName(m) == method())));
    }

    private void ChangeLetter()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog($"Drive letter of {p.Name}");
        var letter = dlg.AddChoice("New drive letter", new[] { "(none)" }.Concat(FreeLetters(p.Letter)), p.Letter);
        if (dlg.ShowDialog(this) == DialogResult.OK && LetterChoice(letter()) != p.Letter) AddOp(new SetLetterOp(d.Number, p.Offset, LetterChoice(letter())));
    }

    private void ChangeLabel()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog($"Label of {p.Name}");
        var label = dlg.AddText("New label", p.Label, p.FileSystem.StartsWith("FAT") ? 11 : 32);
        if (dlg.ShowDialog(this) == DialogResult.OK && label() != p.Label) AddOp(new SetLabelOp(d.Number, p.Offset, label()));
    }

    private void ChangeType()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog($"Partition type of {p.Name}", "Changing the type does not change the data, but a wrong type can hide the partition from Windows or other systems.");
        if (d.IsGpt)
        {
            var types = new[] { PartitionTypes.BasicData, PartitionTypes.Recovery, PartitionTypes.Efi, PartitionTypes.LinuxData, PartitionTypes.LinuxSwap };
            var t = dlg.AddChoice("Type", types.Select(PartitionTypes.GptName));
            if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(new SetTypeOp(d.Number, p.Offset, types.First(x => PartitionTypes.GptName(x) == t()), null));
        }
        else
        {
            var ids = new[] { 0x07, 0x0C, 0x0E, 0x27, 0x17, 0x1C, 0x83, 0x82, 0xEF };
            var t = dlg.AddChoice("Type ID", ids.Select(x => $"0x{x:X2}  {PartitionTypes.MbrName(x)}"));
            if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(new SetTypeOp(d.Number, p.Offset, null, Convert.ToInt32(t()[2..4], 16)));
        }
    }

    private void ChangeSerial()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var dlg = new InputDialog($"Serial number of {p.Name}", "Some licensed programs are tied to a volume serial number. The drive is taken offline for a moment.");
        var serial = dlg.AddText("New serial (hex)", Random.Shared.NextInt64(0x10000000, 0xFFFFFFFF).ToString("X8"), 16);
        dlg.Check = () => ulong.TryParse(serial().Replace("-", ""), System.Globalization.NumberStyles.HexNumber, null, out _) ? null : "Enter hexadecimal digits, e.g. 1A2B3C4D.";
        if (dlg.ShowDialog(this) == DialogResult.OK)
            AddOp(new ChangeSerialOp(d.Number, p.Offset, ulong.Parse(serial().Replace("-", ""), System.Globalization.NumberStyles.HexNumber)));
    }

    private void AlignPartition()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        var (fl, fr) = d.FreeAround(p);
        long down = Units.AlignDown(p.Offset), up = Units.AlignUp(p.Offset);
        PendingOp op = p.Offset - down <= fl
            ? new MoveResizeOp(d.Number, p.Offset, down, p.Size)
            : up - p.Offset <= fr ? new MoveResizeOp(d.Number, p.Offset, up, p.Size)
            : new MoveResizeOp(d.Number, p.Offset, up, Units.AlignDown(p.End - up, d.SectorSize));
        if (Warn($"Aligning moves {p.Name} to a 1 MB boundary, which copies all of its data ({Format.Size(p.Size)}). Continue?")) AddOp(op);
    }

    private void ConvertFs(string to)
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        if (to == "NTFS")
        {
            if (Warn($"Convert {p.Name} from {p.FileSystem} to NTFS in place, keeping its files (Windows' convert tool)?")) AddOp(new ConvertFsOp(d.Number, p.Offset, "NTFS", ""));
            return;
        }
        var dlg = new InputDialog($"Convert {p.Name} to FAT32", "The files are copied to a folder on another drive, the partition is formatted FAT32, and the files are copied back. FAT32 cannot keep NTFS permissions, compression, or files of 4 GB or larger.");
        var folder = dlg.AddFolder("Temporary folder (another drive)", "");
        dlg.Check = () =>
        {
            if (folder() == "" || !Directory.Exists(folder())) return "Pick an existing folder.";
            if (Safety.IsOnDrive(folder(), p.Letter)) return "The folder must be on a different drive.";
            var free = new DriveInfo(folder()[..1]).AvailableFreeSpace;
            if (p.Used >= 0 && free < p.Used + 512 * Units.MiB) return $"That drive has {Format.Size(free)} free; {Format.Size(p.Used)} is needed.";
            return TryOps(new ConvertFsOp(d.Number, p.Offset, "FAT32", folder()));
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(new ConvertFsOp(d.Number, p.Offset, "FAT32", folder()));
    }

    private void ShowProperties()
    {
        if (SelPart is not { } p || SelDisk is not { } d) return;
        string text = RealPartition(d.Number, p) is { } real ? Tools.Properties(_snap, real)
            : $"{p.Name}\nThis partition has pending changes; its properties are shown after Apply.\n\nStart:  {p.Offset:N0}\nSize:   {Format.Size(p.Size)}\nFile system: {p.FileSystem}";
        using var dlg = new TextDialog($"Properties of {p.Name}", text, 720, 420);
        dlg.ShowDialog(this);
    }

    // ===================================================== immediate tools

    private async void CheckPartition()
    {
        if (SelPart is not { } p || SelDisk is not { } d || RealPartition(d.Number, p) is not { } real) return;
        var dlg = new InputDialog($"Check {p.Name}", "Runs Windows' chkdsk.");
        var mode = dlg.AddChoice("Mode", new[] { "Check only (no changes)", "Fix file system errors", "Fix errors and scan for bad sectors (slow)" });
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string target = real.DriveLetter != "" ? real.DriveLetter : real.VolumePath ?? throw new InvalidOperationException("No volume.");
        int m = mode().StartsWith("Check") ? 0 : mode().StartsWith("Fix file") ? 1 : 2;
        await RunNow($"Checking {p.Name}", true, r => Tools.CheckVolume(target, m >= 1, m == 2, r.Log, r.Token), refresh: false);
    }

    private async void Optimize()
    {
        if (SelPart is not { } p) return;
        bool ssd = SelDisk?.MediaType == "SSD";
        var dlg = new InputDialog($"Optimize {p.Name}", ssd ? "This is an SSD: TRIM tells it which blocks are free." : "Defragments the files of the drive.");
        var mode = dlg.AddChoice("Action", ssd ? new[] { "TRIM (SSD)", "Defragment" } : new[] { "Defragment", "TRIM (SSD)" });
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        await RunNow($"Optimizing {p.Name}", true, r => Tools.Optimize(p.Letter, mode().StartsWith("TRIM"), r.Log, r.Token), refresh: false);
    }

    private async void WipeFreeSpace()
    {
        if (SelPart is not { } p) return;
        if (!Warn($"Overwrite the free space on {p.Name} so deleted files cannot be recovered? Your files are kept. This can take a long time.")) return;
        await RunNow($"Wiping free space on {p.Name}", true, r => Tools.WipeFreeSpace(p.Letter, r.Log, r.Token), refresh: false);
    }

    private async void SurfaceTest(int? disk, PartModel? p)
    {
        disk ??= PickDisk("Surface test", "Reads every sector to find unreadable (bad) ones. Nothing is written.", _ => null);
        if (disk is not int n) return;
        var d = _world.Disk(n);
        long off = p?.Offset ?? 0, len = p?.Size ?? d.Size - d.Size % d.SectorSize;
        List<long> bad = new();
        await RunNow($"Surface test of {(p != null ? p.Name : $"disk {n}")}", true, r =>
        {
            r.Step($"Reading {Format.Size(len)} ...");
            using var dev = new RawDiskDevice(n, d.SectorSize, readOnly: true);
            bad = BlockMover.SurfaceScan(dev, off, len, r.Progress, r.Token, b => r.Log($"Bad sector at byte {b:N0} (sector {b / d.SectorSize:N0})"));
            r.Log(bad.Count == 0 ? "No bad sectors found." : $"{bad.Count} bad sector(s) found. Back up this disk and consider replacing it.");
        }, refresh: false);
    }

    private async void SpeedTest(string? letter)
    {
        if (letter == null)
        {
            var dlg = new InputDialog("Disk speed test", "Writes and reads a temporary file on the drive (it is deleted afterwards).");
            var l = dlg.AddChoice("Drive", DriveInfo.GetDrives().Where(x => x.IsReady && x.DriveType is DriveType.Fixed or DriveType.Removable).Select(x => x.Name[..1]));
            var size = dlg.AddChoice("Test file size", new[] { "1 GB", "256 MB", "4 GB" });
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            letter = l();
            await RunSpeed(letter, size() == "256 MB" ? 256 * Units.MiB : size() == "4 GB" ? 4096 * Units.MiB : 1024 * Units.MiB);
        }
        else await RunSpeed(letter, 1024 * Units.MiB);
    }

    private async Task RunSpeed(string letter, long size)
    {
        Tools.SpeedResult? res = null;
        await RunNow($"Speed test of {letter}:", true, r => { res = Tools.SpeedTest(letter, size, r.Log, r.Progress, r.Token); r.Log(res.ToString()); }, refresh: false);
        if (res != null) Info($"Drive {letter}:\n\n{res}");
    }

    private async void Health(int? disk)
    {
        disk ??= PickDisk("Disk health", null, _ => null);
        if (disk is not int n) return;
        string text = "";
        UseWaitCursor = true;
        try { text = await Task.Run(() => Tools.Health(n)); }
        catch (Exception ex) { text = "Could not read the disk's health: " + ex.Message; }
        finally { UseWaitCursor = false; }
        using var dlg = new TextDialog($"Disk {n} health and properties", text, 640, 460);
        dlg.ShowDialog(this);
    }

    private async void RepairBoot()
    {
        if (!Warn("Recreate the boot files of the running Windows on its EFI/system partition (bcdboot)? Use this if the PC fails to start Windows after a disk change. Other boot entries are kept.")) return;
        await RunNow("Repairing boot files", false, r => Tools.RepairBoot(r.Log), refresh: false);
    }

    private async void RestoreLayout()
    {
        using var ofd = new OpenFileDialog { InitialDirectory = Converter.BackupFolder, Filter = "Partition table backups (*.bin)|*.bin" };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;
        var name = Path.GetFileName(ofd.FileName);
        int? guess = name.StartsWith("disk") && int.TryParse(new string(name[4..].TakeWhile(char.IsDigit).ToArray()), out int g) ? g : null;
        int? n = PickDisk("Restore partition table", $"Write the partition table saved in {name} back to a disk. Use this only to undo a failed MBR/GPT conversion of that same disk.", _ => null, guess);
        if (n == null || !Warn($"Replace the partition table of disk {n} with the saved one?")) return;
        await RunNow("Restoring partition table", false, r => new Converter(r.Log, r.Progress, r.AskForceDismount).RestoreLayoutBackup(n.Value, ofd.FileName));
    }

    private async void CreateVhd()
    {
        var dlg = new InputDialog("Create a practice virtual disk", "Creates an empty virtual disk file and attaches it, so you can try every operation without risking real data. It appears as a new disk.");
        var path = dlg.AddText("File", @"C:\DiskPartedPractice\practice.vhdx", 200);
        var size = dlg.AddSizeMb("Size", 64L * 1024 * Units.MiB, 2048 * Units.MiB, 64 * Units.MiB);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        await RunNow("Creating virtual disk", false, r => Tools.CreateVirtualDisk(path(), size() / Units.MiB, r.Log));
    }

    private async void AttachVhd()
    {
        using var ofd = new OpenFileDialog { Filter = "Virtual disks (*.vhd;*.vhdx)|*.vhd;*.vhdx" };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;
        await RunNow("Attaching virtual disk", false, r => Tools.AttachVirtualDisk(ofd.FileName, r.Log));
    }

    private async void DetachVhd(int disk)
    {
        var files = Tools.VirtualDiskFiles();
        if (!files.TryGetValue(disk, out var path)) { Info("Could not find the file of this virtual disk."); return; }
        if (!Warn($"Detach {path}? The file is kept; you can attach it again from the Tools menu.")) return;
        await RunNow("Detaching virtual disk", false, r => Tools.DetachVirtualDisk(path, r.Log));
    }

    // ===================================================== wizards

    /// <summary>Asks for a disk; <paramref name="reject"/> returns a reason a disk cannot be chosen, or null.</summary>
    private int? PickDisk(string title, string? intro, Func<DiskModel, string?> reject, int? preselect = null)
    {
        var ok = _world.Disks.Where(d => reject(d) == null).ToList();
        if (ok.Count == 0) { Info("No suitable disk is connected."); return null; }
        var dlg = new InputDialog(title, intro);
        var pick = dlg.AddChoice("Disk", ok.Select(d => d.ToString()), ok.FirstOrDefault(d => d.Number == (preselect ?? SelDisk?.Number))?.ToString());
        if (dlg.ShowDialog(this) != DialogResult.OK) return null;
        return ok.First(d => d.ToString() == pick()).Number;
    }

    private void MigrateOs(int? target)
    {
        var src = _world.Disks.FirstOrDefault(d => d.Parts.Any(p => p.IsBoot));
        if (src == null) { Info("Could not find the disk Windows runs from."); return; }
        target ??= PickDisk("Migrate Windows", $"Copies Windows (with its EFI, reserved and recovery partitions) from disk {src.Number} to another disk, so you can start the PC from that disk, for example a new SSD. EVERYTHING on the target disk is deleted.",
            d => d.Number == src.Number ? "source" : null);
        if (target is not int n) return;
        Cloner.MigrationPlan plan;
        try { plan = Cloner.PlanMigration(_snap, n); }
        catch (Exception ex) { Info(ex.Message); return; }
        if (plan.Error != null) { MessageBox.Show(this, plan.Error, "Cannot migrate", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        var dst = _world.Disk(n);
        var dlg = new InputDialog("Migrate Windows", $"Target: {dst}\n\nAll partitions on the target disk will be deleted. The Windows partition will grow to fill the target. Afterwards, choose the new disk in your PC's boot menu (or swap the disks).");
        var used = dlg.AddCheck("Copy only used space (much faster; recommended)", true);
        dlg.AddNote("BitLocker must be off on the Windows drive. After starting from the new disk, run 'reagentc /enable' in an administrator prompt if Windows Recovery is reported as disabled.");
        if (dlg.ShowDialog(this) == DialogResult.OK && Warn($"Everything on disk {n} ({dst.Name}) will be erased when you click Apply. Continue?"))
            AddOp(new MigrateOsOp(n, used(), plan));
    }

    private void CloneDisk(int? source)
    {
        var dlg = new InputDialog("Clone disk", "Copies every partition of one disk to another disk. EVERYTHING on the target disk is deleted. Both disks get their own IDs, so they can stay connected together. If the source holds Windows, the copy is made bootable.");
        var disks = _world.Disks.Where(d => !d.IsRaw).Select(d => d.ToString()).ToList();
        var src = dlg.AddChoice("Copy from", disks, _world.Disks.FirstOrDefault(d => d.Number == source)?.ToString());
        var dst = dlg.AddChoice("Copy to", _world.Disks.Where(d => !d.HasWindows).Select(d => d.ToString()));
        var used = dlg.AddCheck("Copy only used space (faster; NTFS)", true);
        var grow = dlg.AddCheck("Enlarge the last partition to fill a larger target", true);
        int N(string s) => _world.Disks.First(d => d.ToString() == s).Number;
        dlg.Check = () => src() == "" || dst() == "" ? "Pick two disks." : TryOps(new CloneDiskOp(N(src()), N(dst()), used(), grow()));
        if (dlg.ShowDialog(this) == DialogResult.OK && Warn($"Everything on {dst()} will be erased when you click Apply. Continue?"))
            AddOp(new CloneDiskOp(N(src()), N(dst()), used(), grow()));
    }

    private void ClonePartition(PartModel? p)
    {
        int srcDisk;
        if (p == null || SelDisk == null)
        {
            var all = _world.Disks.SelectMany(d => d.Parts.Select(x => (d, x))).ToList();
            var pick = new InputDialog("Clone partition", "Choose the partition to copy.");
            var c = pick.AddChoice("Partition", all.Select(t => $"Disk {t.d.Number}: {t.x.Name} ({Format.Size(t.x.Size)} {t.x.FileSystem})"));
            if (pick.ShowDialog(this) != DialogResult.OK) return;
            var sel = all.First(t => $"Disk {t.d.Number}: {t.x.Name} ({Format.Size(t.x.Size)} {t.x.FileSystem})" == c());
            p = sel.x; srcDisk = sel.d.Number;
        }
        else srcDisk = SelDisk.Number;
        var part = p;
        var targets = _world.Disks.SelectMany(d => d.Segments().Where(s => s.IsFree && s.Size >= part.Size).Select(s => (d, s))).ToList();
        if (targets.Count == 0) { Info($"No unallocated space of at least {Format.Size(part.Size)} exists on any disk. Make room first (shrink or delete a partition)."); return; }
        string T((DiskModel d, Seg s) t) => $"Disk {t.d.Number}: unallocated {Format.Size(t.s.Size)} at {Format.Size(t.s.Offset)}";
        var dlg = new InputDialog($"Clone {part.Name}", "The copy is made in unallocated space and gets its own drive letter.");
        var target = dlg.AddChoice("Copy into", targets.Select(T));
        var fill = dlg.AddCheck("Make the copy fill the whole unallocated space (NTFS)", false);
        var used = dlg.AddCheck("Copy only used space (faster; NTFS)", true);
        PendingOp Make()
        {
            var t = targets.First(x => T(x) == target());
            long off = Units.AlignUp(t.s.Offset);
            long size = fill() && part.FileSystem == "NTFS" ? Units.AlignDown(t.s.End - off, t.d.SectorSize) : part.Size;
            return new ClonePartitionOp(srcDisk, part.Offset, t.d.Number, off, size, used());
        }
        dlg.Check = () => TryOps(Make());
        if (dlg.ShowDialog(this) == DialogResult.OK) AddOp(Make());
    }

    private void AllocateSpace(PartModel? from)
    {
        var disk = SelDisk;
        if (disk == null || from == null)
        {
            Info("Select the partition that has free space to give, then choose Allocate free space.");
            return;
        }
        var segs = disk.Segments();
        int i = segs.FindIndex(s => s.Part == from);
        var neighbours = new[] { i > 0 ? segs[i - 1].Part : null, i + 1 < segs.Count ? segs[i + 1].Part : null }.Where(x => x != null).Cast<PartModel>().ToList();
        if (neighbours.Count == 0) { Info("There is no partition directly next to this one to give space to."); return; }
        long max = from.Used >= 0 ? from.Size - Units.AlignUp(from.Used + 256 * Units.MiB) : 0;
        if (max < Units.MiB) { Info($"{from.Name} has no free space to give."); return; }
        var dlg = new InputDialog($"Allocate free space from {from.Name}", $"Moves free space from {from.Name} to a neighbouring partition. Partitions may have to be moved, which copies their data.");
        var to = dlg.AddChoice("Give it to", neighbours.Select(n => n.Name));
        var amount = dlg.AddSizeMb("Amount", max, Math.Min(max, 10L * 1024 * Units.MiB));
        PendingOp[] Make()
        {
            var t = neighbours.First(n => n.Name == to());
            long x = Units.AlignDown(amount());
            if (t.Offset > from.Offset)
            {
                // Shrink "from" at its end, then "t" grows to the left over the freed space.
                long fromSize = from.Size - x;
                long tStart = Units.AlignUp(from.Offset + fromSize);
                return new PendingOp[] { new MoveResizeOp(disk.Number, from.Offset, from.Offset, fromSize), new MoveResizeOp(disk.Number, t.Offset, tStart, t.End - tStart) };
            }
            // Move "from" right by x (shrinking it), then "t" grows to the right.
            long newStart = Units.AlignUp(from.Offset + x);
            return new PendingOp[] { new MoveResizeOp(disk.Number, from.Offset, newStart, from.End - newStart), new MoveResizeOp(disk.Number, t.Offset, t.Offset, newStart - t.Offset) };
        }
        dlg.Check = () => TryOps(Make());
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var ops = Make();
        if (TryOps(ops) is { } err) { Info(err); return; }
        foreach (var op in ops) { _ops.Add(op); Log("Queued: " + op.Title); }
        Recompute();
    }

    private async void RecoverPartitions(int? disk)
    {
        disk ??= PickDisk("Partition recovery", "Searches the unallocated space of a disk for partitions that were deleted but whose data is still there.", d => d.IsRaw ? "raw" : null);
        if (disk is not int n) return;
        if (NeedsApplyFirst(n)) return;
        var d = _base.Disk(n);
        var gaps = d.Segments().Where(s => s.IsFree).Select(s => (s.Offset, s.Size)).ToList();
        if (gaps.Count == 0) { Info($"Disk {n} has no unallocated space to search."); return; }
        var dlg = new InputDialog("Partition recovery", $"Search {Format.Size(gaps.Sum(g => g.Size))} of unallocated space on disk {n}. Nothing is written during the search.");
        var mode = dlg.AddChoice("Search", new[] { "Quick (usual partition positions)", "Full (every sector; slow)" });
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        List<PartitionRecovery.Found> found = new();
        await RunNow($"Searching disk {n}", true, r =>
        {
            using var dev = new RawDiskDevice(n, d.SectorSize, readOnly: true);
            found = PartitionRecovery.Scan(dev, gaps, mode().StartsWith("Full"), r.Progress, r.Token);
            foreach (var f in found) r.Log($"Found {f.Kind} {Format.Size(f.Size)} at {Format.Size(f.Offset)} {(f.Label != "" ? $"\"{f.Label}\"" : "")}");
            r.Log($"{found.Count} lost partition(s) found.");
        }, refresh: false);
        if (found.Count == 0) { Info("No lost partitions were found. Try a full search if you used the quick one."); return; }

        using var pick = new Form { Text = "Lost partitions found", Width = 560, Height = 340, StartPosition = FormStartPosition.CenterParent, Font = Theme.UiFont };
        var list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true };
        foreach (var f in found) list.Items.Add($"{f.Kind}  {Format.Size(f.Size)}  at {Format.Size(f.Offset)}  {f.Label}", true);
        var okb = new Button { Text = "Recover selected", Dock = DockStyle.Bottom, Height = 34, DialogResult = DialogResult.OK };
        pick.Controls.Add(list); pick.Controls.Add(okb);
        pick.Controls.Add(new Label { Text = "Tick the partitions to bring back. They are added to the pending list.", Dock = DockStyle.Top, Height = 28, Padding = new Padding(6) });
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        foreach (int idx in list.CheckedIndices) AddOp(new RecoverPartitionOp(n, found[idx]));
    }

    private void ConvertStyle(bool toGpt)
    {
        if (SelDisk is not { } d) return;
        if (d.HasWindows && toGpt)
        {
            if (!Warn("This is the Windows disk. It will be converted with Windows' MBR2GPT tool. Afterwards you MUST switch the PC's firmware (BIOS) from Legacy/CSM to UEFI mode, or Windows will not start. Continue?")) return;
        }
        else
        {
            if (!toGpt && d.Parts.Any(p => p.Offset + p.Size > 2L * 1024 * 1024 * 1024 * 1024)) { Info("MBR cannot use space beyond 2 TB; this disk has partitions past that point."); return; }
            if (!Warn($"Convert disk {d.Number} to {(toGpt ? "GPT" : "MBR")} without deleting data? The partitions stay where they are; only the partition table is rewritten. A copy of the old table is saved first.")) return;
            if (_snap.Disks.FirstOrDefault(x => x.Number == d.Number) is { } real)
            {
                var b = Converter.CheckStyleConversion(_snap, real, toGpt);
                if (b.Count > 0) { MessageBox.Show(this, string.Join("\n", b), "Cannot convert", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            }
        }
        AddOp(new ConvertDiskStyleOp(d.Number, toGpt));
    }

    // ===================================================== help

    private void ShowSafety()
    {
        using var dlg = new TextDialog("Safety notes", """
            HOW THIS APP PROTECTS YOUR DATA
            - Nothing is written until you click Apply. Until then, changes are only a preview.
            - Before running, the app checks that the disks still look exactly like the preview.
            - Partition moves are journaled in C:\ProgramData\DiskParted\move-journal.json.
              After a power cut or crash, start the app again and it offers to resume.
              The copy order guarantees the resume can re-read every block it still needs.
            - Every copied block is read back and compared.
            - MBR/GPT conversions save the old partition table first (Tools > Restore a saved partition table).
            - The running Windows partition, its boot partition and drives with page files are never taken offline.
              Windows is copied through a Volume Shadow Copy instead.

            WHAT IT CANNOT PROTECT AGAINST
            - A failing disk, or a bug. Back up important files before moving, merging, converting or cloning.
            - Deleting the journal while a move is unfinished.
            - An interrupted move leaves that drive unreadable until it is resumed. Do not format or "repair" it.

            PRACTISE FIRST
            Tools > Create a practice virtual disk makes a throwaway disk you can try everything on.
            """, 820, 520);
        dlg.ShowDialog(this);
    }

    private void ShowAbout()
    {
        var v = typeof(MainForm).Assembly.GetName().Version;
        Info($"{AppName} {v?.ToString(3)}\n\nA free, open-source partition manager for Windows.\nReleased under the MIT License.\n\nThis software comes with no warranty. Always keep a backup of data you care about.");
    }
}
