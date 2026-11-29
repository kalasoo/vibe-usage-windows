using System;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace VibeUsage.App.Shell;

// A window-relative region in physical pixels. The top-level window and its
// WinUI input site both end at this outline, including while the card moves.
internal readonly record struct PanelRegion(int Left, int Top, int Right, int Bottom, int Diameter)
{
    public const float CornerRadius = 8, ShadowBlur = 6, ShadowOffsetY = 2;

    public Rectangle? ClientClip { get; private init; }

    public PanelRegion WithinClient(Win32.RECT window, Win32.POINT origin, Win32.RECT client)
    {
        var bounds = Rectangle.FromLTRB(Left, Top, Right, Bottom);
        var drawable = new Rectangle(origin.X - window.Left, origin.Y - window.Top, client.Width, client.Height);
        return this with { ClientClip = drawable.Contains(bounds) ? null : Rectangle.Intersect(drawable, bounds) };
    }

    public static PanelRegion ForPose(Box card, Vector3 pivot, double dpiScale, double scale)
    {
        double left = card.X + pivot.X * dpiScale * (1 - scale);
        double top = card.Y + pivot.Y * dpiScale * (1 - scale);
        double unit = dpiScale * scale;
        return new(
            (int)Math.Floor(left - ShadowBlur * unit),
            (int)Math.Floor(top + (ShadowOffsetY - ShadowBlur) * unit),
            (int)Math.Ceiling(left + card.W * scale + ShadowBlur * unit),
            (int)Math.Ceiling(top + card.H * scale + (ShadowOffsetY + ShadowBlur) * unit),
            (int)Math.Ceiling(2 * (CornerRadius + ShadowBlur) * unit));
    }
}

internal sealed class PanelFrameClip(Action<PanelRegion> apply)
{
    private PanelRegion? target, covering;
    private int revision;
    private int? presenting;
    public bool Pending => covering.HasValue;

    public void Place(PanelRegion next, bool detail)
    {
        if (next != target)
        {
            revision++;
            if ((detail || Pending) && (covering ?? target) is PanelRegion before)
            {
                // The HWND can change before DWM presents the new XAML frame.
                // Keep both outlines drawable across that presentation.
                var both = new PanelRegion(Math.Min(before.Left, next.Left), Math.Min(before.Top, next.Top),
                    Math.Max(before.Right, next.Right), Math.Max(before.Bottom, next.Bottom),
                    Math.Min(before.Diameter, next.Diameter));
                covering = both == next ? null : both;
            }
            target = next;
        }
        apply(covering ?? next);
    }

    public async Task RenderedAsync(Func<Task<bool>> present)
    {
        if (!Pending || presenting.HasValue || target is not PanelRegion frame) return;
        int rendered = revision;
        presenting = rendered;
        string? failure = null;
        try
        {
            if (!await present().WaitAsync(TimeSpan.FromMilliseconds(100))) failure = "failed";
        }
        catch (TimeoutException) { failure = "timed out"; }
        catch (Exception ex) { failure = $"failed (0x{ex.HResult:X8})"; }
        finally { if (presenting == rendered) presenting = null; }

        if (revision != rendered) return;
        // A missed presentation may clip the shadow for one frame. Keep the collapse moving.
        if (failure != null) ShellLog.Write($"panel detail presentation {failure}, applying frame without confirmation");
        covering = null;
        apply(frame);
    }

    public void Reset()
    {
        revision++;
        target = covering = null;
        presenting = null;
    }
}

internal sealed class PanelWindowRegion
{
    internal PanelRegion? Applied { get; private set; }
    private bool failureLogged;

    public void Place(IntPtr hwnd, PanelRegion shape)
    {
        var origin = new Win32.POINT();
        if (!Win32.GetWindowRect(hwnd, out var window) || !Win32.ClientToScreen(hwnd, ref origin) ||
            !Win32.GetClientRect(hwnd, out var client))
        {
            FinishUpdate(shape, "read panel client bounds", ShellLog.Write);
            return;
        }
        shape = shape.WithinClient(window, origin, client);
        if (Applied == shape) return;
        var region = CreateRoundRectRgn(shape.Left, shape.Top, shape.Right, shape.Bottom, shape.Diameter, shape.Diameter);
        if (region == IntPtr.Zero)
        {
            FinishUpdate(shape, nameof(CreateRoundRectRgn), ShellLog.Write);
            return;
        }
        // Keep the original arcs. Only the intersection with the WinUI client
        // can contain shadow; including the non-client strip exposes a bright rim.
        string? error = shape.ClientClip is Rectangle clip ? IntersectRegion(region, clip) : null;
        if (error == null && SetWindowRgn(hwnd, region, true) == 0) error = nameof(SetWindowRgn);
        if (error != null) Win32.DeleteObject(region); // USER owns the handle only on success.
        FinishUpdate(shape, error, ShellLog.Write);
    }

    private static string? IntersectRegion(IntPtr region, Rectangle clip)
    {
        var mask = CreateRectRgn(clip.Left, clip.Top, clip.Right, clip.Bottom);
        if (mask == IntPtr.Zero) return nameof(CreateRectRgn);
        const int RGN_AND = 1;
        int result = CombineRgn(region, region, mask, RGN_AND);
        Win32.DeleteObject(mask);
        return result == 0 ? nameof(CombineRgn) : null;
    }

    internal void FinishUpdate(PanelRegion shape, string? error, Action<string> log)
    {
        if (error != null)
        {
            if (!failureLogged) log($"Panel window region: {error} failed.");
            failureLogged = true;
            return;
        }
        failureLogged = false;
        Applied = shape;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr destination, IntPtr first, IntPtr second, int mode);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}
