using System.Drawing.Drawing2D;
using Reclaim.Safety;
using Reclaim.Scan;

namespace Reclaim.Ui;

/// <summary>
/// Squarified treemap, laid out once and blitted from a bitmap thereafter. Tiles are
/// coloured by safety tier rather than by file type, so reclaimable space reads as one
/// contiguous green mass at a glance.
/// </summary>
public sealed class TreemapControl : Control
{
    private ScanResult? _r;
    private int _root = -1;
    private Bitmap? _bmp;
    private readonly List<(int node, RectangleF rect, int depth)> _tiles = new();
    private Func<int, Tier>? _tierOf;

    private int _hover = -1;
    private int _selected = -1;

    public event Action<int>? NodeSelected;
    public event Action<int>? NodeActivated;   // double-click: drill in
    public event Action<int>? NodeHovered;

    private const int MaxDepth = 7;
    private const float MinTile = 3f;

    public TreemapControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Ground;
    }

    public int Root => _root;
    public int Selected => _selected;

    public void SetData(ScanResult? r, int root, Func<int, Tier> tierOf)
    {
        _r = r; _root = root; _tierOf = tierOf;
        _selected = -1; _hover = -1;
        Rebuild();
    }

    public void SetRoot(int root)
    {
        if (_r is null || root < 0) return;
        _root = root; _selected = -1; _hover = -1;
        Rebuild();
    }

    public void Select(int node)
    {
        _selected = node;
        Invalidate();
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Rebuild(); }

    // ------------------------------------------------------------------ layout

    private void Rebuild()
    {
        _tiles.Clear();
        _bmp?.Dispose();
        _bmp = null;

        if (_r is null || _root < 0 || Width < 8 || Height < 8) { Invalidate(); return; }

        var area = new RectangleF(0, 0, Width, Height);
        LayoutNode(_root, area, 0);

        _bmp = new Bitmap(Width, Height);
        using var g = Graphics.FromImage(_bmp);
        g.SmoothingMode = SmoothingMode.None;
        g.Clear(Theme.Ground);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        foreach (var (node, rect, depth) in _tiles) DrawTile(g, node, rect, depth);

        Invalidate();
    }

    private void LayoutNode(int node, RectangleF rect, int depth)
    {
        if (_r is null) return;
        if (rect.Width <= MinTile || rect.Height <= MinTile || depth > MaxDepth)
        {
            if (rect.Width > 0.5f && rect.Height > 0.5f) _tiles.Add((node, rect, depth));
            return;
        }

        var kids = new List<int>();
        foreach (int c in _r.Children(node))
            if (_r.Nodes[c].Subtree > 0) kids.Add(c);

        if (kids.Count == 0) { _tiles.Add((node, rect, depth)); return; }

        kids.Sort((a, b) => _r.Nodes[b].Subtree.CompareTo(_r.Nodes[a].Subtree));

        // A directory paints its own ground first, so its children read as contained.
        _tiles.Add((node, rect, depth));

        var inner = depth == 0
            ? RectangleF.Inflate(rect, -1, -1)
            : new RectangleF(rect.X + 1, rect.Y + 1, rect.Width - 2, rect.Height - 2);
        if (inner.Width <= MinTile || inner.Height <= MinTile) return;

        Squarify(kids, inner, depth + 1);
    }

    private void Squarify(List<int> items, RectangleF rect, int depth)
    {
        if (_r is null) return;
        int idx = 0;

        while (idx < items.Count && rect.Width >= 1 && rect.Height >= 1)
        {
            long remain = 0;
            for (int k = idx; k < items.Count; k++) remain += _r.Nodes[items[k]].Subtree;
            if (remain <= 0) break;

            double scale = (double)rect.Width * rect.Height / remain;
            bool horiz = rect.Width >= rect.Height;
            double side = horiz ? rect.Height : rect.Width;
            if (side <= 0) break;

            long rowSum = 0;
            double bestRatio = double.MaxValue;
            int count = 0;

            for (int k = idx; k < items.Count; k++)
            {
                long s = _r.Nodes[items[k]].Subtree;
                if (s <= 0) break;
                double ratio = WorstRatio(items, idx, k, rowSum + s, side, scale);
                if (count > 0 && ratio > bestRatio) break;
                rowSum += s; bestRatio = ratio; count++;
            }
            if (count == 0) break;

            double thickness = rowSum * scale / side;
            if (thickness <= 0.01) break;

            double pos = 0;
            for (int k = idx; k < idx + count; k++)
            {
                double frac = (double)_r.Nodes[items[k]].Subtree / rowSum;
                double len = side * frac;
                var cell = horiz
                    ? new RectangleF(rect.X, (float)(rect.Y + pos), (float)thickness, (float)len)
                    : new RectangleF((float)(rect.X + pos), rect.Y, (float)len, (float)thickness);
                pos += len;
                LayoutNode(items[k], cell, depth);
            }

            if (horiz) rect = new RectangleF(rect.X + (float)thickness, rect.Y, rect.Width - (float)thickness, rect.Height);
            else       rect = new RectangleF(rect.X, rect.Y + (float)thickness, rect.Width, rect.Height - (float)thickness);
            idx += count;
        }
    }

    private double WorstRatio(List<int> items, int start, int end, long sum, double side, double scale)
    {
        if (_r is null) return double.MaxValue;
        double thickness = sum * scale / side;
        if (thickness <= 0) return double.MaxValue;

        double worst = 1;
        for (int k = start; k <= end; k++)
        {
            double a = _r.Nodes[items[k]].Subtree * scale;
            double len = a / thickness;
            if (len <= 0) return double.MaxValue;
            double ratio = Math.Max(thickness / len, len / thickness);
            if (ratio > worst) worst = ratio;
        }
        return worst;
    }

    // ------------------------------------------------------------------ paint

    private void DrawTile(Graphics g, int node, RectangleF rect, int depth)
    {
        if (_r is null || rect.Width < 1 || rect.Height < 1) return;

        bool isDir = _r.IsDir(node);
        bool leaf = !isDir || depth >= MaxDepth;

        Color c = Theme.TierColor(_tierOf?.Invoke(node) ?? Tier.Review, depth, leaf);

        using (var b = new SolidBrush(c)) g.FillRectangle(b, rect);

        if (rect.Width > 3 && rect.Height > 3)
        {
            // one highlight edge gives the map depth without the cost of real cushion shading
            using var hi = new Pen(Color.FromArgb(leaf ? 40 : 70, 255, 255, 255));
            g.DrawLine(hi, rect.X, rect.Y, rect.Right - 1, rect.Y);
            g.DrawLine(hi, rect.X, rect.Y, rect.X, rect.Bottom - 1);
            using var lo = new Pen(Color.FromArgb(50, 0, 0, 0));
            g.DrawRectangle(lo, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
        }

        if (rect.Width > 54 && rect.Height > 16)
        {
            string label = _r.GetName(node);
            string size = ScanResult.Bytes(_r.Nodes[node].Subtree);
            var textRect = new RectangleF(rect.X + 4, rect.Y + 2, rect.Width - 8, rect.Height - 4);

            using var brush = new SolidBrush(Theme.OnTier(c));
            using var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
            g.DrawString(label, Theme.MapFont, brush, textRect, fmt);

            if (rect.Height > 30)
                g.DrawString(size, Theme.MapFontSmall, brush,
                    new RectangleF(textRect.X, textRect.Y + 14, textRect.Width, textRect.Height - 14), fmt);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_bmp is null)
        {
            e.Graphics.Clear(Theme.Ground);
            TextRenderer.DrawText(e.Graphics, _r is null ? "Pick a drive and scan." : "Nothing to show.",
                Font, ClientRectangle, Theme.InkDim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        e.Graphics.DrawImageUnscaled(_bmp, 0, 0);

        if (_selected >= 0 && TryRect(_selected, out var sel))
        {
            using var p = new Pen(Theme.Accent, 2);
            e.Graphics.DrawRectangle(p, sel.X, sel.Y, Math.Max(1, sel.Width - 1), Math.Max(1, sel.Height - 1));
        }
        if (_hover >= 0 && _hover != _selected && TryRect(_hover, out var hov))
        {
            using var p = new Pen(Color.White, 1);
            e.Graphics.DrawRectangle(p, hov.X, hov.Y, Math.Max(1, hov.Width - 1), Math.Max(1, hov.Height - 1));
        }
    }

    private bool TryRect(int node, out RectangleF rect)
    {
        for (int i = _tiles.Count - 1; i >= 0; i--)
            if (_tiles[i].node == node) { rect = _tiles[i].rect; return true; }
        rect = default;
        return false;
    }

    // ------------------------------------------------------------------ input

    private int HitTest(Point p)
    {
        // later tiles are deeper, so walking backwards finds the most specific one
        for (int i = _tiles.Count - 1; i >= 0; i--)
            if (_tiles[i].rect.Contains(p)) return _tiles[i].node;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = HitTest(e.Location);
        if (h == _hover) return;
        _hover = h;
        NodeHovered?.Invoke(h);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover < 0) return;
        _hover = -1;
        NodeHovered?.Invoke(-1);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int h = HitTest(e.Location);
        if (h < 0) return;
        _selected = h;
        NodeSelected?.Invoke(h);
        Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        int h = HitTest(e.Location);
        if (h >= 0) NodeActivated?.Invoke(h);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _bmp?.Dispose();
        base.Dispose(disposing);
    }
}
