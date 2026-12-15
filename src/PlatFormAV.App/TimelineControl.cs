using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PlatFormAV.Core.Editing;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.App;

/// <summary>Table de montage multi-pistes : règle, pistes, clips, images clés, tête de lecture.</summary>
public sealed class TimelineControl : FrameworkElement
{
    public const double HeaderW = 128, RulerH = 28, VideoH = 60, AudioH = 48, SubH = 48, RowGap = 4;

    public Project Project { get; set; } = new();
    public double Zoom { get; private set; } = 60;       // pixels par seconde
    public double Offset { get; private set; }           // seconde affichée à gauche
    public double Playhead { get; private set; }
    public HashSet<string> Selection { get; } = new();
    public bool SnapEdges { get; set; } = true;
    public bool SnapKeyframes { get; set; }
    /// <summary>Cadence de l'image (pour caler les positions sur la grille des images).</summary>
    public double Fps { get; set; } = 25;
    private double? _guide;
    public Func<MediaSource, int, KeyframeIndex?>? Keyframes { get; set; }

    public event Action<double>? PlayheadMoved;
    public event Action? SelectionChanged;
    public event Action? EditBegin;
    public event Action? EditCommitted;
    public event Action? ViewChanged;
    /// <summary>Clic sur la croix d'une piste supprimable (autre que V1/A1).</summary>
    public event Action<Track>? TrackRemoveRequested;

    private enum Drag { None, Scrub, Move, TrimStart, TrimEnd }
    private Drag _drag;
    private double _dragStartTime;
    private double _applied;
    private string? _dragClipId;
    private bool _mutated;

