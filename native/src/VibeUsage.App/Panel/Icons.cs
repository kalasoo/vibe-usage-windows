using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.Display;
using Windows.Foundation;
using Windows.UI;

namespace VibeUsage.App.Panel;

/// <summary>Geometry helpers. Angles are degrees clockwise from 12 o'clock, like the Mac code's rotations.</summary>
internal static class Geo
{
    public static Point Polar(double cx, double cy, double r, double deg)
    {
        double a = deg * Math.PI / 180;
        return new Point(cx + r * Math.Sin(a), cy - r * Math.Cos(a));
    }

    public static PathFigure Poly(bool closed, params double[] xy)
    {
        var f = new PathFigure { StartPoint = new Point(xy[0], xy[1]), IsClosed = closed, IsFilled = closed };
        for (int i = 2; i + 1 < xy.Length; i += 2) f.Segments.Add(new LineSegment { Point = new Point(xy[i], xy[i + 1]) });
        return f;
    }

    public static PathGeometry Geometry(params PathFigure[] figures)
    {
        var g = new PathGeometry();
        foreach (var f in figures) g.Figures.Add(f);
        return g;
    }

    public static PathGeometry Arc(double cx, double cy, double r, double startDeg, double endDeg)
    {
        var f = new PathFigure { StartPoint = Polar(cx, cy, r, startDeg), IsClosed = false, IsFilled = false };
        f.Segments.Add(new ArcSegment
        {
            Point = Polar(cx, cy, r, endDeg),
            Size = new Size(r, r),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = endDeg - startDeg > 180,
        });
        return Geometry(f);
    }

    public static Path Stroke(Geometry g, Brush brush, double thickness, PenLineCap cap = PenLineCap.Round) => new()
    {
        Data = g,
        Stroke = brush,
        StrokeThickness = thickness,
        StrokeStartLineCap = cap,
        StrokeEndLineCap = cap,
        StrokeLineJoin = PenLineJoin.Round,
    };

