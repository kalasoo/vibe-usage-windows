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
    Bitmap first, readable, moving, edgeFailure, flash;
    readonly Rectangle host;
    readonly int[] desktop, pixels;
    public string EdgeLine { get; private set; }
    public int HardTopY { get; private set; } = -1;
    public readonly List<Rectangle> Bounds = new List<Rectangle>();
    public readonly List<double> Alphas = new List<double>();
    public long FirstVisibleMs = -1;
    public long MouseUpMs;
    public double PeakLuma;
    public bool Flashed => flash != null;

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

    public static PanelFrameProbe OpeningProbe(Bitmap frame, double dpi)
    {
        return new PanelFrameProbe(frame.GetPixel, frame.Size, new Rectangle(Point.Empty, frame.Size), dpi);
    }

    PanelFrameProbe Probe(Func<int, int, Color> pixel)
    {
        var local = settled;
        local.Offset(-area.X, -area.Y);
        return new PanelFrameProbe(pixel, frame.Size, local, dpi);
    }

    void Sample(long ms)
    {
        graphics.CopyFromScreen(area.Location, Point.Empty, area.Size);
        ReadPixels(frame, pixels);
        if (edgeFailure == null)
        {
            EdgeLine = PanelHostEdges.FindLine(pixels, desktop, area.Width, host);
            if (EdgeLine != null) edgeFailure = (Bitmap)frame.Clone();
        }
        var probe = Probe((x, y) => Color.FromArgb(pixels[y * area.Width + x]));
        PeakLuma = Math.Max(PeakLuma, probe.Mean);
        if (probe.Flash && flash == null) flash = (Bitmap)frame.Clone();
        double alpha = probe.Alpha;
        var bounds = probe.Bounds;
        // On every detail frame the solid card has a soft top edge. If the
        // HWND clips an older, taller frame, its dark fill meets desktop blue
        // directly and the shadow pixel above the visible edge disappears.
        if (HardTopY < 0 && alpha >= .98 && bounds.Top > 0)
        {
            int pos = (bounds.Top - 1) * area.Width + bounds.Left + bounds.Width / 2;
            int shade = (desktop[pos] & 255) - (pixels[pos] & 255);
            if (shade < 3 || shade > 90) HardTopY = bounds.Top + area.Top;
        }
        if (!bounds.IsEmpty) bounds.Offset(area.Location);
        Bounds.Add(bounds);
        Alphas.Add(alpha);
        if (!bounds.IsEmpty && first == null)
        {
            FirstVisibleMs = ms;
            first = (Bitmap)frame.Clone();
        }
        if (readable == null && alpha >= PanelFrameProbe.ReadableAlpha) readable = (Bitmap)frame.Clone();
        if (!bounds.IsEmpty && moving == null && (alpha < .95 ||
            (bounds.Top < settled.Top - 3 && bounds.Top > area.Top + 30 * dpi)))
            moving = (Bitmap)frame.Clone();
    }

    // Button-down can itself dismiss an activated panel. Capture before down,
    // through up and until settled; the optional second tap reverses a close.
    public void Tap(Action down, Action up, bool reverse, Action pump)
    {
        var clock = Stopwatch.StartNew();
        Sample(0);
        int tapEvent = 0;
        do
        {
            pump();
            long ms = clock.ElapsedMilliseconds;
            if (tapEvent == 0 && ms >= 8) { down(); tapEvent++; }
            else if (tapEvent == 1 && ms >= 32) { MouseUpMs = ms; up(); tapEvent++; }
            Sample(ms);
            double alpha = Alphas[Alphas.Count - 1];
            if (reverse && tapEvent == 2 && alpha >= .1 && alpha < .95)
            {
                // Send the second click during an observed fade. A fixed delay
                // can land before Explorer delivers even the first mouse-up.
                down(); up(); tapEvent++;
            }
            Thread.Sleep(3);
        } while (clock.ElapsedMilliseconds < 3000); // includes reveal and the CI fixture's 6x clock
    }

    public bool ReadableHasInk(int topDip, int bottomDip)
    {
        return readable != null && Probe(readable.GetPixel).HasInk(Probe(frame.GetPixel), topDip, bottomDip);
    }

    // Sample the visible shadow just inside the shaped window's left edge.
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

    public void Save(string prefix)
    {
        if (first != null) first.Save(prefix + "-first.png", ImageFormat.Png);
        if (readable != null) readable.Save(prefix + "-readable.png", ImageFormat.Png);
        if (flash != null) flash.Save(prefix + "-flash.png", ImageFormat.Png);
        if (moving != null) moving.Save(prefix + "-moving.png", ImageFormat.Png);
        if (edgeFailure != null) edgeFailure.Save(prefix + "-host-edge.png", ImageFormat.Png);
        frame.Save(prefix + "-end.png", ImageFormat.Png);
    }

    public void Dispose()
    {
        if (first != null) first.Dispose();
        if (readable != null) readable.Dispose();
        if (flash != null) flash.Dispose();
        if (moving != null) moving.Dispose();
        if (edgeFailure != null) edgeFailure.Dispose();
        graphics.Dispose();
        frame.Dispose();
    }
}
