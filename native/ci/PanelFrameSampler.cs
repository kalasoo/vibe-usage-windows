// Compiled by panel-motion.ps1 in the Windows runner. Sample the actual
// desktop, including the desktop that should show through the transparent HWND.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class PanelFrameSampler : IDisposable
{
    readonly Rectangle area, settled;
    readonly double dpi;
    readonly Bitmap frame;
    readonly Graphics graphics;
    Bitmap first, moving, edgeFailure;
    readonly Rectangle host;
    readonly int[] desktop, pixels;
    public string EdgeLine { get; private set; }
    Rectangle firstBounds;
    double firstAlpha;
    public readonly List<Rectangle> Bounds = new List<Rectangle>();
    public readonly List<double> Alphas = new List<double>();
    public long FirstVisibleMs = -1;
    public long MouseUpMs;
    public double PeakLuma;
    public bool WhiteFrame, BlackFrame;

    public PanelFrameSampler(Rectangle area, Rectangle settled, double dpi, Rectangle host, Bitmap hidden)
    {
        this.area = area;
        this.settled = settled;
        this.dpi = dpi;
        if (!area.Contains(host) || host.Width < 32 || host.Height < 32 || hidden.Size != area.Size)
            throw new ArgumentException("The screen capture must contain all four host edges");
        host.Offset(-area.X, -area.Y);
        this.host = host;
        desktop = new int[area.Width * area.Height];
        pixels = new int[desktop.Length];
        ReadPixels(hidden, desktop);
        frame = new Bitmap(area.Width, area.Height);
        graphics = Graphics.FromImage(frame);
    }

    static void ReadPixels(Bitmap image, int[] buffer)
    {
        var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(bits.Scan0, buffer, 0, buffer.Length); }
        finally { image.UnlockBits(bits); }
    }

    // The middle of the footer is the panel base (#131619). Against RoyalBlue
    // (65,105,225), its blue channel measures the visible opacity. Find edges
    // at half that contrast, excluding the much fainter drop shadow.
    static Rectangle ReadBounds(Bitmap frame, Rectangle area, Rectangle settled, double dpi, out double alpha)
    {
        int x = settled.X + settled.Width / 2 - area.X;
        int y = settled.Bottom - (int)(10 * dpi) - area.Y;
        alpha = Math.Min(1, Math.Max(0, (225 - frame.GetPixel(x, y).B) / 200.0));
        if (alpha < .02) return Rectangle.Empty;
        double threshold = 225 - 100 * alpha;
        int l = 0, t = 0, r = frame.Width - 1, b = frame.Height - 1;
        while (l < r && frame.GetPixel(l, y).B > threshold) l++;
        while (r > l && frame.GetPixel(r, y).B > threshold) r--;
        while (t < b && frame.GetPixel(x, t).B > threshold) t++;
        while (b > t && frame.GetPixel(x, b).B > threshold) b--;
        return Rectangle.FromLTRB(l + area.X, t + area.Y, r + 1 + area.X, b + 1 + area.Y);
    }

    void Sample(long ms)
    {
        graphics.CopyFromScreen(area.Location, Point.Empty, area.Size);
        if (edgeFailure == null)
        {
            ReadPixels(frame, pixels);
            EdgeLine = PanelHostEdges.FindLine(pixels, desktop, area.Width, host);
            if (EdgeLine != null) edgeFailure = (Bitmap)frame.Clone();
        }
        double luma = 0, alpha;
        int white = 0, black = 0, n = 0;
        for (int y = 8; y < frame.Height; y += 19)
        for (int x = 8; x < frame.Width; x += 23)
        {
            Color c = frame.GetPixel(x, y);
            luma += .2126 * c.R + .7152 * c.G + .0722 * c.B;
            if (Math.Min(c.R, Math.Min(c.G, c.B)) > 205) white++;
            if (Math.Max(c.R, Math.Max(c.G, c.B)) < 5) black++;
            n++;
        }
        PeakLuma = Math.Max(PeakLuma, luma / n);
        WhiteFrame |= white > n * .10;
        BlackFrame |= black > n * .10;
        var bounds = ReadBounds(frame, area, settled, dpi, out alpha);
        Bounds.Add(bounds);
        Alphas.Add(alpha);
        if (!bounds.IsEmpty && first == null)
        {
            FirstVisibleMs = ms;
            first = (Bitmap)frame.Clone();
            firstBounds = bounds;
            firstAlpha = alpha;
        }
        if (!bounds.IsEmpty && moving == null && (alpha < .95 ||
            (bounds.Top < settled.Top - 3 && bounds.Top > area.Top + 30 * dpi)))
            moving = (Bitmap)frame.Clone();
    }

    // Button-down can itself dismiss an activated panel. Capture before down,
    // through up and until settled; the optional second tap reverses a close.
    public void Tap(Action down, Action up, bool reverse)
    {
        var clock = Stopwatch.StartNew();
        int tapEvent = 0;
        int[] times = reverse ? new int[] { 8, 32, 68, 92 } : new int[] { 8, 32 };
        do
        {
            long ms = clock.ElapsedMilliseconds;
            if (tapEvent < times.Length && ms >= times[tapEvent])
            {
                if ((tapEvent++ % 2) == 0) down();
                else { MouseUpMs = ms; up(); }
            }
            Sample(ms);
            Thread.Sleep(3);
        } while (clock.ElapsedMilliseconds < 850);
    }

    // Map the #122 settled ink samples into the first detectable pose.
    // Test their blended red channel, allowing two pixels for resampling.
    public bool FirstHasInk(int topDip, int bottomDip)
    {
        if (first == null) return false;
        return HasInk(first, frame, area, settled, firstBounds, firstAlpha, dpi, topDip, bottomDip);
    }

    // The receiver must see through the shadow, but the desktop image must
    // still contain it. Sample the middle of the card's straight left edge.
    public bool HasSettledShadow()
    {
        var card = Bounds[Bounds.Count - 1];
        int x = card.Left - area.Left - Math.Max(1, (int)Math.Round(dpi));
        if (card.IsEmpty || x < 0) return false;
        for (int fifth = 1; fifth <= 4; fifth++)
        {
            int y = card.Top - area.Top + fifth * card.Height / 5;
            int blue = desktop[y * area.Width + x] & 255;
            int drop = blue - frame.GetPixel(x, y).B;
            if (drop < 3 || drop > 90) return false;
        }
        return true;
    }

    // F4-F6 close on first visibility. Their reference is F3's settled frame,
    // cropped to the original card rectangle by panel-opening.ps1.
    public static bool OpeningInk(Bitmap first, Bitmap reference, double dpi, int topDip, int bottomDip)
    {
        var crop = new Rectangle(Point.Empty, first.Size);
        double alpha;
        var bounds = ReadBounds(first, crop, crop, dpi, out alpha);
        return !bounds.IsEmpty && HasInk(first, reference, crop, crop, bounds, alpha, dpi, topDip, bottomDip);
    }

    public static double OpeningAlpha(Bitmap frame, double dpi)
    {
        return Math.Clamp((225 - frame.GetPixel(frame.Width / 2, frame.Height - (int)(10 * dpi)).B) / 200.0, 0, 1);
    }

    static bool HasInk(Bitmap first, Bitmap frame, Rectangle area, Rectangle settled, Rectangle firstBounds,
        double firstAlpha, double dpi, int topDip, int bottomDip)
    {
        int ink = 0, present = 0;
        double scale = (double)firstBounds.Width / settled.Width;
        for (int y = (int)(topDip * dpi); y < (int)(bottomDip * dpi); y++)
        for (int x = (int)(28 * dpi); x < (int)(96 * dpi); x++)
        {
            if (frame.GetPixel(settled.X - area.X + x, settled.Y - area.Y + y).R < 155) continue;
            ink++;
            int fx = firstBounds.X - area.X + (int)Math.Round(x * scale);
            int fy = firstBounds.Y - area.Y + (int)Math.Round(y * scale);
            bool found = false;
            for (int yy = Math.Max(0, fy - 2); !found && yy <= Math.Min(first.Height - 1, fy + 2); yy++)
            for (int xx = Math.Max(0, fx - 2); !found && xx <= Math.Min(first.Width - 1, fx + 2); xx++)
                found = first.GetPixel(xx, yy).R >= 65 + (120 - 65) * firstAlpha;
            if (found) present++;
        }
        return ink >= 12 && present >= ink * .75;
    }

    public void Save(string prefix)
    {
        if (first != null) first.Save(prefix + "-first.png", ImageFormat.Png);
        if (moving != null) moving.Save(prefix + "-moving.png", ImageFormat.Png);
        if (edgeFailure != null) edgeFailure.Save(prefix + "-host-edge.png", ImageFormat.Png);
        frame.Save(prefix + "-end.png", ImageFormat.Png);
    }

    public void Dispose()
    {
        if (first != null) first.Dispose();
        if (moving != null) moving.Dispose();
        if (edgeFailure != null) edgeFailure.Dispose();
        graphics.Dispose();
        frame.Dispose();
    }
}
