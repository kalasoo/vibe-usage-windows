using System;
using System.Drawing;

// All coordinates are physical pixels local to the capture. The hidden test
// window is RoyalBlue, the footer is #131619. This also runs on saved frames.
public sealed class PanelFrameProbe
{
    public const double ReadableAlpha = .5;
    readonly Func<int, int, Color> pixel;
    readonly double dpi;
    public Rectangle Bounds { get; }
    public double Alpha { get; }
    public double Mean { get; }
    public bool Hidden { get; }
    public bool Flash { get; }

    public PanelFrameProbe(Func<int, int, Color> pixel, Size size, Rectangle card, double dpi)
    {
        this.pixel = pixel;
        this.dpi = dpi;
        int x = card.Left + card.Width / 2, y = card.Bottom - (int)(10 * dpi);
        Alpha = Math.Clamp((225 - pixel(x, y).B) / 200.0, 0, 1);
        if (Alpha >= .02)
        {
            double threshold = 225 - 100 * Alpha;
            int l = 0, t = 0, r = size.Width - 1, b = size.Height - 1;
            while (l < r && pixel(l, y).B > threshold) l++;
            while (r > l && pixel(r, y).B > threshold) r--;
            while (t < b && pixel(x, t).B > threshold) t++;
            while (b > t && pixel(x, b).B > threshold) b--;
            Bounds = Rectangle.FromLTRB(l, t, r + 1, b + 1);
        }

        // A white flash can look completely transparent to the blue-channel
        // opacity probe. Always inspect the interior, even without dark bounds.
        var interior = Bounds.IsEmpty ? card : Bounds;
        int blue = 0, white = 0, black = 0, low = 255, high = 0;
        double luma = 0;
        for (int row = 1; row <= 5; row++)
        for (int col = 1; col <= 7; col++)
        {
            var c = pixel(interior.Left + interior.Width * col / 8, interior.Top + interior.Height * row / 6);
            if (c.R == 65 && c.G == 105 && c.B == 225) blue++;
            if (Math.Min(c.R, Math.Min(c.G, c.B)) > 205) white++;
            if (Math.Max(c.R, Math.Max(c.G, c.B)) < 5) black++;
            low = Math.Min(low, c.R);
            high = Math.Max(high, c.R);
            luma += .2126 * c.R + .7152 * c.G + .0722 * c.B;
        }
        Hidden = blue == 35;
        Mean = luma / 35;
        const double blueMean = .2126 * 65 + .7152 * 105 + .0722 * 225;
        Flash = white >= 4 || black >= 4 || Mean >= 110 ||
            (Alpha >= ReadableAlpha && Mean > (1 - Alpha) * blueMean + Alpha * 80) ||
            (Alpha >= .05 && high - low <= 1); // flat, empty surface even part-way through a fade
    }

    public bool HasHardTop(Func<int, int, int> desktopBlue)
    {
        if (Alpha < .98 || Bounds.Top <= 0) return false;
        int x = Bounds.Left + Bounds.Width / 2, y = Bounds.Top - 1;
        int shade = desktopBlue(x, y) - pixel(x, y).B;
        // A strip of card content can pass the single-pixel range check.
        // The 100% collapse capture had four identical rows at B=138.
        return shade < 3 || shade > 90 || (y > 0 && desktopBlue(x, y - 1) - pixel(x, y - 1).B >= shade);
    }

    // Register both images to their visible card. A crop may contain only
    // part of the right/bottom border; its origin is not the content origin.
    public bool HasInk(PanelFrameProbe reference, int topDip, int bottomDip, bool animated = true)
    {
        if (Alpha < ReadableAlpha || reference == null || reference.Alpha < .98) return false;
        var target = reference.Bounds;
        double scale = (double)Bounds.Width / target.Width;
        int ink = 0, present = 0;
        for (int y = (int)(topDip * dpi); y < (int)(bottomDip * dpi); y++)
        for (int x = (int)(28 * dpi); x < (int)(96 * dpi); x++)
        {
            if (x >= target.Width || y >= target.Height || reference.pixel(target.X + x, target.Y + y).R < 155) continue;
            ink++;
            if (!animated)
            {
                // With motion disabled #122 requires settled text at the exact pixel.
                if (Alpha >= .98 && pixel(target.X + x, target.Y + y).R >= 120) present++;
                continue;
            }
            int fx = Bounds.X + (int)Math.Round(x * scale);
            int fy = Bounds.Y + (int)Math.Round(y * scale);
            int light = 0, dark = 255;
            for (int yy = Math.Max(Bounds.Top, fy - 2); yy <= Math.Min(Bounds.Bottom - 1, fy + 2); yy++)
            for (int xx = Math.Max(Bounds.Left, fx - 2); xx <= Math.Min(Bounds.Right - 1, fx + 2); xx++)
            {
                int red = pixel(xx, yy).R;
                light = Math.Max(light, red);
                dark = Math.Min(dark, red);
            }
            // The stroke must stand out from its adjacent dark background.
            if (light >= 65 && light - dark >= 45 * Alpha) present++;
        }
        return ink >= 12 && present >= ink * .75;
    }
}
