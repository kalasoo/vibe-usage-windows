using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace VibeUsage.App.Shell;

// A window-relative region in physical pixels. The top-level window and its
// WinUI input site both end at this outline, including while the card moves.
internal readonly record struct PanelRegion(int Left, int Top, int Right, int Bottom, int Diameter)
{
    public const float CornerRadius = 8, ShadowBlur = 6, ShadowOffsetY = 2;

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

internal sealed class PanelWindowRegion
{
    internal PanelRegion? Applied { get; private set; }
    private bool failureLogged;

    public void Place(IntPtr hwnd, PanelRegion shape)
    {
        if (Applied == shape) return;
        var region = CreateRoundRectRgn(shape.Left, shape.Top, shape.Right, shape.Bottom, shape.Diameter, shape.Diameter);
        string? error = null;
        if (region == IntPtr.Zero) error = nameof(CreateRoundRectRgn);
        else if (SetWindowRgn(hwnd, region, true) == 0)
        {
            // USER owns the handle only on success.
            Win32.DeleteObject(region);
            error = nameof(SetWindowRgn);
        }
        FinishUpdate(shape, error, ShellLog.Write);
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
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}
