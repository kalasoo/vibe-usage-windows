using System;
using System.Numerics;

namespace VibeUsage.App.Shell;

internal readonly record struct Pop(float Scale, float Opacity, int TransformMs, int FadeMs, Vector2 First, Vector2 Second);

internal sealed class PanelMotion(Action<Pop, Action> animate, Action<Pop> snap)
{
    public static readonly Pop Open = new(1, 1, 220, 154, new(.22f, 1), new(.36f, 1));
    public static readonly Pop Close = new(.94f, 0, 140, 140, new(.5f, 0), new(.9f, .4f));
    public const float InitialScale = .9f;
    // Both Mac transforms are equivalent to a scale around a point 40 DIP
    // beyond the tray corner: (1 - .9) * 40 = 4, (1 - .94) * 40 = 2.4.
    public const float PivotDistance = 40;

    public static Vector3 Pivot(TaskbarEdge edge, bool farCorner, float width, float height) => edge switch
    {
        TaskbarEdge.Left => new(-PivotDistance, farCorner ? height : 0, 0),
        TaskbarEdge.Right => new(width + PivotDistance, farCorner ? height : 0, 0),
        TaskbarEdge.Top => new(farCorner ? width : 0, -PivotDistance, 0),
        _ => new(farCorner ? width : 0, height + PivotDistance, 0),
    };

    private int generation;
    public bool Closing { get; private set; }

    public void Play(bool show, bool enabled, Action? hidden = null)
    {
        int request = ++generation;
        Closing = !show && enabled;
        var target = show ? Open : Close;
        if (enabled) animate(target, Finished);
        else if (show) snap(Open);
        // Applying the smaller close region can clip the last opaque frame before Hide.
        else Finished();

        void Finished()
        {
            if (request != generation) return;
            Closing = false;
            if (!show) hidden?.Invoke();
        }
    }

    public void Cancel() { generation++; Closing = false; }

    // Elapsed time is the x coordinate of the cubic, not its parameter.
    public static double DetailProgress(long elapsed, bool enabled) =>
        enabled ? Progress(Open, elapsed, Open.TransformMs) : 1;

    public static double Progress(Pop target, double elapsed, int duration)
    {
        if (elapsed >= duration) return 1;
        if (elapsed <= 0) return 0;
        double x = elapsed / duration;
        double lo = 0, hi = 1;
        for (int i = 0; i < 18; i++)
        {
            double u = (lo + hi) / 2;
            if (Cubic(u, target.First.X, target.Second.X) < x) lo = u;
            else hi = u;
        }
        return Cubic((lo + hi) / 2, target.First.Y, target.Second.Y);
    }

    public static double Lerp(double from, double to, double t) => from + (to - from) * t;
    private static double Cubic(double u, double p1, double p2) =>
        3 * (1 - u) * u * ((1 - u) * p1 + u * p2) + u * u * u;
}
