using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VibeUsage.App.Shell;

// The XAML tree supplies the visible pixels. User32 hit-tests the layered
// HWND's backing bitmap, independently of the compositor and across processes.
// Alpha 0 passes through; alpha 1 behind the card makes its controls hittable.
internal sealed class PanelInputMask : IDisposable
{
    public const long LayeredStyle = 0x00080000;
    private IntPtr dc, bitmap, previous, pixels;
    private int width, height;
    private bool updateFailureLogged;
    internal (Box Card, int Radius)? Painted { get; private set; }

    public unsafe void Place(IntPtr hwnd, int hostWidth, int hostHeight, Box card, int radius)
    {
        if (width != hostWidth || height != hostHeight)
        {
            Dispose();
            width = hostWidth;
            height = hostHeight;
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            dc = CreateCompatibleDC(IntPtr.Zero);
            bitmap = CreateDIBSection(dc, ref info, 0, out pixels, IntPtr.Zero, 0);
            if (dc == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                var error = new Win32Exception();
                Dispose();
                throw error;
            }
            previous = SelectObject(dc, bitmap);
            if (previous == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("Could not select the panel hit bitmap into its DC.");
            }
        }
        if (Painted == (card, radius)) return;

        var mask = new Span<uint>((void*)pixels, checked(width * height));
        Paint(mask, width, height, card, radius);
        var origin = new Win32.POINT();
        // WinUI can resize the HWND before the next bitmap on a DPI change.
        var size = new Size { Width = width, Height = height };
        // AC_SRC_OVER, SourceConstantAlpha=255, AC_SRC_ALPHA; ULW_ALPHA.
        uint blend = 0x01ff0000;
        bool updated = UpdateLayeredWindow(hwnd, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2);
        FinishUpdate(card, radius, updated ? null : Marshal.GetLastPInvokeError(), ShellLog.Write);
    }

    internal void FinishUpdate(Box card, int radius, int? error, Action<string> log)
    {
        if (error is int code)
        {
            if (!updateFailureLogged) log($"Panel input mask: UpdateLayeredWindow failed (Win32 error {code}).");
            updateFailureLogged = true;
            return;
        }
        updateFailureLogged = false;
        Painted = (card, radius);
    }

    internal static void Paint(Span<uint> mask, int width, int height, Box card, int radius)
    {
        mask.Clear();
        int left = (int)card.X, top = (int)card.Y;
        int bottom = top + (int)card.H, right = left + (int)card.W;
        for (int y = Math.Max(0, top); y < Math.Min(height, bottom); y++)
        {
            double dy = Math.Max(0, radius - Math.Min(y + .5 - top, bottom - y - .5));
            int inset = (int)Math.Round(radius - Math.Sqrt(radius * radius - dy * dy));
            int start = Math.Clamp(left + inset, 0, width);
            int end = Math.Clamp(right - inset, start, width);
            mask.Slice(y * width + start, end - start).Fill(0x01000000);
        }
    }

    public void Dispose()
    {
        if (previous != IntPtr.Zero) SelectObject(dc, previous);
        if (bitmap != IntPtr.Zero) Win32.DeleteObject(bitmap);
        if (dc != IntPtr.Zero) DeleteDC(dc);
        dc = bitmap = previous = pixels = IntPtr.Zero;
        width = height = 0;
        Painted = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int Width, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, IntPtr position, ref Size size,
        IntPtr src, ref Win32.POINT origin, uint key, ref uint blend, uint flags);
}
