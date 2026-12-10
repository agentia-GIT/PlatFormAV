using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PlatFormAV.Core.Models;

namespace PlatFormAV.App;

/// <summary>
/// Retour écran : compose les pistes vidéo sous la tête de lecture dans l'image finale.
/// Avec recompression, le clip sélectionné se déplace (glisser) et se redimensionne (coins, molette).
/// </summary>
public sealed class PreviewStage : FrameworkElement
{
    public sealed record Layer(string ClipId, BitmapSource Image);

    public Project Project { get; set; } = new();
    public List<Layer> Layers { get; } = new();
    public double CanvasW { get; private set; } = 1920;
    public double CanvasH { get; private set; } = 1080;
    /// <summary>Vrai en mode recompression : déplacement et redimensionnement autorisés.</summary>
    public bool Editable { get; set; }

    public event Action? TransformBegin;
    public event Action? TransformChanged;
    public event Action? TransformCommitted;
    /// <summary>Un clip a été cliqué dans le retour écran (id du clip).</summary>
    public event Action<string>? ClipPicked;
    /// <summary>Clic sur un clip alors que l'édition est verrouillée (mode sans recompression).</summary>
    public event Action? LockedEditAttempt;

    private string? _selected;
    public string? SelectedClipId
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; InvalidateVisual(); }
    }

    private enum Mode { None, Move, Resize }
    private Mode _mode;
    private Point _start;
    private double _startX, _startY, _startScale, _startDist;
    private Point _center;
    private bool _mutated;
    private bool _snapV, _snapH;

    private static readonly Brush CanvasBrush = Frozen(new SolidColorBrush(Color.FromRgb(0, 0, 0)));
    private static readonly Pen CanvasPen = FrozenPen(Color.FromRgb(0x2D, 0x34, 0x46), 1);
    private static readonly Pen SelPen = FrozenPen(Color.FromRgb(0x35, 0xE0, 0xC8), 1.5);
    private static readonly Pen GhostPen = new(new SolidColorBrush(Color.FromArgb(120, 0x8B, 0x7B, 0xFF)), 1) { DashStyle = DashStyles.Dash };
    private static readonly Pen GuidePen = FrozenPen(Color.FromRgb(0xFF, 0xB4, 0x54), 1);
    private static readonly Brush HandleBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12)));
    private static readonly Pen HandlePen = FrozenPen(Color.FromRgb(0x35, 0xE0, 0xC8), 2);

    private static Brush Frozen(Brush b) { b.Freeze(); return b; }
    private static Pen FrozenPen(Color c, double w) { var p = new Pen(new SolidColorBrush(c), w); p.Freeze(); return p; }

    public PreviewStage()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Focusable = true;
    }

    public void SetLayers(IEnumerable<Layer> layers, double canvasW, double canvasH)
    {
        Layers.Clear();
        Layers.AddRange(layers);
        CanvasW = Math.Max(2, canvasW);
        CanvasH = Math.Max(2, canvasH);
        InvalidateVisual();
    }

    // ───────── Géométrie ─────────

    private Rect CanvasRect()
    {
        const double m = 14;
        var w = Math.Max(1, ActualWidth - 2 * m);
        var h = Math.Max(1, ActualHeight - 2 * m);
        var s = Math.Min(w / CanvasW, h / CanvasH);
        var cw = CanvasW * s;
        var ch = CanvasH * s;
        return new Rect((ActualWidth - cw) / 2, (ActualHeight - ch) / 2, cw, ch);
    }

    private Rect LayerRect(Layer l, Clip c, Rect cr)
    {
        var ia = (double)l.Image.PixelWidth / Math.Max(1, l.Image.PixelHeight);
        var ca = CanvasW / CanvasH;
        double fw, fh;
        if (ia >= ca) { fw = cr.Width; fh = fw / ia; }
        else { fh = cr.Height; fw = fh * ia; }
        // Hors recompression, le placement n'est pas appliqué à l'export : on montre les vidéos à pleine image.
        var scale = Editable ? c.Scale : 1;
        fw *= scale;
        fh *= scale;
        var cx = cr.X + (Editable ? c.PosX : 0.5) * cr.Width;
        var cy = cr.Y + (Editable ? c.PosY : 0.5) * cr.Height;
        return new Rect(cx - fw / 2, cy - fh / 2, fw, fh);
    }

    private Layer? Selected() => _selected == null ? null : Layers.FirstOrDefault(l => l.ClipId == _selected);

    private static Rect[] Handles(Rect r)
    {
        const double s = 10;
        return new[]
        {
            new Rect(r.Left - s / 2, r.Top - s / 2, s, s), new Rect(r.Right - s / 2, r.Top - s / 2, s, s),
            new Rect(r.Left - s / 2, r.Bottom - s / 2, s, s), new Rect(r.Right - s / 2, r.Bottom - s / 2, s, s),
        };
    }

    // ───────── Rendu ─────────

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (Layers.Count == 0) return;
        var cr = CanvasRect();
        dc.DrawRoundedRectangle(CanvasBrush, CanvasPen, cr, 4, 4);

        dc.PushClip(new RectangleGeometry(cr));
        foreach (var l in Layers)
        {
            var c = Project.FindClip(l.ClipId);
            if (c == null) continue;
            dc.DrawImage(l.Image, LayerRect(l, c, cr));
        }
        if (_snapV) dc.DrawLine(GuidePen, new Point(cr.X + cr.Width / 2, cr.Y), new Point(cr.X + cr.Width / 2, cr.Bottom));
        if (_snapH) dc.DrawLine(GuidePen, new Point(cr.X, cr.Y + cr.Height / 2), new Point(cr.Right, cr.Y + cr.Height / 2));
        dc.Pop();

        var sel = Selected();
        var sc = sel == null ? null : Project.FindClip(sel.ClipId);
        if (sel != null && sc != null)
        {
            var r = LayerRect(sel, sc, cr);
            dc.DrawRectangle(null, Editable ? SelPen : GhostPen, r);
            if (Editable)
                foreach (var h in Handles(r)) dc.DrawRoundedRectangle(HandleBrush, HandlePen, h, 3, 3);
        }
    }

    // ───────── Souris ─────────

    private Layer? PickAt(Point p, Rect cr)
    {
        for (var i = Layers.Count - 1; i >= 0; i--)
        {
            var c = Project.FindClip(Layers[i].ClipId);
            if (c != null && LayerRect(Layers[i], c, cr).Contains(p)) return Layers[i];
        }
        return null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (Layers.Count == 0) return;
        var p = e.GetPosition(this);
        var cr = CanvasRect();

        var sel = Selected();
        var sc = sel == null ? null : Project.FindClip(sel.ClipId);
        if (Editable && sel != null && sc != null)
        {
            var r = LayerRect(sel, sc, cr);
            if (Handles(r).Any(h => h.Contains(p)))
            {
                _mode = Mode.Resize;
                _center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                _start = p;
                _startScale = sc.Scale;
                _startDist = Math.Max(4, (p - _center).Length);
                _mutated = false;
                CaptureMouse();
                return;
            }
        }

        var hit = PickAt(p, cr);
        if (hit == null) return;
        var hc = Project.FindClip(hit.ClipId);
        if (hc == null) return;
        if (hit.ClipId != _selected)
        {
            SelectedClipId = hit.ClipId;
            ClipPicked?.Invoke(hit.ClipId);
        }

        if (!Editable) { LockedEditAttempt?.Invoke(); return; }

        if (e.ClickCount == 2)
        {
            TransformBegin?.Invoke();
            hc.PosX = 0.5; hc.PosY = 0.5; hc.Scale = 1;
            TransformChanged?.Invoke();
            TransformCommitted?.Invoke();
            InvalidateVisual();
            return;
        }

        _mode = Mode.Move;
        _start = p;
        _startX = hc.PosX;
        _startY = hc.PosY;
        _mutated = false;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        var cr = CanvasRect();

        if (_mode == Mode.None)
        {
            Cursor = Cursors.Arrow;
            if (!Editable || Layers.Count == 0) return;
            var sel = Selected();
            var sc = sel == null ? null : Project.FindClip(sel.ClipId);
            if (sel != null && sc != null)
            {
                var r = LayerRect(sel, sc, cr);
                var hs = Handles(r);
                for (var i = 0; i < hs.Length; i++)
                    if (hs[i].Contains(p)) { Cursor = i is 0 or 3 ? Cursors.SizeNWSE : Cursors.SizeNESW; return; }
                if (r.Contains(p)) Cursor = Cursors.SizeAll;
            }
            else if (PickAt(p, cr) != null) Cursor = Cursors.Hand;
            return;
        }

        var c = _selected == null ? null : Project.FindClip(_selected);
        if (c == null) return;
        if (!_mutated) { _mutated = true; TransformBegin?.Invoke(); }

        if (_mode == Mode.Move)
        {
            var nx = _startX + (p.X - _start.X) / cr.Width;
            var ny = _startY + (p.Y - _start.Y) / cr.Height;
            _snapV = Math.Abs(nx - 0.5) * cr.Width < 6;
            _snapH = Math.Abs(ny - 0.5) * cr.Height < 6;
            if (_snapV) nx = 0.5;
            if (_snapH) ny = 0.5;
            c.PosX = Math.Clamp(nx, -0.5, 1.5);
            c.PosY = Math.Clamp(ny, -0.5, 1.5);
        }
        else
        {
            var d = (p - _center).Length;
            var ns = _startScale * d / _startDist;
            if (Math.Abs(ns - 1) < 0.03) ns = 1;
            c.Scale = Math.Clamp(ns, 0.05, 5);
        }
        TransformChanged?.Invoke();
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_mode == Mode.None) return;
        var mutated = _mutated;
        _mode = Mode.None;
        _mutated = false;
        _snapV = _snapH = false;
        ReleaseMouseCapture();
        InvalidateVisual();
        if (mutated) TransformCommitted?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Editable || _selected == null) return;
        var c = Project.FindClip(_selected);
        if (c == null) return;
        TransformBegin?.Invoke();
        c.Scale = Math.Clamp(c.Scale * Math.Pow(1.05, e.Delta / 120.0), 0.05, 5);
        if (Math.Abs(c.Scale - 1) < 0.02) c.Scale = 1;
        TransformChanged?.Invoke();
        TransformCommitted?.Invoke();
        InvalidateVisual();
        e.Handled = true;
    }
}
