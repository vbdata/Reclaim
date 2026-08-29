using System.Diagnostics;
using Reclaim.Native;
using Reclaim.Safety;
using Reclaim.Scan;

namespace Reclaim.Ui;

public sealed class MainForm : Form
{
    // top bar
    private readonly ComboBox _drive = new();
    private readonly Button _scan = new();
    private readonly Button _elevate = new();
    private readonly Label _status = new();
    private readonly ProgressBar _progress = new();

    // tabs
    private readonly TabControl _tabs = new();
    private readonly TreeView _tree = new();
    private readonly TreemapControl _map = new();
    private readonly Label _crumb = new();
    private readonly Button _up = new();

    // details
    private readonly Label _dPath = new();
    private readonly Label _dSize = new();
    private readonly Label _dTier = new();
    private readonly Label _dReason = new();
    private readonly Button _dDelete = new();
    private readonly Button _dHandoff = new();
    private readonly Button _dOpen = new();

    // reclaim
    private readonly ListView _reclaim = new();
    private readonly Label _reclaimTotal = new();
    private readonly Button _reclaimGo = new();
    private readonly TextBox _reclaimDetail = new();

    // biggest
    private readonly ListView _big = new();

    private readonly Label _foot = new();

    private ScanResult? _r;
    private List<ReclaimCategory> _cats = new();
    private readonly Dictionary<int, Verdict> _verdicts = new();
    private CancellationTokenSource? _cts;
    private int _detailNode = -1;
    private bool _populating;   // ListView events must not re-enter while we fill it

    public MainForm(string? autoScanDrive = null)
    {
        Text = "Reclaim";
        MinimumSize = new Size(1000, 640);
        Size = new Size(1320, 840);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Ground;
        ForeColor = Theme.Ink;
        Font = Theme.UiFont;

        BuildTopBar();
        BuildTabs();
        BuildFooter();

        // Docking is applied from the last control backwards, so the Fill control is
        // added first and the docked edges carve their space out of what is left.
        Controls.Add(_tabs);
        Controls.Add(_foot);
        Controls.Add(TopPanel);

        LoadDrives();

        if (!string.IsNullOrWhiteSpace(autoScanDrive))
        {
            string want = autoScanDrive.TrimEnd('\\', ':').ToUpperInvariant();
            for (int i = 0; i < _drive.Items.Count; i++)
                if (_drive.Items[i] is DriveEntry d && d.Info.Name.TrimEnd('\\', ':').ToUpperInvariant() == want)
                { _drive.SelectedIndex = i; break; }
            Shown += (_, _) => StartScan();
        }
    }

