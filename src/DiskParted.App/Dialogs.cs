using DiskParted.Core;

namespace DiskParted.App;

/// <summary>A form built from a list of fields, used by most operation dialogs.</summary>
internal sealed class InputDialog : Form
{
    private readonly TableLayoutPanel _grid = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(10, 6, 10, 6) };
    private readonly Label _error = new() { Dock = DockStyle.Top, AutoSize = true, ForeColor = Color.Firebrick, Padding = new Padding(10, 0, 10, 6), MaximumSize = new Size(640, 0) };
    public Func<string?>? Check;

    public InputDialog(string title, string? intro = null)
    {
        Text = title;
        Font = Theme.UiFont;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(680, 0);
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(90, 28) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 28) };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        ok.Click += (_, _) =>
        {
            string? err = Check?.Invoke();
            if (err != null) { _error.Text = err; DialogResult = DialogResult.None; }
        };
        AcceptButton = ok;
        CancelButton = cancel;

        _grid.Padding = new Padding(16, 4, 16, 10);
        _error.Padding = new Padding(18, 0, 18, 8);
        Controls.Add(buttons);
        Controls.Add(_error);
        Controls.Add(_grid);
        Theme.Dialog(this, title, intro, buttons);
    }

    private void AddRow(string label, Control c)
    {
        int row = _grid.RowCount++;
        _grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 8, 12, 4), ForeColor = Theme.Text }, 0, row);
        c.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _grid.Controls.Add(c, 1, row);
    }

    public Func<long> AddSizeMb(string label, long maxBytes, long valueBytes, long minBytes = 1024 * 1024)
    {
        var n = new NumericUpDown { Minimum = Math.Max(1, minBytes / Units.MiB), Maximum = Math.Max(1, maxBytes / Units.MiB), DecimalPlaces = 0, ThousandsSeparator = true, Width = 160 };
        n.Value = Math.Clamp(valueBytes / Units.MiB, n.Minimum, n.Maximum);
        var hint = new Label { AutoSize = true, Padding = new Padding(6, 6, 0, 0), ForeColor = Theme.Muted };
        void Upd() => hint.Text = $"MB  ({Format.Size((long)n.Value * Units.MiB)}, max {Format.Size(maxBytes)})";
        n.ValueChanged += (_, _) => Upd();
        Upd();
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        row.Controls.AddRange(new Control[] { n, hint });
        AddRow(label, row);
        return () => (long)n.Value * Units.MiB;
    }

    public Func<string> AddText(string label, string value, int maxLength = 32)
    {
        var t = new TextBox { Text = value, MaxLength = maxLength, Width = 260 };
        AddRow(label, t);
        return () => t.Text.Trim();
    }

    public Func<string> AddChoice(string label, IEnumerable<string> options, string? selected = null)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        foreach (var o in options) c.Items.Add(o);
        if (selected != null && c.Items.Contains(selected)) c.SelectedItem = selected;
        else if (c.Items.Count > 0) c.SelectedIndex = 0;
        AddRow(label, c);
        return () => c.SelectedItem as string ?? "";
    }

    public Func<bool> AddCheck(string text, bool value)
    {
        var c = new CheckBox { Text = text, Checked = value, AutoSize = true };
        AddRow("", c);
        return () => c.Checked;
    }

    public Func<string> AddFolder(string label, string value)
    {
        var t = new TextBox { Text = value, Width = 220 };
        var b = new Button { Text = "...", Width = 32 };
        b.Click += (_, _) =>
        {
            using var fb = new FolderBrowserDialog { SelectedPath = t.Text };
            if (fb.ShowDialog(this) == DialogResult.OK) t.Text = fb.SelectedPath;
        };
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        row.Controls.AddRange(new Control[] { t, b });
        AddRow(label, row);
        return () => t.Text.Trim();
    }

    public void AddNote(string text)
    {
        int row = _grid.RowCount++;
        var l = new Label { Text = text, AutoSize = true, MaximumSize = new Size(620, 0), ForeColor = Theme.Muted, Padding = new Padding(0, 4, 0, 4) };
        _grid.Controls.Add(l, 0, row);
        _grid.SetColumnSpan(l, 2);
    }
}

