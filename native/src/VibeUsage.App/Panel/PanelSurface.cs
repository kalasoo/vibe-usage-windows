using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Shell;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    private readonly Grid surface = new();
    private readonly Grid detailHost = new();
    private Visual surfaceVisual = null!;
    private readonly PanelWindowRegion windowRegion = new();
    private readonly PanelFrameClip frameClip;
    public bool DetailFramePending => frameClip.Pending;
    private Box cardInWindow;
    private double dpiScale;
    private Action? popFinished;
    private Pop popTarget;
    private float fromScale, fromOpacity;
    private long popStarted;
    private bool retainDetails;
    private double scrollAtFold;

    private Canvas CreateSurface()
    {
        var stage = new Canvas();
        stage.Children.Add(surface);
        var shadowHost = new Grid { IsHitTestVisible = false };
        ElementCompositionPreview.GetElementVisual(shadowHost).IsHitTestVisible = false;
        var mask = new Rectangle { RadiusX = PanelRegion.CornerRadius, RadiusY = PanelRegion.CornerRadius, Fill = Theme.Solid(Theme.Panel) };
        surface.Children.Add(shadowHost);
        surface.Children.Add(mask);
        surface.Children.Add(root);
        surface.Children.Add(new Border
        {
            IsHitTestVisible = false, CornerRadius = new CornerRadius(PanelRegion.CornerRadius),
            BorderThickness = new Thickness(1), BorderBrush = Theme.Solid(Theme.Hex(0x383A3D)),
        });
        Gauges.DropShadow(shadowHost, mask, PanelRegion.ShadowBlur, PanelRegion.ShadowOffsetY, .45f);
        surfaceVisual = ElementCompositionPreview.GetElementVisual(surface);
        return stage;
    }

    public void PlaceCard(Box card, Box host, double scale, TaskbarEdge edge, bool farCorner, bool detailFrame)
    {
        dpiScale = scale;
        // SetWindowRgn uses the HWND origin. Canvas uses the client origin.
        bool haveWindow = Win32.GetWindowRect(Hwnd, out var window);
        cardInWindow = new(card.X - (haveWindow ? window.Left : host.X),
            card.Y - (haveWindow ? window.Top : host.Y), card.W, card.H);
        var origin = new Win32.POINT();
        bool located = Win32.ClientToScreen(Hwnd, ref origin);
        Canvas.SetLeft(surface, (card.X - (located ? origin.X : host.X)) / scale);
        Canvas.SetTop(surface, (card.Y - (located ? origin.Y : host.Y)) / scale);
        surface.Width = card.W / scale;
        surface.Height = card.H / scale;
        surfaceVisual.CenterPoint = PanelMotion.Pivot(edge, farCorner, (float)surface.Width, (float)surface.Height);
        if (surface.IsLoaded) surface.UpdateLayout();
        UpdateWindowRegion(detailFrame);
    }

    private void UpdateWindowRegion(bool detailFrame = false)
    {
        bool pending = frameClip.Pending;
        frameClip.Place(PanelRegion.ForPose(cardInWindow, surfaceVisual.CenterPoint, dpiScale, surfaceVisual.Scale.X), detailFrame);
        if (!pending && frameClip.Pending) CompositionTarget.Rendered += OnDetailRendered;
        if (pending && !frameClip.Pending) CompositionTarget.Rendered -= OnDetailRendered;
    }

    private async void OnDetailRendered(object? sender, RenderedEventArgs args)
    {
        await frameClip.RenderedAsync(PresentAsync);
        if (!frameClip.Pending) CompositionTarget.Rendered -= OnDetailRendered;
    }

    public async Task<bool> PresentAsync()
    {
        // Leave XAML's Rendered handler before requesting the panel's commit.
        // DwmFlush alone only covers work that has already reached DWM.
        await Task.Yield();
        bool committed = true;
        try { await Compositor.RequestCommitAsync(); }
        catch (Exception ex)
        {
            committed = false;
            ShellLog.Write($"panel composition commit failed: 0x{ex.HResult:X8}");
        }
        int hr = await Task.Run(Win32.DwmFlush);
        if (hr < 0) ShellLog.Write($"panel DwmFlush failed: 0x{hr:X8}");
        return committed && hr >= 0;
    }

    private void SetPose(float scale, float opacity)
    {
        surfaceVisual.Scale = new Vector3(scale, scale, 1);
        surfaceVisual.Opacity = opacity;
        UpdateWindowRegion();
    }

    public void PrimePop(bool animate) => SetPose(animate ? PanelMotion.InitialScale : 1, animate ? 0 : 1);

    public void SnapPop(Pop target)
    {
        StopPop();
        SetPose(target.Scale, target.Opacity);
    }

    public void AnimatePop(Pop target, Action finished)
    {
        StopPop();
        fromScale = surfaceVisual.Scale.X;
        fromOpacity = surfaceVisual.Opacity;
        popTarget = target;
        popStarted = Stopwatch.GetTimestamp();
        popFinished = finished;
        CompositionTarget.Rendering += OnPopFrame;
    }

    // Drive the compositor and the window region from the same pose,
    // including a tray click that reverses an in-flight close.
    private void OnPopFrame(object? sender, object args)
    {
        double elapsed = Stopwatch.GetElapsedTime(popStarted).TotalMilliseconds / options.PanelMotionTimeScale;
        var t = PanelMotion.Progress(popTarget, elapsed, popTarget.TransformMs);
        var fade = PanelMotion.Progress(popTarget, elapsed, popTarget.FadeMs);
        SetPose((float)PanelMotion.Lerp(fromScale, popTarget.Scale, t),
            (float)PanelMotion.Lerp(fromOpacity, popTarget.Opacity, fade));
        if (t < 1 || fade < 1) return;
        var finished = popFinished;
        StopPop();
        finished?.Invoke();
    }

    private void StopPop()
    {
        if (popFinished != null) CompositionTarget.Rendering -= OnPopFrame;
        popFinished = null;
    }

    public void EnableCard(bool enable) => surface.IsHitTestVisible = enable;

    private void ToggleDetails()
    {
        bool expand = !model.Panel.DetailsExpanded;
        retainDetails = !expand;
        scrollAtFold = scroller.VerticalOffset;
        detailHost.IsHitTestVisible = expand;
        model.ToggleDetails();
        DetailsToggled?.Invoke(expand);
    }

    public void PaintDetails(double opacity, double progress)
    {
        detailHost.Opacity = opacity;
        if (retainDetails && scrollAtFold > 0) scroller.ChangeView(null, scrollAtFold * (1 - progress), null, true);
    }

    public void FinishDetails()
    {
        if (!model.Panel.DetailsExpanded)
        {
            cards.Children.Remove(detailHost);
            detailHost.Children.Clear();
        }
        retainDetails = false;
        detailHost.Opacity = 1;
        detailHost.IsHitTestVisible = true;
    }
}