    private Panel TopPanel = null!;
    private SplitContainer _split = null!;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ApplySplitters();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (IsHandleCreated && WindowState != FormWindowState.Minimized) ApplySplitters();
    }

    /// <summary>Splitters have to be positioned against real sizes, and re-positioned
    /// whenever the window changes, or the detail pane drifts off the bottom.</summary>
    private void ApplySplitters()
    {
        try
        {
            if (_split.Width > 560)
                _split.SplitterDistance = Math.Clamp(420, 220, _split.Width - 340);
        }
        catch (InvalidOperationException) { /* too small to split; leave as-is */ }
    }

    // ------------------------------------------------------------------ chrome

    private void BuildTopBar()
    {
        TopPanel = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Theme.Surface, Padding = new Padding(12, 10, 12, 10) };

        _drive.DropDownStyle = ComboBoxStyle.DropDownList;
        _drive.Width = 300;
        _drive.Location = new Point(12, 12);
        _drive.FlatStyle = FlatStyle.Flat;
        _drive.BackColor = Theme.Surface2;
        _drive.ForeColor = Theme.Ink;
        _drive.SelectedIndexChanged += (_, _) => UpdateElevateHint();

        Style(_scan, "Scan", Theme.Accent, Color.Black);
        _scan.Location = new Point(324, 11);
        _scan.Size = new Size(96, 28);
        _scan.Click += (_, _) => StartScan();

        Style(_elevate, "Restart as admin for a 3x faster scan", Theme.Surface2, Theme.Accent);
        _elevate.Location = new Point(430, 11);
        _elevate.Size = new Size(252, 28);
        _elevate.Visible = false;
        _elevate.Click += (_, _) => RestartElevated();

        _status.AutoSize = false;
        _status.Location = new Point(700, 16);
        _status.Size = new Size(620, 20);
        _status.ForeColor = Theme.InkDim;

        _progress.Style = ProgressBarStyle.Marquee;
        _progress.Location = new Point(700, 16);
        _progress.Size = new Size(200, 8);
        _progress.Visible = false;

        TopPanel.Controls.AddRange(new Control[] { _drive, _scan, _elevate, _status, _progress });
    }

    private void BuildFooter()
    {
        _foot.Dock = DockStyle.Bottom;
        _foot.Height = 34;
        _foot.BackColor = Theme.Surface;
        _foot.ForeColor = Theme.InkDim;
        _foot.Padding = new Padding(12, 7, 12, 0);
        _foot.Text = "Ready.";
    }

    private void BuildTabs()
    {
        _tabs.Dock = DockStyle.Fill;
        _tabs.Appearance = TabAppearance.Normal;

        // ---------- explore ----------
        var tabExplore = new TabPage("Explore") { BackColor = Theme.Ground };

        // SplitterDistance is deliberately not set here: a SplitContainer clamps it to its
        // current size, and at construction time that size is still the default. Applying it
        // once the form has real dimensions (OnShown) is what makes the panes appear.
        _split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            BackColor = Theme.Line,
            SplitterWidth = 6,
        };
        var split = _split;

        _tree.Dock = DockStyle.Fill;
        _tree.BackColor = Theme.Surface;
        _tree.ForeColor = Theme.Ink;
        _tree.BorderStyle = BorderStyle.None;
        _tree.HideSelection = false;
        _tree.BeforeExpand += (_, e) => { if (e.Node is not null) Expand(e.Node); };
        _tree.AfterSelect += (_, e) =>
        {
            if (e.Node?.Tag is int n) { ShowDetails(n); _map.Select(n); }
        };
        _tree.NodeMouseDoubleClick += (_, e) =>
        {
            if (e.Node?.Tag is int n && _r is not null && _r.IsDir(n)) DrillTo(n);
        };
        split.Panel1.Controls.Add(_tree);

        // The detail pane is a fixed-height docked panel rather than a second splitter.
        // Nested SplitContainers need their distances re-derived on every resize and get
        // it wrong the moment the window is maximised; a docked panel simply cannot.
        var rightHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Ground };

        var mapHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Ground };
        _map.Dock = DockStyle.Fill;
        _map.NodeSelected += n => { ShowDetails(n); SyncTree(n); };
        _map.NodeActivated += n => { if (_r is not null && _r.IsDir(n)) DrillTo(n); };
        _map.NodeHovered += n => { if (n >= 0) _status.Text = Summary(n); };

        var crumbBar = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Theme.Surface2 };
        Style(_up, "↑ Up", Theme.Surface2, Theme.Ink);
        _up.Size = new Size(58, 22);
        _up.Location = new Point(4, 4);
        _up.Click += (_, _) =>
        {
            if (_r is null || _map.Root < 0) return;
            int p = _r.Nodes[_map.Root].Parent;
            if (p >= 0) DrillTo(p);
        };
        _crumb.Location = new Point(70, 7);
        _crumb.AutoSize = true;
        _crumb.ForeColor = Theme.InkDim;
        crumbBar.Controls.Add(_up);
        crumbBar.Controls.Add(_crumb);

        mapHost.Controls.Add(_map);
        mapHost.Controls.Add(crumbBar);

        var details = BuildDetails();
        details.Dock = DockStyle.Bottom;
        details.Height = 150;

        rightHost.Controls.Add(mapHost);
        rightHost.Controls.Add(details);
        split.Panel2.Controls.Add(rightHost);
        tabExplore.Controls.Add(split);

        // ---------- reclaim ----------
        var tabReclaim = new TabPage("Reclaim") { BackColor = Theme.Ground, Padding = new Padding(10) };

        _reclaim.Dock = DockStyle.Fill;
        _reclaim.View = View.Details;
        _reclaim.CheckBoxes = true;
        _reclaim.FullRowSelect = true;
        _reclaim.GridLines = false;
        _reclaim.BackColor = Theme.Surface;
        _reclaim.ForeColor = Theme.Ink;
        _reclaim.BorderStyle = BorderStyle.None;
        _reclaim.Columns.Add("What", 420);
        _reclaim.Columns.Add("On disk", 110, HorizontalAlignment.Right);
        _reclaim.Columns.Add("Places", 70, HorizontalAlignment.Right);
        _reclaim.Columns.Add("Why it is safe", 620);
        _reclaim.ItemChecked += (_, _) => { if (!_populating) UpdateReclaimTotal(); };
        _reclaim.SelectedIndexChanged += (_, _) => { if (!_populating) ShowReclaimDetail(); };

        var reclaimBottom = new Panel { Dock = DockStyle.Bottom, Height = 190, BackColor = Theme.Ground };

        _reclaimDetail.Dock = DockStyle.Fill;
        _reclaimDetail.Multiline = true;
        _reclaimDetail.ReadOnly = true;
        _reclaimDetail.ScrollBars = ScrollBars.Vertical;
        _reclaimDetail.BackColor = Theme.Surface2;
        _reclaimDetail.ForeColor = Theme.InkDim;
        _reclaimDetail.BorderStyle = BorderStyle.None;
        _reclaimDetail.Font = Theme.MonoFont;

        var reclaimBar = new Panel { Dock = DockStyle.Bottom, Height = 46, BackColor = Theme.Ground };
        _reclaimTotal.Location = new Point(2, 14);
        _reclaimTotal.AutoSize = true;
        _reclaimTotal.Font = Theme.TitleFont;
        _reclaimTotal.ForeColor = Theme.Ink;

        Style(_reclaimGo, "Move selected to Recycle Bin", Theme.Safe, Color.White);
        _reclaimGo.Size = new Size(230, 30);
        _reclaimGo.Dock = DockStyle.Right;
        _reclaimGo.Click += (_, _) => DoReclaim();

        reclaimBar.Controls.Add(_reclaimTotal);
        reclaimBar.Controls.Add(_reclaimGo);
        reclaimBottom.Controls.Add(_reclaimDetail);
        reclaimBottom.Controls.Add(reclaimBar);

        tabReclaim.Controls.Add(_reclaim);
        tabReclaim.Controls.Add(reclaimBottom);

        // ---------- biggest ----------
        var tabBig = new TabPage("Biggest files") { BackColor = Theme.Ground, Padding = new Padding(10) };
        _big.Dock = DockStyle.Fill;
        _big.View = View.Details;
        _big.FullRowSelect = true;
        _big.BackColor = Theme.Surface;
        _big.ForeColor = Theme.Ink;
        _big.BorderStyle = BorderStyle.None;
        _big.Columns.Add("On disk", 110, HorizontalAlignment.Right);
        _big.Columns.Add("Verdict", 130);
        _big.Columns.Add("File", 900);
        _big.DoubleClick += (_, _) =>
        {
            if (_big.SelectedItems.Count > 0 && _big.SelectedItems[0].Tag is int n) { _tabs.SelectedIndex = 0; DrillToParentAndSelect(n); }
        };
        tabBig.Controls.Add(_big);

        _tabs.TabPages.AddRange(new[] { tabExplore, tabReclaim, tabBig });
    }

    private Control BuildDetails()
    {
        var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(14, 10, 14, 10) };

        _dPath.Location = new Point(14, 10);
        _dPath.AutoSize = false;
        _dPath.Size = new Size(1200, 18);
        _dPath.Font = Theme.MonoFont;
        _dPath.ForeColor = Theme.Ink;

        _dSize.Location = new Point(14, 32);
        _dSize.AutoSize = false;
        _dSize.Size = new Size(1200, 18);
        _dSize.ForeColor = Theme.InkDim;

        _dTier.Location = new Point(14, 58);
        _dTier.AutoSize = false;
        _dTier.Size = new Size(140, 20);
        _dTier.TextAlign = ContentAlignment.MiddleCenter;
        _dTier.Font = Theme.UiFontBold;
        _dTier.ForeColor = Color.White;
        _dTier.BackColor = Theme.Surface2;

        _dReason.Location = new Point(164, 56);
        _dReason.AutoSize = false;
        _dReason.Size = new Size(900, 34);
        _dReason.ForeColor = Theme.InkDim;

        Style(_dDelete, "Move to Recycle Bin", Theme.Surface2, Theme.Ink);
        _dDelete.Location = new Point(14, 92);
        _dDelete.Size = new Size(160, 28);
        _dDelete.Click += (_, _) => DeleteSelected();

        Style(_dHandoff, "", Theme.Surface2, Theme.Accent);
        _dHandoff.Location = new Point(182, 92);
        _dHandoff.Size = new Size(210, 28);
        _dHandoff.Visible = false;
        _dHandoff.Click += (_, _) => RunHandoff();

        Style(_dOpen, "Show in Explorer", Theme.Surface2, Theme.InkDim);
        _dOpen.Location = new Point(400, 92);
        _dOpen.Size = new Size(140, 28);
        _dOpen.Click += (_, _) => ShowInExplorer();

        p.Controls.AddRange(new Control[] { _dPath, _dSize, _dTier, _dReason, _dDelete, _dHandoff, _dOpen });
        return p;
    }

    private static void Style(Button b, string text, Color back, Color fore)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.BackColor = back;
        b.ForeColor = fore;
        b.FlatAppearance.BorderColor = Theme.Line;
        b.UseVisualStyleBackColor = false;
        b.Cursor = Cursors.Hand;
    }

    // ------------------------------------------------------------------ scan

    private void LoadDrives()
    {
        _drive.Items.Clear();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network)) continue;
                _drive.Items.Add(new DriveEntry(d));
            }
            catch { /* not ready */ }
        }
        if (_drive.Items.Count > 0) _drive.SelectedIndex = 0;
        UpdateElevateHint();
    }

    private sealed record DriveEntry(DriveInfo Info)
    {
        public override string ToString()
        {
            try
            {
                long used = Info.TotalSize - Info.TotalFreeSpace;
                int pct = Info.TotalSize > 0 ? (int)(used * 100 / Info.TotalSize) : 0;
                string label = string.IsNullOrWhiteSpace(Info.VolumeLabel) ? Info.DriveFormat : Info.VolumeLabel;
                return $"{Info.Name}  {label} — {ScanResult.Bytes(used)} of {ScanResult.Bytes(Info.TotalSize)} used ({pct}%)";
            }
            catch { return Info.Name; }
        }
    }

    private void UpdateElevateHint()
    {
        bool show = !Win32.IsElevated()
                    && _drive.SelectedItem is DriveEntry de
                    && string.Equals(de.Info.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        _elevate.Visible = show;
    }

    private void StartScan()
    {
        if (_drive.SelectedItem is not DriveEntry de) return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        string root = de.Info.Name;

        _scan.Enabled = false;
        _progress.Visible = true;
        _status.Visible = false;
        _tree.Nodes.Clear();
        _reclaim.Items.Clear();
        _big.Items.Clear();
        _verdicts.Clear();
        _map.SetData(null, -1, _ => Tier.Review);
        _foot.Text = "Scanning…";

        Task.Run(() =>
        {
            void Report(string s) => BeginInvoke(() => { _foot.Text = s; });

            ScanResult result;
            if (MftScanner.CanScan(root, out string why))
            {
                try { result = MftScanner.Scan(root, Report, ct); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    Report($"MFT scan failed ({ex.Message}) — falling back to a directory walk.");
                    result = WalkScanner.Scan(root, Report, ct);
                }
            }
            else
            {
                Report($"Using a directory walk ({why}).");
                result = WalkScanner.Scan(root, Report, ct);
            }

            var cats = Reclaimer.Find(result, ct);
            if (ct.IsCancellationRequested) return;
            BeginInvoke(() => ScanFinished(result, cats));
        }, ct);
    }

    private void ScanFinished(ScanResult r, List<ReclaimCategory> cats)
    {
        _r = r;
        _cats = cats;
        _verdicts.Clear();

        _progress.Visible = false;
        _status.Visible = true;
        _scan.Enabled = true;

        _status.Text = $"{r.FileCount:N0} files · {r.DirCount:N0} folders · {r.Elapsed.TotalSeconds:0.0}s";
        _foot.Text = Reconciler.Build(r).Line;

        // tree
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        var root = MakeNode(r.Root);
        root.Expand();
        _tree.Nodes.Add(root);
        Expand(root);
        _tree.EndUpdate();

        // map
        _map.SetData(r, r.Root, TierOf);
        _crumb.Text = r.GetPath(r.Root);

        FillReclaim();
        FillBiggest();

        _tabs.SelectedIndex = _cats.Count > 0 ? 1 : 0;
    }

    private void RestartElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Application.ExecutablePath,
                UseShellExecute = true,
                Verb = "runas",
            });
            Application.Exit();
        }
        catch { /* user declined the UAC prompt */ }
    }

    // ------------------------------------------------------------------ tree

    private TreeNode MakeNode(int idx)
    {
        var n = new TreeNode(NodeText(idx)) { Tag = idx };
        if (_r is not null && _r.IsDir(idx) && _r.HasChildren(idx)) n.Nodes.Add(new TreeNode("…"));
        return n;
    }

    private string NodeText(int idx)
    {
        if (_r is null) return "";
        ref var n = ref _r.Nodes[idx];
        long parentSize = n.Parent >= 0 ? _r.Nodes[n.Parent].Subtree : n.Subtree;
        int pct = parentSize > 0 ? (int)(n.Subtree * 100 / parentSize) : 0;
        string name = idx == _r.Root ? _r.VolumeRoot : _r.GetName(idx);
        string flags = "";
        if ((n.Flags & NF.Cloud) != 0) flags = "  ☁ cloud";
        else if ((n.Flags & NF.Reparse) != 0) flags = "  ↪ link";
        else if ((n.Flags & NF.HardLink) != 0) flags = "  ⇉ hard link";
        return $"{name}   {ScanResult.Bytes(n.Subtree)}  ({pct}%){flags}";
    }

    private void Expand(TreeNode node)
    {
        if (_r is null || node.Tag is not int idx) return;
        if (node.Nodes.Count != 1 || node.Nodes[0].Text != "…") return;

        node.Nodes.Clear();
        foreach (int c in _r.ChildrenBySize(idx, 300))
        {
            if (_r.Nodes[c].Subtree <= 0 && !_r.IsDir(c)) continue;
            node.Nodes.Add(MakeNode(c));
        }
    }

    private void SyncTree(int node)
    {
        // cheap: only sync when the node happens to be visible already
        foreach (TreeNode t in _tree.Nodes) if (Find(t, node)) return;

        bool Find(TreeNode t, int target)
        {
            if (t.Tag is int i && i == target) { _tree.SelectedNode = t; return true; }
            foreach (TreeNode c in t.Nodes) if (Find(c, target)) return true;
            return false;
        }
    }

    private void DrillTo(int node)
    {
        if (_r is null) return;
        _map.SetRoot(node);
        _crumb.Text = _r.GetPath(node);
        ShowDetails(node);
    }

    private void DrillToParentAndSelect(int node)
    {
        if (_r is null) return;
        int p = _r.Nodes[node].Parent;
        if (p >= 0) DrillTo(p);
        _map.Select(node);
        ShowDetails(node);
    }

    // ------------------------------------------------------------------ verdicts

    private Verdict VerdictOf(int node)
    {
        if (_r is null) return new(Tier.Review, "");
        if (_verdicts.TryGetValue(node, out var v)) return v;
        v = Classifier.Classify(_r, node, _r.GetPath(node));
        _verdicts[node] = v;
        return v;
    }

    private Tier TierOf(int node) => VerdictOf(node).Tier;

    private string Summary(int node)
    {
        if (_r is null) return "";
        ref var n = ref _r.Nodes[node];
        return $"{_r.GetName(node)} — {ScanResult.Bytes(n.Subtree)}";
    }

    // ------------------------------------------------------------------ details

    private void ShowDetails(int node)
    {
        if (_r is null || node < 0) return;
        _detailNode = node;

        ref var n = ref _r.Nodes[node];
        var v = VerdictOf(node);

        _dPath.Text = _r.GetPath(node);

        string sizes = $"{ScanResult.Bytes(n.Subtree)} on disk";
        if (n.SubtreeSize != n.Subtree)
            sizes += $"   ·   {ScanResult.Bytes(n.SubtreeSize)} logical";
        if (_r.IsDir(node))
            sizes += $"   ·   folder";
        else if (n.Modified > 0)
        {
            try { sizes += $"   ·   modified {DateTime.FromFileTime(n.Modified):yyyy-MM-dd}"; } catch { }
        }
        if ((n.Flags & NF.Compressed) != 0) sizes += "   ·   compressed";
        if ((n.Flags & NF.Cloud) != 0) sizes += "   ·   stored in the cloud";
        _dSize.Text = sizes;

        _dTier.Text = Theme.Label(v.Tier);
        _dTier.BackColor = Theme.Base(v.Tier);
        _dReason.Text = v.Reason;

        _dDelete.Enabled = v.Tier != Tier.Protected;
        _dDelete.ForeColor = v.Tier == Tier.Protected ? Theme.InkFaint : Theme.Ink;
        _dDelete.Text = v.Tier == Tier.Protected ? "Blocked — protected" : "Move to Recycle Bin";

        _dHandoff.Visible = v.Handoff is not null;
        if (v.Handoff is not null) _dHandoff.Text = v.Handoff.Label;
    }

    private void DeleteSelected()
    {
        if (_r is null || _detailNode < 0) return;
        var v = VerdictOf(_detailNode);
        if (v.Tier == Tier.Protected) return;

        string path = _r.GetPath(_detailNode);
        long bytes = _r.Nodes[_detailNode].Subtree;

        string warn = "";
        if ((_r.Nodes[_detailNode].Flags & NF.HardLink) != 0)
            warn = "\n\nThis file has more than one directory entry — removing this one may free nothing.";
        if (v.Tier == Tier.Review)
            warn += "\n\nThis is not classified as regenerable. Make sure you do not need it.";

        var answer = MessageBox.Show(this,
            $"{path}\n\nThis frees {ScanResult.Bytes(bytes)} and goes to the Recycle Bin.\n\n{v.Reason}{warn}",
            "Move to Recycle Bin", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer != DialogResult.OK) return;

        var outcome = ShellDelete.Delete(Handle, new[] { path }, recycle: true);
        _foot.Text = outcome.Message;
        if (outcome.Ok)
        {
            Log($"deleted {ScanResult.Bytes(bytes)}\t{path}");
            RemoveNode(_detailNode);
        }
    }

    private void RunHandoff()
    {
        var v = VerdictOf(_detailNode);
        RunHandoff(v.Handoff);
    }

    private void RunHandoff(Handoff? h)
    {
        if (h is null) return;
        var answer = MessageBox.Show(this,
            $"{h.Explain}\n\nThis will run:\n{h.Command} {h.Args}",
            h.Label, MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (answer != DialogResult.OK) return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = h.Command,
                Arguments = h.Args,
                UseShellExecute = true,
            };
            if (h.NeedsAdmin && !Win32.IsElevated()) psi.Verb = "runas";
            Process.Start(psi);
            Log($"handoff {h.Command} {h.Args}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not start", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowInExplorer()
    {
        if (_r is null || _detailNode < 0) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_r.GetPath(_detailNode)}\"") { UseShellExecute = true }); }
        catch { }
    }

    // ------------------------------------------------------------------ reclaim

    private void FillReclaim()
    {
        _populating = true;
        _reclaim.BeginUpdate();
        try
        {
        _reclaim.Items.Clear();
        foreach (var c in _cats)
        {
            var it = new ListViewItem(new[]
            {
                c.Title,
                ScanResult.Bytes(c.Bytes),
                c.Items.Count.ToString(),
                c.Handoff is null ? c.Reason : "Needs a proper tool — " + c.Handoff.Label,
            })
            { Tag = c, Checked = c.Checked };

            it.ForeColor = c.Handoff is null ? Theme.Ink : Theme.Review;
            _reclaim.Items.Add(it);
        }
        }
        finally
        {
            // EndUpdate must run even if something above throws, or the list stays
            // suspended and renders as an empty black rectangle.
            _reclaim.EndUpdate();
            _populating = false;
        }

        UpdateReclaimTotal();
        if (_reclaim.Items.Count > 0) _reclaim.Items[0].Selected = true;
    }

    private void UpdateReclaimTotal()
    {
        long total = 0; int n = 0;
        foreach (ListViewItem? it in _reclaim.Items)
        {
            if (it is null) continue;   // mid-insert entries can surface as null
            if (it.Checked && it.Tag is ReclaimCategory c && c.Handoff is null) { total += c.Bytes; n++; }
        }

        _reclaimTotal.Text = n == 0
            ? "Nothing selected."
            : $"Reclaim {ScanResult.Bytes(total)} from {n} categor{(n == 1 ? "y" : "ies")}";
        _reclaimGo.Enabled = n > 0;
    }

    private void ShowReclaimDetail()
    {
        if (_reclaim.SelectedItems.Count == 0) { _reclaimDetail.Text = ""; return; }
        if (_reclaim.SelectedItems[0].Tag is not ReclaimCategory c) return;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(c.Reason);
        if (c.Handoff is not null)
        {
            sb.AppendLine();
            sb.AppendLine("This one is not a delete. " + c.Handoff.Explain);
            sb.AppendLine($"Action: {c.Handoff.Command} {c.Handoff.Args}");
        }
        sb.AppendLine();
        foreach (var i in c.Items.Take(200))
            sb.AppendLine($"{ScanResult.Bytes(i.Bytes),12}   {i.Path}");
        if (c.Items.Count > 200) sb.AppendLine($"… and {c.Items.Count - 200} more");
        _reclaimDetail.Text = sb.ToString();
    }

    private void DoReclaim()
    {
        if (_r is null) return;

        var chosen = new List<ReclaimCategory>();
        foreach (ListViewItem? it in _reclaim.Items)
            if (it is not null && it.Checked && it.Tag is ReclaimCategory c && c.Handoff is null) chosen.Add(c);
        if (chosen.Count == 0) return;

        var paths = chosen.SelectMany(c => c.Items.Select(i => i.Path)).ToList();
        long bytes = chosen.Sum(c => c.Bytes);

        var preview = string.Join("\n", chosen.Select(c => $"  · {c.Title} — {ScanResult.Bytes(c.Bytes)}"));
        var answer = MessageBox.Show(this,
            $"Move {paths.Count:N0} item(s) to the Recycle Bin, freeing about {ScanResult.Bytes(bytes)}:\n\n{preview}\n\n" +
            "Everything listed is regenerable — caches, build output and downloaded packages.\n" +
            "Nothing is deleted permanently; it all goes to the Recycle Bin.",
            "Reclaim space", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer != DialogResult.OK) return;

        var outcome = ShellDelete.Delete(Handle, paths, recycle: true);
        _foot.Text = outcome.Message;
        Log($"reclaim {ScanResult.Bytes(bytes)} across {paths.Count} paths — {outcome.Message}");

        if (outcome.Ok)
        {
            foreach (var c in chosen)
                foreach (var i in c.Items) RemoveNode(i.Node, refresh: false);

            _cats = _cats.Except(chosen).ToList();
            FillReclaim();
            RefreshViews();
        }
    }

    // ------------------------------------------------------------------ biggest

    private void FillBiggest()
    {
        if (_r is null) return;
        var idx = new List<int>();
        for (int i = 0; i < _r.Nodes.Length; i++)
        {
            ref var n = ref _r.Nodes[i];
            if ((n.Flags & NF.Used) == 0 || (n.Flags & NF.Dir) != 0) continue;
            if (n.Alloc < 32L * 1024 * 1024) continue;
            idx.Add(i);
        }
        idx.Sort((a, b) => _r.Nodes[b].Alloc.CompareTo(_r.Nodes[a].Alloc));
        if (idx.Count > 400) idx.RemoveRange(400, idx.Count - 400);

        _populating = true;
        _big.BeginUpdate();
        try
        {
        _big.Items.Clear();
        foreach (int i in idx)
        {
            var v = VerdictOf(i);
            var it = new ListViewItem(new[] { ScanResult.Bytes(_r.Nodes[i].Alloc), Theme.Label(v.Tier), _r.GetPath(i) })
            { Tag = i };
            it.SubItems[1].ForeColor = Theme.Base(v.Tier);
            it.UseItemStyleForSubItems = false;
            _big.Items.Add(it);
        }
        }
        finally { _big.EndUpdate(); _populating = false; }
    }

    // ------------------------------------------------------------------ mutation

    /// <summary>Reflects a deletion in the in-memory tree instead of rescanning.</summary>
    private void RemoveNode(int idx, bool refresh = true)
    {
        if (_r is null || idx < 0 || idx >= _r.Nodes.Length) return;
        ref var n = ref _r.Nodes[idx];
        if ((n.Flags & NF.Used) == 0) return;

        long sub = n.Subtree, subLog = n.SubtreeSize;
        n.Flags &= ~NF.Used;

        int p = n.Parent, guard = 0;
        while (p >= 0 && guard++ < 512)
        {
            _r.Nodes[p].Subtree -= sub;
            _r.Nodes[p].SubtreeSize -= subLog;
            p = _r.Nodes[p].Parent;
        }

        if (refresh) RefreshViews();
    }

    private void RefreshViews()
    {
        if (_r is null) return;
        _verdicts.Clear();

        int mapRoot = _map.Root >= 0 && (_r.Nodes[_map.Root].Flags & NF.Used) != 0 ? _map.Root : _r.Root;
        _map.SetData(_r, mapRoot, TierOf);

        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        var root = MakeNode(_r.Root);
        _tree.Nodes.Add(root);
        Expand(root);
        root.Expand();
        _tree.EndUpdate();

        FillBiggest();
        _foot.Text = Reconciler.Build(_r).Line;
    }

    private static void Log(string line)
    {
        try
        {
            string dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? ".";
            File.AppendAllText(Path.Combine(dir, "reclaim-log.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{line}{Environment.NewLine}");
        }
        catch { /* read-only location — the log is a convenience, not a requirement */ }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _cts?.Cancel();
        base.OnFormClosing(e);
    }
}
