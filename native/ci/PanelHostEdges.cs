using System.Drawing;

public static class PanelHostEdges
{
    // Pixels are BGRA from a screen capture. Compare with the exact same
    // desktop pixels while hidden: the taskbar or screen boundary can be
    // immediately outside a host edge. The card's shadow only darkens them.
    public static string FindLine(int[] frame, int[] desktop, int stride, Rectangle host)
    {
        for (int inset = 0; inset <= 1; inset++)
        {
            int left = host.Left + inset, right = host.Right - 1 - inset;
            int top = host.Top + inset, bottom = host.Bottom - 1 - inset;
            string line = Scan("left", top * stride + left, stride, bottom - top + 1)
                ?? Scan("right", top * stride + right, stride, bottom - top + 1)
                ?? Scan("top", top * stride + left, 1, right - left + 1)
                ?? Scan("bottom", bottom * stride + left, 1, right - left + 1);
            if (line != null) return line;

            string Scan(string edge, int pos, int step, int count)
            {
                int run = 0;
                for (int i = 0; i < count; i++, pos += step)
                {
                    run = Luma(frame[pos]) - Luma(desktop[pos]) >= 20 * 256 ? run + 1 : 0;
                    if (run == 32) return $"{edge}, inset={inset}px, offset={i + 1 - run}px, run>=32px";
                }
                return null;
            }
        }
        return null;
    }

    private static int Luma(int rgb) =>
        54 * ((rgb >> 16) & 255) + 183 * ((rgb >> 8) & 255) + 19 * (rgb & 255);
}