    public TimelineControl()
    {
        Focusable = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    // ───────── Géométrie ─────────

    private sealed record Row(Track Track, double Y, double H);

    private List<Row> Rows()
    {
        var rows = new List<Row>();
        double y = RulerH + RowGap;
        foreach (var t in Project.Tracks.Where(t => t.Kind == TrackKind.Video).Reverse())
        {
            rows.Add(new Row(t, y, VideoH));
            y += VideoH + RowGap;
        }
        foreach (var t in Project.Tracks.Where(t => t.Kind == TrackKind.Audio))
        {
            rows.Add(new Row(t, y, AudioH));
            y += AudioH + RowGap;
        }
        foreach (var t in Project.Tracks.Where(t => t.Kind == TrackKind.Subtitle))
        {
            rows.Add(new Row(t, y, SubH));
            y += SubH + RowGap;
        }
        return rows;
    }

    public double TimeToX(double t) => HeaderW + (t - Offset) * Zoom;
    public double XToTime(double x) => (x - HeaderW) / Zoom + Offset;

    protected override Size MeasureOverride(Size available)
    {
        var h = RulerH + RowGap + Rows().Sum(r => r.H + RowGap) + 24;
        return new Size(double.IsInfinity(available.Width) ? 800 : available.Width, Math.Max(h, 160));
    }

    public void Refresh()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void SetPlayhead(double t, bool raise = false)
    {
        Playhead = Math.Max(0, t);
        InvalidateVisual();
        if (raise) PlayheadMoved?.Invoke(Playhead);
    }

    public void SetView(double zoom, double offset)
    {
        Zoom = Math.Clamp(zoom, 1, 3000);
        Offset = Math.Max(0, offset);
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    /// <summary>Zoom toujours centré sur la tête de lecture (ramenée dans la zone visible si elle en est sortie).</summary>
    public void ZoomBy(double factor)
    {
        var ax = Math.Clamp(TimeToX(Playhead), HeaderW + 20, Math.Max(HeaderW + 21, ActualWidth - 20));
        var t = XToTime(ax);
        var z = Math.Clamp(Zoom * factor, 1, 3000);
        SetView(z, t - (ax - HeaderW) / z);
    }

    public void FitToProject()
    {
        var d = Math.Max(5, Project.Duration);
        var z = Math.Max(1, (ActualWidth - HeaderW - 30) / d);
        SetView(z, 0);
    }

    public void EnsurePlayheadVisible()
    {
        var x = TimeToX(Playhead);
        if (x < HeaderW + 10 || x > ActualWidth - 20) SetView(Zoom, Playhead - (ActualWidth - HeaderW) * 0.25 / Zoom);
    }

    public void SelectOnly(IEnumerable<string> ids)
    {
        Selection.Clear();
        foreach (var i in ids) Selection.Add(i);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    // ───────── Rendu ─────────

    // Palette alignée sur Theme.xaml (violet #8B7BFF → turquoise #35E0C8)
    private static readonly Brush BgBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x0D, 0x10, 0x17)));
    private static readonly Brush RowBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x11, 0x15, 0x1E)));
    private static readonly Brush RowAltBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x0F, 0x12, 0x1A)));
    private static readonly Brush HeaderBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x1D)));
    private static readonly Brush ChipBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x22, 0x2A, 0x3D)));
    private static readonly Brush VideoBrush = Frozen(Grad(Color.FromRgb(0x6A, 0x58, 0xF0), Color.FromRgb(0x3B, 0x33, 0x9C)));
    private static readonly Brush SubBrush = Frozen(Grad(Color.FromRgb(0xF2, 0xA6, 0x3B), Color.FromRgb(0xA8, 0x62, 0x14)));
    private static readonly Brush AudioBrush = Frozen(Grad(Color.FromRgb(0x2B, 0xC9, 0xB0), Color.FromRgb(0x14, 0x7A, 0x72)));
    private static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE7, 0xEA, 0xF3)));
    private static readonly Brush ClipTextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly Brush ClipSubBrush = Frozen(new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)));
    private static readonly Brush MutedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x8C, 0x94, 0xAA)));
    private static readonly Brush AccentBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x35, 0xE0, 0xC8)));
    private static readonly Brush PlayBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x35, 0xE0, 0xC8)));
    private static readonly Brush PlayGlowBrush = Frozen(new SolidColorBrush(Color.FromArgb(46, 0x35, 0xE0, 0xC8)));
    private static readonly Brush MuteOnBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x7A, 0x2C, 0x40)));
    private static readonly Pen GridPen = FrozenPen(Color.FromRgb(0x23, 0x28, 0x37), 1);
    private static readonly Pen KeyPen = FrozenPen(Color.FromArgb(170, 255, 214, 102), 1);
    private static readonly Pen SelPen = FrozenPen(Color.FromRgb(0x35, 0xE0, 0xC8), 2);
    private static readonly Pen LinkPen = new(new SolidColorBrush(Color.FromRgb(0x8B, 0x7B, 0xFF)), 1) { DashStyle = DashStyles.Dash };
    private static readonly Pen GuidePen = FrozenPen(Color.FromRgb(0xFF, 0xB4, 0x54), 1.5);
    private static readonly Pen EdgePen = FrozenPen(Color.FromRgb(0x4A, 0x52, 0x66), 1);

    private static LinearGradientBrush Grad(Color top, Color bottom) =>
        new(top, bottom, 90);
    private static Brush Frozen(Brush b) { b.Freeze(); return b; }
    private static readonly Typeface Face = new("Segoe UI");

    private static Pen FrozenPen(Color c, double w) { var p = new Pen(new SolidColorBrush(c), w); p.Freeze(); return p; }

    private FormattedText Txt(string s, double size, Brush b, double maxW = double.PositiveInfinity)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, b,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        if (!double.IsInfinity(maxW) && !double.IsNaN(maxW)) ft.MaxTextWidth = Math.Clamp(maxW, 1, 1_000_000); // WPF refuse > ~3,5 M px (clips très larges en zoom fort)
        return ft;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));
        var rows = Rows();

        // Zone des pistes (coupée à droite des en-têtes)
        dc.PushClip(new RectangleGeometry(new Rect(HeaderW, 0, Math.Max(0, w - HeaderW), h)));
        for (var i = 0; i < rows.Count; i++) dc.DrawRectangle(i % 2 == 0 ? RowBrush : RowAltBrush, null, new Rect(HeaderW, rows[i].Y, w, rows[i].H));
        DrawRulerAndGrid(dc, w, h);
        foreach (var r in rows) DrawClips(dc, r, w);
        if (_guide is { } gt)
        {
            var gx = TimeToX(gt);
            if (gx >= HeaderW && gx <= w) dc.DrawLine(GuidePen, new Point(gx, RulerH), new Point(gx, h));
        }
        // Tête de lecture
        var px = TimeToX(Playhead);
        if (px >= HeaderW && px <= w)
        {
            dc.DrawRectangle(PlayGlowBrush, null, new Rect(px - 4, 0, 8, h));
            dc.DrawLine(new Pen(PlayBrush, 2), new Point(px, 0), new Point(px, h));
            var tri = new StreamGeometry();
            using (var g = tri.Open())
            {
                g.BeginFigure(new Point(px - 6, 0), true, true);
                g.LineTo(new Point(px + 6, 0), true, false);
                g.LineTo(new Point(px, 10), true, false);
            }
            dc.DrawGeometry(PlayBrush, null, tri);
        }
        dc.Pop();

        // En-têtes de pistes
        dc.DrawRectangle(HeaderBrush, null, new Rect(0, 0, HeaderW, h));
        dc.DrawLine(GridPen, new Point(HeaderW, 0), new Point(HeaderW, h));
        foreach (var r in rows)
        {
            dc.DrawRoundedRectangle(HeaderBrush, GridPen, new Rect(4, r.Y + 1, HeaderW - 10, r.H - 2), 8, 8);
            dc.DrawText(Txt(r.Track.Name, 13, r.Track.Muted ? MutedBrush : TextBrush), new Point(10, r.Y + 6));
            dc.DrawText(Txt(r.Track.Kind == TrackKind.Video ? "Vidéo" : r.Track.Kind == TrackKind.Subtitle ? "Sous-titres" : "Audio", 10, MutedBrush), new Point(10, r.Y + 24));
            var mute = MuteRect(r);
            dc.DrawRoundedRectangle(r.Track.Muted ? MuteOnBrush : ChipBrush, null, mute, 7, 7);
            dc.DrawText(Txt("M", 11, TextBrush), new Point(mute.X + 6, mute.Y + 3));
            if (CanRemove(r.Track))
            {
                var del = DelRect(r);
                dc.DrawRoundedRectangle(ChipBrush, null, del, 7, 7);
                dc.DrawText(Txt("✕", 10, MutedBrush), new Point(del.X + 6, del.Y + 2));
            }
        }
        dc.DrawRectangle(HeaderBrush, null, new Rect(0, 0, HeaderW, RulerH));
        dc.DrawText(Txt(Fmt.Timecode(Playhead, CurrentFps()), 12, AccentBrush), new Point(10, 6));
    }

    private double CurrentFps() =>
        Project.Fps > 0 ? Project.Fps : Project.Sources.SelectMany(s => s.Streams).Where(s => s.Kind == TrackKind.Video).Select(s => s.Fps).FirstOrDefault(f => f > 0) is { } f and > 0 ? f : 25;

    private static Rect MuteRect(Row r) => new(HeaderW - 34, r.Y + 6, 22, 20);
    private static Rect DelRect(Row r) => new(HeaderW - 34, r.Y + r.H - 24, 22, 18);
    private bool CanRemove(Track t) => TimelineEditor.CanRemoveTrack(Project, t);

    private void DrawRulerAndGrid(DrawingContext dc, double w, double h)
    {
        dc.DrawRectangle(HeaderBrush, null, new Rect(HeaderW, 0, w, RulerH));
        double[] steps = { 0.04, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600 };
        var step = steps.FirstOrDefault(s => s * Zoom >= 80);
        if (step == 0) step = 3600;
        var t0 = Math.Floor(Offset / step) * step;
        var fps = CurrentFps();
        for (var t = t0; TimeToX(t) <= w; t += step)
        {
            var x = TimeToX(t);
            if (x < HeaderW) continue;
            dc.DrawLine(GridPen, new Point(x, RulerH - 8), new Point(x, h));
            dc.DrawText(Txt(Fmt.Timecode(t, fps), 10, MutedBrush), new Point(x + 3, 6));
            var sub = step / 5;
            for (int i = 1; i < 5; i++)
            {
                var sx = TimeToX(t + sub * i);
                if (sx >= HeaderW) dc.DrawLine(GridPen, new Point(sx, RulerH - 4), new Point(sx, RulerH));
            }
        }
        dc.DrawLine(GridPen, new Point(HeaderW, RulerH), new Point(w, RulerH));
    }

    private void DrawClips(DrawingContext dc, Row r, double w)
    {
        var selGroups = Project.AllClips.Where(c => Selection.Contains(c.Id)).Select(c => c.GroupId).ToHashSet();
        foreach (var c in r.Track.Clips)
        {
            var x1 = TimeToX(c.TimelineStart);
            var x2 = TimeToX(c.End);
            if (x2 < HeaderW || x1 > w) continue;
            var rect = new Rect(x1, r.Y + 1, Math.Max(2, x2 - x1), r.H - 2);
            var baseBrush = r.Track.Kind == TrackKind.Video ? VideoBrush : r.Track.Kind == TrackKind.Subtitle ? SubBrush : AudioBrush;
            dc.PushOpacity(r.Track.Muted ? 0.4 : 1.0);
            dc.DrawRoundedRectangle(baseBrush, EdgePen, rect, 6, 6);

            if (r.Track.Kind == TrackKind.Video && Keyframes != null && rect.Width > 30)
            {
                var src = Project.Source(c.SourceId);
                var ki = src == null ? null : Keyframes(src, c.StreamIndex);
                if (ki != null) DrawKeyframes(dc, ki, c, rect, w);
            }

            var label = c.Name + (Math.Abs(c.GainDb) > 0.001 ? $"  ({c.GainDb:+0.#;-0.#} dB)" : "") + (c.HasSpeed ? $"  ×{c.Speed:0.##}" : "");
            if (rect.Width > 24)
            {
                dc.PushClip(new RectangleGeometry(rect));
                dc.DrawText(Txt(label, 11, ClipTextBrush, rect.Width - 8), new Point(Math.Max(rect.X, HeaderW) + 5, rect.Y + 4));
                dc.DrawText(Txt(Fmt.Timecode(c.Length, CurrentFps()), 10, ClipSubBrush, rect.Width - 8), new Point(Math.Max(rect.X, HeaderW) + 5, rect.Y + 20));
                dc.Pop();
            }
            if (Selection.Contains(c.Id)) dc.DrawRoundedRectangle(null, SelPen, rect, 6, 6);
            else if (selGroups.Contains(c.GroupId)) dc.DrawRoundedRectangle(null, LinkPen, rect, 6, 6);
            dc.Pop();
        }
    }

    private void DrawKeyframes(DrawingContext dc, KeyframeIndex ki, Clip c, Rect rect, double w)
    {
        var times = ki.Times;
        var lo = Array.BinarySearch(times, c.SourceIn);
        if (lo < 0) lo = ~lo;
        double lastX = double.NegativeInfinity;
        for (int i = lo; i < times.Length && times[i] < c.SourceOut; i++)
        {
            var x = TimeToX(c.TlAt(times[i]));
            if (x > w) break;
            if (x < HeaderW || x - lastX < 4) continue;
            dc.DrawLine(KeyPen, new Point(x, rect.Bottom - 9), new Point(x, rect.Bottom - 1));
            lastX = x;
        }
    }

    // ───────── Souris ─────────

    private enum Part { Body, Start, End }

    private (Clip? Clip, Row? Row, Part Part) HitClip(Point p)
    {
        foreach (var r in Rows())
        {
            if (p.Y < r.Y || p.Y > r.Y + r.H) continue;
            foreach (var c in r.Track.Clips)
            {
                var x1 = TimeToX(c.TimelineStart);
                var x2 = TimeToX(c.End);
                if (p.X < x1 - 2 || p.X > x2 + 2) continue;
                var edge = Math.Min(7, (x2 - x1) / 3);
                var part = p.X <= x1 + edge ? Part.Start : p.X >= x2 - edge ? Part.End : Part.Body;
                return (c, r, part);
            }
            return (null, r, Part.Body);
        }
        return (null, null, Part.Body);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var p = e.GetPosition(this);

        if (p.X >= HeaderW && p.Y < RulerH)
        {
            _drag = Drag.Scrub;
            CaptureMouse();
            SetPlayhead(Math.Max(0, XToTime(p.X)), true);
            return;
        }

        if (p.X < HeaderW)
        {
            foreach (var r in Rows())
            {
                if (CanRemove(r.Track) && DelRect(r).Contains(p))
                {
                    TrackRemoveRequested?.Invoke(r.Track);
                    return;
                }
                if (MuteRect(r).Contains(p))
                {
                    EditBegin?.Invoke();
                    r.Track.Muted = !r.Track.Muted;
                    EditCommitted?.Invoke();
                    InvalidateVisual();
                    return;
                }
            }
            return;
        }

        var (clip, _, part) = HitClip(p);
        if (clip == null)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control && Selection.Count > 0) SelectOnly(Array.Empty<string>());
            SetPlayhead(Math.Max(0, XToTime(p.X)), true);
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!Selection.Remove(clip.Id)) Selection.Add(clip.Id);
            SelectionChanged?.Invoke();
            InvalidateVisual();
        }
        else if (!Selection.Contains(clip.Id)) SelectOnly(new[] { clip.Id });

        _dragClipId = clip.Id;
        _dragStartTime = XToTime(p.X);
        _applied = 0;
        _mutated = false;
        _drag = part == Part.Start ? Drag.TrimStart : part == Part.End ? Drag.TrimEnd : Drag.Move;
        CaptureMouse();
    }

    protected override void OnContextMenuOpening(System.Windows.Controls.ContextMenuEventArgs e)
    {
        var p = Mouse.GetPosition(this);
        if (p.X < HeaderW || HitClip(p).Clip == null) e.Handled = true;
        base.OnContextMenuOpening(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var p = e.GetPosition(this);
        if (p.X < HeaderW) { e.Handled = true; return; }
        var (clip, _, _) = HitClip(p);
        if (clip == null) { e.Handled = true; return; }   // pas de menu hors d'un clip
        if (!Selection.Contains(clip.Id)) SelectOnly(new[] { clip.Id });
        Focus();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);

        if (_drag == Drag.None)
        {
            var (c, _, part) = HitClip(p);
            Cursor = c != null && part != Part.Body ? Cursors.SizeWE : Cursors.Arrow;
            return;
        }

        var thr = 10 / Zoom;
        switch (_drag)
        {
            case Drag.Scrub:
                SetPlayhead(Math.Max(0, XToTime(p.X)), true);
                break;

            case Drag.Move:
            {
                var primary = Project.FindClip(_dragClipId ?? "");
                if (primary == null) return;
                var ids = Selection.ToList();
                var desired = XToTime(p.X) - _dragStartTime;
                var s0 = primary.TimelineStart - _applied + desired;   // début visé du clip saisi
                double? guide = null;
                if (SnapEdges)
                {
                    var pts = TimelineEditor.SnapPoints(Project, ids, Playhead);
                    var cand1 = TimelineEditor.Snap(s0, pts, thr);
                    var cand2 = TimelineEditor.Snap(s0 + primary.Length, pts, thr) - primary.Length;
                    var d1 = Math.Abs(cand1 - s0);
                    var d2 = Math.Abs(cand2 - s0);
                    if (Math.Min(d1, d2) <= thr)
                    {
                        var best = d1 <= d2 ? cand1 : cand2;
                        guide = d1 <= d2 ? cand1 : cand2 + primary.Length;
                        desired += best - s0;
                        s0 = best;
                    }
                }
                if (guide == null && Fps > 0)
                {
                    // Sans aimant : position calée sur la grille des images.
                    var q = Math.Round(s0 * Fps) / Fps;
                    desired += q - s0;
                }
                _guide = guide;

                // Changement de piste : la piste de même type sous la souris.
                Track? target = null;
                var cur = Project.TrackOf(primary);
                var row = Rows().FirstOrDefault(r => p.Y >= r.Y && p.Y <= r.Y + r.H);
                if (row != null && cur != null && row.Track != cur && row.Track.Kind == cur.Kind) target = row.Track;

                var step = desired - _applied;
                if (Math.Abs(step) < 1e-9 && target == null) { InvalidateVisual(); return; }
                BeginMutation();
                if (TimelineEditor.Move(Project, ids, step, target))
                {
                    _applied = desired;
                    InvalidateVisual();
                    InvalidateMeasure();
                }
                break;
            }

            case Drag.TrimStart:
            case Drag.TrimEnd:
            {
                var clip = Project.FindClip(_dragClipId ?? "");
                if (clip == null) return;
                var t = Math.Max(0, XToTime(p.X));
                var snapped = false;
                _guide = null;
                if (SnapEdges)
                {
                    var pts = TimelineEditor.SnapPoints(Project, new[] { clip.Id }, Playhead);
                    var st = TimelineEditor.Snap(t, pts, thr);
                    snapped = Math.Abs(st - t) <= thr && pts.Any(x => Math.Abs(x - st) < 1e-9);
                    if (snapped) { t = st; _guide = st; }
                }
                if (!snapped && SnapKeyframes && Project.TrackOf(clip)?.Kind == TrackKind.Video && Keyframes != null)
                {
                    var src = Project.Source(clip.SourceId);
                    var ki = src == null ? null : Keyframes(src, clip.StreamIndex);
                    if (ki != null && ki.Times.Length > 0)
                    {
                        var srcT = clip.SrcAt(t);
                        var k = ki.Nearest(srcT);
                        if (Math.Abs(k - srcT) <= 12 / Zoom) { t = clip.TlAt(k); _guide = t; snapped = true; }
                    }
                }
                if (!snapped && Fps > 0) t = Math.Round(t * Fps) / Fps;
                BeginMutation();
                if (TimelineEditor.Trim(Project, clip.Id, _drag == Drag.TrimStart ? TrimEdge.Start : TrimEdge.End, t))
                {
                    InvalidateVisual();
                    InvalidateMeasure();
                }
                break;
            }
        }
    }

    private void BeginMutation()
    {
        if (_mutated) return;
        _mutated = true;
        EditBegin?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag != Drag.None)
        {
            var mutated = _mutated;
            _drag = Drag.None;
            _mutated = false;
            _guide = null;
            ReleaseMouseCapture();
            InvalidateVisual();
            if (mutated) EditCommitted?.Invoke();
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            ZoomBy(Math.Pow(1.2, e.Delta / 120.0));
        }
        else
        {
            SetView(Zoom, Offset - e.Delta / 120.0 * 120 / Zoom);
        }
        e.Handled = true;
    }
}