/// <summary>Read-only text in a resizable window.</summary>
internal sealed class TextDialog : Form
{
    public TextDialog(string title, string text, int width = 720, int height = 480)
    {
        Text = title;
        Font = Theme.UiFont;
        Width = width; Height = height;
        StartPosition = FormStartPosition.CenterParent;
        var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Theme.MonoFont, Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n"), BackColor = Color.White };
        box.BorderStyle = BorderStyle.None;
        var close = new Button { Text = "Close", DialogResult = DialogResult.OK, AutoSize = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        buttons.Controls.Add(close);
        var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 4, 8, 8), BackColor = Theme.Surface };
        box.BackColor = Theme.Surface;
        host.Controls.Add(box);
        Controls.Add(host);
        Controls.Add(buttons);
        AcceptButton = CancelButton = close;
        Theme.Dialog(this, title, null, buttons);
    }
}

/// <summary>Lists the pending operations and asks for a final yes.</summary>
internal sealed class ConfirmApplyDialog : Form
{
    public ConfirmApplyDialog(IReadOnlyList<PendingOp> ops)
    {
        Text = "Apply pending operations";
        Font = Theme.UiFont;
        Width = 720; Height = 460;
        StartPosition = FormStartPosition.CenterParent;
        bool risky = ops.Any(o => o.IsDataMove || o is DeletePartitionOp or FormatOp or WipeDiskOp or WipePartitionOp or DeleteAllPartitionsOp or ConvertDiskStyleOp);
        var list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
        for (int i = 0; i < ops.Count; i++) list.Items.Add(ops[i].Title);
        var top = new Label
        {
            Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(690, 0), Padding = new Padding(8),
            Text = "These operations will now be carried out in this order. " +
                   (ops.Any(o => o.IsDataMove) ? "Some of them copy or move data and can take a long time. Keep the PC plugged in and do not shut it down until they finish. " : "") +
                   "Close programs that use the affected drives.",
        };
        var backed = new CheckBox { Text = "I have a backup of the data I can't afford to lose.", AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(8, 4, 8, 4), Visible = risky };
        var ok = new Button { Text = "Apply now", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(100, 30), Enabled = !risky };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(100, 30) };
        backed.CheckedChanged += (_, _) => ok.Enabled = backed.Checked;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        list.BorderStyle = BorderStyle.None;
        list.DrawMode = DrawMode.OwnerDrawFixed;
        list.ItemHeight = 30;
        list.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            using (var bg = new SolidBrush(Theme.Surface)) e.Graphics.FillRectangle(bg, e.Bounds);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var badge = new Rectangle(e.Bounds.X + 4, e.Bounds.Y + 5, 20, 20);
            using (var bb = new SolidBrush(Theme.Pending)) e.Graphics.FillEllipse(bb, badge);
            TextRenderer.DrawText(e.Graphics, (e.Index + 1).ToString(), Theme.SmallBold, badge, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(e.Graphics, ops[e.Index].Title, Theme.UiFont, new Rectangle(e.Bounds.X + 34, e.Bounds.Y, e.Bounds.Width - 36, e.Bounds.Height), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
        top.Padding = new Padding(18, 0, 18, 10);
        top.ForeColor = Theme.Muted;
        top.Text = top.Text.Replace("These operations", "These changes");
        backed.Padding = new Padding(18, 6, 18, 6);
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 4, 18, 8), BackColor = Theme.Surface };
        listHost.Controls.Add(list);
        Controls.Add(listHost);
        Controls.Add(backed);
        Controls.Add(top);
        Controls.Add(buttons);
        AcceptButton = ok; CancelButton = cancel;
        Theme.Dialog(this, $"Apply {ops.Count} change{(ops.Count == 1 ? "" : "s")}?", null, buttons);
    }
}