    /// <summary>Path markup read by <see cref="PathMarkup"/> as a XAML geometry (a new one each call: geometries can't be shared).</summary>
    public static PathGeometry FromMarkup(string markup)
    {
        var data = PathMarkup.Parse(markup);
        var g = new PathGeometry { FillRule = data.EvenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
        foreach (var figure in data.Figures)
        {
            var f = new PathFigure { StartPoint = P(figure.Start), IsClosed = figure.Closed, IsFilled = true };
            foreach (var segment in figure.Segments)
            {
                f.Segments.Add(segment switch
                {
                    PathSegmentData.Cubic c => new BezierSegment { Point1 = P(c.Control1), Point2 = P(c.Control2), Point3 = P(c.To) },
                    PathSegmentData.Arc a => new ArcSegment
                    {
                        Point = P(a.To),
                        Size = new Size(a.RadiusX, a.RadiusY),
                        RotationAngle = a.Rotation,
                        IsLargeArc = a.LargeArc,
                        SweepDirection = a.Clockwise ? SweepDirection.Clockwise : SweepDirection.Counterclockwise,
                    },
                    _ => new LineSegment { Point = P(segment.To) },
                });
            }
            g.Figures.Add(f);
        }
        return g;
    }

    private static Point P(PathPoint p) => new(p.X, p.Y);
}

/// <summary>Small marks for the panel and settings, drawn after the Mac's SF Symbols at the same sizes.</summary>
internal static class Icons
{
    private static Canvas Box(double w, double h, params UIElement[] children)
    {
        var c = new Canvas { Width = w, Height = h, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        foreach (var ch in children) c.Children.Add(ch);
        return c;
    }

    /// <summary>SF "arrow.up.right" at 7 pt bold.</summary>
    public static Canvas ArrowUpRight(Brush brush) => Box(6, 6,
        Geo.Stroke(Geo.Geometry(Geo.Poly(false, 0.8, 5.2, 5.2, 0.8), Geo.Poly(false, 1.7, 0.8, 5.2, 0.8, 5.2, 4.3)), brush, 1.15));

    /// <summary>SF "menubar.rectangle", with the divider just below the top edge.</summary>
    public static Canvas MenuBar(Brush brush) => Box(14, 14,
        Geo.Stroke(Geo.FromMarkup("M2.6 2.1 H11.4 Q13.2 2.1 13.2 3.9 V10.1 Q13.2 11.9 11.4 11.9 H2.6 Q.8 11.9 .8 10.1 V3.9 Q.8 2.1 2.6 2.1 Z M1 4.7 H13"), brush, 1.1));

    /// <summary>SF "gauge.open.with.lines.needle.33percent": 270° scale, open at the bottom.</summary>
    public static Canvas Gauge(Brush brush)
    {
        const double cx = 7, cy = 7.8, radius = 5.9;
        var dial = Geo.Arc(cx, cy, radius, -135, 135);
        // Leave space at the 33% tick for the needle tip.
        int[] ticks = [-135, -90, 0, 45, 90, 135];
        foreach (int angle in ticks)
        {
            var outer = Geo.Polar(cx, cy, radius, angle);
            var inner = Geo.Polar(cx, cy, radius - 1.4, angle);
            dial.Figures.Add(Geo.Poly(false, outer.X, outer.Y, inner.X, inner.Y));
        }
        var tip = Geo.Polar(cx, cy, 4.1, -45);
        dial.Figures.Add(Geo.Poly(false, cx, cy, tip.X, tip.Y));
        return Box(14, 14, Geo.Stroke(dial, brush, 1.15), Dot(cx, cy, 1.25, brush));
    }

    /// <summary>SF "folder": raised tab on the left, with the front lip below it.</summary>
    public static Canvas Folder(Brush brush) => Box(14, 14,
        Geo.Stroke(Geo.FromMarkup("M2.2 2.6 H4.7 Q5.2 2.6 5.6 3 L6.6 4 H11.8 Q13.2 4 13.2 5.4 V10.6 Q13.2 12 11.8 12 H2.2 Q.8 12 .8 10.6 V4 Q.8 2.6 2.2 2.6 Z M1.2 5.9 H12.8"), brush, 1.15));

    private const string Circle = "M7 1 A6 6 0 0 1 7 13 A6 6 0 0 1 7 1 Z";

    private static Ellipse Dot(double cx, double cy, double radius, Brush brush)
    {
        var dot = new Ellipse { Width = 2 * radius, Height = 2 * radius, Fill = brush };
        Canvas.SetLeft(dot, cx - radius);
        Canvas.SetTop(dot, cy - radius);
        return dot;
    }

    /// <summary>SF "info.circle".</summary>
    public static Canvas Info(Brush brush) => Box(14, 14,
        Geo.Stroke(Geo.FromMarkup(Circle + " M6 6.4 H7.2 V10 M5.9 10 H8.5"), brush, 1.15), Dot(7, 4.35, .8, brush));

    /// <summary>SF "globe", for the website link.</summary>
    public static Canvas Globe(Brush brush) => Box(14, 14,
        Geo.Stroke(Geo.FromMarkup(Circle + " M7 1 A3 6 0 0 1 7 13 A3 6 0 0 1 7 1 Z M7 1 V13 M1 7 H13 M2.5 3.1 Q7 5.2 11.5 3.1 M2.5 10.9 Q7 8.8 11.5 10.9"), brush, 1.1));

    /// <summary>SF "square.on.square", with the back square occluded by the front one.</summary>
    public static Canvas Copy(Brush brush) => Box(11, 11,
        Geo.Stroke(Geo.FromMarkup("M3.6 7.4 H2 Q.8 7.4 .8 6.2 V2 Q.8 .8 2 .8 H6 Q7.2 .8 7.2 2 V3.5 M4.8 3.5 H9 Q10.2 3.5 10.2 4.7 V8.9 Q10.2 10.1 9 10.1 H4.8 Q3.6 10.1 3.6 8.9 V4.7 Q3.6 3.5 4.8 3.5 Z"), brush, 1.1));

    /// <summary>SF "chevron.down" / "chevron.up" at 8 pt semibold.</summary>
    public static Canvas Chevron(bool up, Brush brush, double width = 7)
    {
        double h = width * 0.55;
        var fig = up ? Geo.Poly(false, 0.6, h - 0.4, width / 2, 0.4, width - 0.6, h - 0.4)
                     : Geo.Poly(false, 0.6, 0.4, width / 2, h - 0.4, width - 0.6, 0.4);
        return Box(width, h, Geo.Stroke(Geo.Geometry(fig), brush, 1.25));
    }

    /// <summary>SF "arrow.up.arrow.down" at 9 pt semibold, in its 12 × 12 frame.</summary>
    public static Canvas Sort(Brush brush) => Box(12, 12,
        Geo.Stroke(Geo.Geometry(
            Geo.Poly(false, 3.6, 10.6, 3.6, 1.4), Geo.Poly(false, 1.3, 3.7, 3.6, 1.4, 5.9, 3.7),
            Geo.Poly(false, 8.4, 1.4, 8.4, 10.6), Geo.Poly(false, 6.1, 8.3, 8.4, 10.6, 10.7, 8.3)), brush, 1.2));

    /// <summary>SF "exclamationmark.circle" at 9.5 pt medium, in its 12 × 12 frame.</summary>
    public static Canvas Alert(Brush brush)
    {
        var ring = new Ellipse { Width = 10.6, Height = 10.6, Stroke = brush, StrokeThickness = 1.1 };
        Canvas.SetLeft(ring, 0.7);
        Canvas.SetTop(ring, 0.7);
        var dot = new Ellipse { Width = 1.4, Height = 1.4, Fill = brush };
        Canvas.SetLeft(dot, 5.3);
        Canvas.SetTop(dot, 8.0);
        return Box(12, 12, ring, Geo.Stroke(Geo.Geometry(Geo.Poly(false, 6, 3.3, 6, 6.6)), brush, 1.2), dot);
    }

    /// <summary>A glyph from the system icon font.</summary>
    public static FontIcon Fluent(string glyph, double size, Brush brush) => new()
    {
        Glyph = glyph,
        FontSize = size,
        Foreground = brush,
        IsTextScaleFactorEnabled = false,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        IsHitTestVisible = false,
    };

    public const string Gear = "\uE713";
    public const string Cancel = "\uE711";
    public const string Power = "\uE7E8";

    private static readonly Dictionary<Provider, string> MarkCache = [];

    /// <summary>A provider mark (24-unit Lobe path, even-odd) at the Mac's size for a <paramref name="slot"/>-wide box.</summary>
    public static FrameworkElement Mark(Provider provider, double slot, Brush brush)
    {
        if (!MarkCache.TryGetValue(provider, out var markup)) MarkCache[provider] = markup = ProviderMarks.Markup(provider);
        double drawn = ProviderMarks.DrawnSize(provider, slot);
        var holder = new Grid { Width = slot, Height = slot, IsHitTestVisible = false };
        if (markup.Length == 0) return holder;
        var inner = new Canvas { Width = 24, Height = 24 };
        inner.Children.Add(new Path { Data = Geo.FromMarkup(markup), Fill = brush });
        holder.Children.Add(new Viewbox
        {
            Width = drawn,
            Height = drawn,
            Child = inner,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return holder;
    }

    /// <summary>The design's spinner: a faint ring with a bright quarter arc, turning every 0.9 s.</summary>
    public static FrameworkElement Spinner(double size)
    {
        double lw = size * 2.4 / 24;
        double pad = size * 3.5 / 24;
        double r = (size - 2 * pad - lw) / 2;
        var g = new Grid { Width = size, Height = size, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Ellipse
        {
            Width = size - 2 * pad - lw,
            Height = size - 2 * pad - lw,
            Stroke = new SolidColorBrush(Theme.TextC(0.18)),
            StrokeThickness = lw,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var arcCanvas = new Canvas { Width = size, Height = size };
        arcCanvas.Children.Add(Geo.Stroke(Geo.Arc(size / 2, size / 2, r, 0, 90), new SolidColorBrush(Theme.TextC()), lw));
        g.Children.Add(arcCanvas);
        Spin(arcCanvas, size, 0.9);
        return g;
    }

    /// <summary>The classic footer uses a 12 DIP slot for its sync status, including the local-only state.</summary>
    public static Canvas ClassicSyncMark(bool busy, bool failed)
    {
        if (busy)
        {
            var ring = new Ellipse { Width = 12, Height = 12, StrokeThickness = 1.5,
                Stroke = Theme.Solid(Theme.Hex(0xFFFFFF, 0.25)) };
            var arc = Box(12, 12, Geo.Stroke(Geo.Arc(6, 6, 5.25, -45, 45),
                Theme.Solid(Theme.Hex(0xFFFFFF, 0.85)), 1.5, PenLineCap.Flat));
            Spin(arc, 12, 0.7);
            return Box(12, 12, ring, arc);
        }

        var fill = Theme.Solid(Theme.Hex(failed ? 0xEF4444u : 0x33CC80u));
        var ink = Theme.Solid(Theme.Hex(0x0A0A0A));
        var detail = failed ? Geo.Poly(false, 6, 4, 6, 6) : Geo.Poly(false, 4.5, 6, 5.5, 7, 7.5, 5);
        var mark = Box(12, 12, Dot(6, 6, 4.5, fill), Geo.Stroke(Geo.Geometry(detail), ink, 1));
        if (failed) mark.Children.Add(Dot(6, 8, 0.5, ink));
        return mark;
    }

    private static void Spin(Canvas arcCanvas, double size, double seconds)
    {
        arcCanvas.Loaded += (_, _) =>
        {
            var v = ElementCompositionPreview.GetElementVisual(arcCanvas);
            v.CenterPoint = new Vector3((float)size / 2, (float)size / 2, 0);
            var spin = v.Compositor.CreateScalarKeyFrameAnimation();
            spin.InsertKeyFrame(0f, 0f, v.Compositor.CreateLinearEasingFunction());
            spin.InsertKeyFrame(1f, 360f, v.Compositor.CreateLinearEasingFunction());
            spin.Duration = TimeSpan.FromSeconds(seconds);
            spin.IterationBehavior = AnimationIterationBehavior.Forever;
            v.StartAnimation("RotationAngleInDegrees", spin);
        };
    }

    /// <summary>The 概览 lamp (Mac <c>ModernLamp</c>): a dark well with a glowing dot when 概览 is selected.</summary>
    public static Grid Lamp(bool on)
    {
        var g = new Grid { Width = 12, Height = 12, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Ellipse { Width = 12, Height = 12, Fill = new SolidColorBrush(Theme.Well) });
        g.Children.Add(new Ellipse
        {
            Width = 11, Height = 11,
            Stroke = Theme.AbsoluteVerticalGradient(Theme.Hex(0x000000, 0.8), Theme.Hex(0x000000, 0), 0, 6),
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (on)
        {
            g.Children.Add(new Ellipse
            {
                Width = 9, Height = 9, Fill = new SolidColorBrush(Theme.TextC(0.22)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
        }
        g.Children.Add(new Ellipse
        {
            Width = 6, Height = 6,
            Fill = new SolidColorBrush(on ? Theme.LampOn : Theme.LampOff),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return g;
    }
}