/// <summary>Runs work on a background thread with a progress bar and a live log.</summary>
internal sealed class RunDialog : Form
{
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 22, Maximum = 1000 };
    private readonly Label _step = new() { Dock = DockStyle.Top, AutoSize = false, Height = 26, TextAlign = ContentAlignment.MiddleLeft, Font = Theme.UiBold };
    private readonly Label _speed = new() { Dock = DockStyle.Top, AutoSize = false, Height = 22, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray };
    private readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = Theme.MonoFont, BackColor = Color.White };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true, MinimumSize = new Size(100, 30) };
    private readonly Button _close = new() { Text = "Close", AutoSize = true, MinimumSize = new Size(100, 30), Enabled = false, DialogResult = DialogResult.OK };
    private readonly CancellationTokenSource _cts = new();
    private bool _running;
    public Exception? Error { get; private set; }
    public bool Succeeded { get; private set; }
    private readonly Action<string>? _mirror;

    public RunDialog(string title, bool canCancel, Action<string>? mirrorLog = null)
    {
        Text = title;
        Font = Theme.UiFont;
        Width = 820; Height = 520;
        StartPosition = FormStartPosition.CenterParent;
        _mirror = mirrorLog;
        Progress = new Progress<CopyProgress>(ShowProgress);
        _cancel.Enabled = canCancel;
        _cancel.Click += (_, _) => { _cancel.Enabled = false; _cts.Cancel(); Log("Stopping after the current step ..."); };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange(new Control[] { _close, _cancel });
        var top = new Panel { Dock = DockStyle.Top, Height = 104, Padding = new Padding(18, 14, 18, 8), BackColor = Theme.Surface };
        _step.Font = Theme.Heading; _step.ForeColor = Theme.Text; _step.Height = 30;
        _speed.ForeColor = Theme.Muted; _speed.Height = 26; _speed.TextAlign = ContentAlignment.BottomLeft;
        _bar.Height = 10;
        top.Controls.Add(_speed); top.Controls.Add(_bar); top.Controls.Add(_step);
        _log.BorderStyle = BorderStyle.None;
        _log.BackColor = Theme.Canvas;
        var logHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 4, 18, 10), BackColor = Theme.Surface };
        var logBox = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8), BackColor = Theme.Canvas };
        logBox.Controls.Add(_log);
        logHost.Controls.Add(logBox);
        Controls.Add(logHost);
        Controls.Add(top);
        Controls.Add(buttons);
        Theme.Dialog(this, null, null, buttons);
        Theme.Primary(_close);
        Theme.Secondary(_cancel);
        FormClosing += (_, e) =>
        {
            if (_running) { e.Cancel = true; MessageBox.Show(this, "Wait for the operation to finish. Closing now could leave a drive unreadable.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
    }

    public CancellationToken Token => _cts.Token;

    public void Log(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => Log(line)); return; }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        _mirror?.Invoke(line);
    }

    public void Step(string text)
    {
        if (InvokeRequired) { BeginInvoke(() => Step(text)); return; }
        _step.Text = text;
        _bar.Value = 0;
        _speed.Text = "";
    }

    /// <summary>Created on the UI thread (in the constructor) so reports from worker threads are marshalled back to it.</summary>
    public IProgress<CopyProgress> Progress { get; }

    private void ShowProgress(CopyProgress p)
    {
        if (IsDisposed) return;
        _bar.Value = (int)Math.Clamp(1000.0 * p.Done / Math.Max(1, p.Total), 0, 1000);
        if (p.BytesPerSecond > 0)
        {
            var eta = TimeSpan.FromSeconds(Math.Min((p.Total - p.Done) / p.BytesPerSecond, 359999));
            _speed.Text = $"{Format.Size(p.Done)} of {Format.Size(p.Total)}    {p.BytesPerSecond / Units.MiB:0} MB/s    about {(int)eta.TotalHours}:{eta:mm\\:ss} left";
        }
        else _speed.Text = $"{100.0 * p.Done / Math.Max(1, p.Total):0.0} %";
    }

    public bool AskForceDismount() => (bool)Invoke(() =>
        MessageBox.Show(this,
            "Some programs have files open on this drive.\n\nClose them and click Cancel to stop here, or click OK to force the drive offline (unsaved changes in those programs are lost).",
            "Drive in use", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK);

    /// <summary>Shows the dialog and runs <paramref name="work"/>; returns when the user closes it.</summary>
    public void Run(IWin32Window owner, Action<RunDialog> work)
    {
        Shown += async (_, _) =>
        {
            _running = true;
            try
            {
                await Task.Run(() => work(this));
                Succeeded = true;
                _bar.Value = 1000;
                _step.Text = "Finished.";
                Log("All done.");
            }
            catch (OperationCanceledException ex)
            {
                Error = ex;
                _step.Text = "Stopped.";
                Log("Stopped: " + ex.Message);
            }
            catch (Exception ex)
            {
                Error = ex;
                _step.Text = "Failed.";
                _step.ForeColor = Theme.Danger;
                Log("ERROR: " + ex.Message);
                Log(ex.ToString());
            }
            finally
            {
                _running = false;
                _cancel.Enabled = false;
                _close.Enabled = true;
                _close.Focus();
            }
            if (Error is { } e2 and not OperationCanceledException)
            {
                bool unfinished = MoveEngine.Pending() != null;
                MessageBox.Show(this, e2.Message + (unfinished ? "\n\nA partition move is unfinished. Fix the cause, then use Tools > Resume unfinished move. Do not format or repair that drive." : ""),
                    "Operation failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        ShowDialog(owner);
    }
}

/// <summary>Visual resize/move editor: drag the partition's edges or the whole partition.</summary>
internal sealed class ResizeMoveDialog : Form
{
    private readonly long _lo, _hi, _minSize;
    private readonly bool _canMove, _canResize;
    private readonly PartModel _p;
    private readonly NumericUpDown _before = new() { ThousandsSeparator = true, Width = 140 };
    private readonly NumericUpDown _size = new() { ThousandsSeparator = true, Width = 140 };
    private readonly NumericUpDown _after = new() { ThousandsSeparator = true, Width = 140 };
    private readonly Panel _bar = new() { Height = 70, Dock = DockStyle.Top, Margin = new Padding(10) };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.Firebrick, Dock = DockStyle.Top, Padding = new Padding(10, 4, 10, 4), MaximumSize = new Size(640, 0) };
    private bool _sync;
    private int _drag; // 0 none, 1 left edge, 2 right edge, 3 whole
    private int _dragX;
    private decimal _dragBefore, _dragSize;
    public long NewOffset { get; private set; }
    public long NewSize { get; private set; }
    public Func<long, long, string?>? Check;

    public ResizeMoveDialog(DiskModel d, PartModel p)
    {
        _p = p;
        var (fl, fr) = d.FreeAround(p);
        _lo = p.Offset - fl; _hi = p.End + fr;
        _canMove = !(p.IsBoot || p.IsSystem || p.IsLogical || p.IsRecovery || p.HasPageFile) && p.CanMoveFs;
        _canResize = p.CanResizeFs;
        _minSize = p.Used >= 0 ? Math.Min(p.Size, Units.AlignUp(p.Used + 64 * Units.MiB)) : p.Size;
        if (p.FileSystem == "ReFS") _minSize = p.Size;
        if (!_canResize) _minSize = p.Size;

        Text = $"Resize / move {p.Name}";
        Font = Theme.UiFont;
        Width = 700; Height = 390;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;

        long totalMb = (_hi - _lo) / Units.MiB;
        foreach (var n in new[] { _before, _size, _after }) { n.Minimum = 0; n.Maximum = Math.Max(1, totalMb); }
        _size.Minimum = Math.Max(1, _minSize / Units.MiB);
        _before.Value = (p.Offset - _lo) / Units.MiB;
        _size.Value = Math.Clamp(p.Size / Units.MiB, _size.Minimum, _size.Maximum);
        _after.Value = Math.Max(0, totalMb - _before.Value - _size.Value);
        _before.Enabled = _canMove;
        _size.Enabled = _canResize;
        _after.Enabled = _canMove || _canResize;

        _before.ValueChanged += (_, _) => Changed(_before);
        _size.ValueChanged += (_, _) => Changed(_size);
        _after.ValueChanged += (_, _) => Changed(_after);

        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(10) };
        void Row(string t, Control c) { int r = grid.RowCount++; grid.Controls.Add(new Label { Text = t, AutoSize = true, Padding = new Padding(0, 8, 12, 4) }, 0, r); grid.Controls.Add(c, 1, r); }
        Row("Unallocated space before (MB)", _before);
        Row("Partition size (MB)", _size);
        Row("Unallocated space after (MB)", _after);

        string notes = $"Drag the edges of the bar to resize, or the middle to move. Minimum size {Format.Size(_minSize)}.";
        if (!_canMove) notes += " This partition cannot be moved (Windows, boot, recovery, logical or page-file partition, or an unsupported file system).";
        if (!_canResize) notes += $" {p.FileSystem} partitions cannot be resized by Windows; they can only be moved.";

        var ok = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(90, 28) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 28) };
        ok.Click += (_, _) => OnOk();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        AcceptButton = ok; CancelButton = cancel;

        var barHost = new Panel { Dock = DockStyle.Top, Height = 90, Padding = new Padding(14, 10, 14, 10) };
        _bar.Dock = DockStyle.Fill;
        barHost.Controls.Add(_bar);
        typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(_bar, true);
        _bar.Paint += PaintBar;
        _bar.MouseDown += BarDown;
        _bar.MouseMove += BarMove;
        _bar.MouseUp += (_, _) => _drag = 0;

        grid.Padding = new Padding(16, 4, 16, 8);
        barHost.Padding = new Padding(18, 8, 18, 8);
        barHost.BackColor = Theme.Surface;
        Height = 470;
        Controls.Add(_error);
        Controls.Add(grid);
        Controls.Add(barHost);
        Controls.Add(buttons);
        Theme.Dialog(this, $"Resize / move {p.Name}", notes, buttons);
        Theme.Primary(ok);
    }

    private void Changed(NumericUpDown which)
    {
        if (_sync) return;
        _sync = true;
        decimal total = (_hi - _lo) / Units.MiB;
        if (which == _before)
        {
            if (_canResize && !_canMove) { }
            if (_before.Value + _size.Value > total) _size.Value = Math.Max(_size.Minimum, total - _before.Value);
            if (_before.Value + _size.Value > total) _before.Value = total - _size.Value;
            _after.Value = total - _before.Value - _size.Value;
        }
        else if (which == _size)
        {
            if (_before.Value + _size.Value > total) _size.Value = total - _before.Value;
            _after.Value = total - _before.Value - _size.Value;
        }
        else
        {
            decimal rest = total - _after.Value;
            if (_canResize && (!_canMove || rest - _before.Value >= _size.Minimum)) _size.Value = Math.Clamp(rest - _before.Value, _size.Minimum, _size.Maximum);
            else if (_canMove) _before.Value = Math.Max(0, rest - _size.Value);
            _after.Value = total - _before.Value - _size.Value;
        }
        _sync = false;
        _bar.Invalidate();
    }

    private Rectangle PartRect()
    {
        var r = _bar.ClientRectangle;
        double total = (double)(_hi - _lo) / Units.MiB;
        int x1 = r.X + (int)(r.Width * (double)_before.Value / total);
        int x2 = r.X + (int)(r.Width * (double)(_before.Value + _size.Value) / total);
        return new Rectangle(x1, r.Y, Math.Max(4, x2 - x1), r.Height - 1);
    }

    private void PaintBar(object? s, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = _bar.ClientRectangle;
        g.Clear(Theme.Surface);
        var track = new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1);
        using (var path = Theme.Round(track, 8))
        using (var hb = new System.Drawing.Drawing2D.HatchBrush(System.Drawing.Drawing2D.HatchStyle.WideUpwardDiagonal, Color.FromArgb(230, 232, 236), Color.FromArgb(250, 250, 251)))
            g.FillPath(hb, path);
        Theme.DrawRound(g, Color.FromArgb(209, 213, 219), 1, track, 8);
        var pr = PartRect();
        var color = Theme.KindColor(_p);
        Theme.FillRound(g, color, pr, 8);
        if (_p.Used > 0)
        {
            int uw = (int)(pr.Width * Math.Min(1.0, (double)_p.Used / ((double)_size.Value * Units.MiB)));
            var st = g.Save();
            using (var clip = Theme.Round(pr, 8)) g.SetClip(clip);
            using (var ub = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillRectangle(ub, pr.X, pr.Bottom - 8, uw, 8);
            g.Restore(st);
        }
        using (var hp = new Pen(Color.FromArgb(220, 255, 255, 255), 3) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
        {
            if (_canMove && _canResize) g.DrawLine(hp, pr.X + 6, pr.Y + 20, pr.X + 6, pr.Bottom - 20);
            if (_canResize) g.DrawLine(hp, pr.Right - 6, pr.Y + 20, pr.Right - 6, pr.Bottom - 20);
        }
        TextRenderer.DrawText(g, $"{_p.Name}\n{Format.Size((long)_size.Value * Units.MiB)}", Theme.UiBold, pr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
    }

    private void BarDown(object? s, MouseEventArgs e)
    {
        var pr = PartRect();
        _dragX = e.X; _dragBefore = _before.Value; _dragSize = _size.Value;
        if (Math.Abs(e.X - pr.X) <= 8 && _canMove && _canResize) _drag = 1;
        else if (Math.Abs(e.X - pr.Right) <= 8 && _canResize) _drag = 2;
        else if (pr.Contains(e.Location) && _canMove) _drag = 3;
        else _drag = 0;
    }

    private void BarMove(object? s, MouseEventArgs e)
    {
        var pr = PartRect();
        _bar.Cursor = (Math.Abs(e.X - pr.X) <= 8 && _canMove && _canResize) || (Math.Abs(e.X - pr.Right) <= 8 && _canResize) ? Cursors.SizeWE : pr.Contains(e.Location) && _canMove ? Cursors.SizeAll : Cursors.Default;
        if (_drag == 0) return;
        decimal total = (_hi - _lo) / Units.MiB;
        decimal delta = (decimal)((e.X - _dragX) * (double)total / Math.Max(1, _bar.ClientSize.Width));
        _sync = true;
        switch (_drag)
        {
            case 1:
            {
                decimal end = _dragBefore + _dragSize;
                decimal nb = Math.Clamp(Math.Round(_dragBefore + delta), 0, end - _size.Minimum);
                _before.Value = nb; _size.Value = end - nb;
                break;
            }
            case 2:
                _size.Value = Math.Clamp(Math.Round(_dragSize + delta), _size.Minimum, total - _before.Value);
                break;
            case 3:
                _before.Value = Math.Clamp(Math.Round(_dragBefore + delta), 0, total - _size.Value);
                break;
        }
        _after.Value = total - _before.Value - _size.Value;
        _sync = false;
        _bar.Invalidate();
    }

    private void OnOk()
    {
        long beforeOrig = (_p.Offset - _lo) / Units.MiB;
        long sizeOrig = _p.Size / Units.MiB;
        long off = (long)_before.Value == beforeOrig ? _p.Offset : Units.AlignUp(_lo + (long)_before.Value * Units.MiB);
        long size;
        if (_after.Value == 0) size = _hi - off;
        else if ((long)_size.Value == sizeOrig && off == _p.Offset) size = _p.Size;
        else size = (long)_size.Value * Units.MiB;
        if (off + size > _hi) size = _hi - off;
        size -= size % 4096;
        if (off == _p.Offset && size == _p.Size) { DialogResult = DialogResult.Cancel; return; }
        if (Check?.Invoke(off, size) is { } err) { _error.Text = err; return; }
        NewOffset = off; NewSize = size;
        DialogResult = DialogResult.OK;
    }
}
