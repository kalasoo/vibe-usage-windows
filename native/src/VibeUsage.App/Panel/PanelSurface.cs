using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;
using VibeUsage.App.Shell;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    private readonly Grid surface = new();
    private readonly Grid detailHost = new();
    private Visual surfaceVisual = null!;
    private CompositionAnimationGroup openAnimation = null!, closeAnimation = null!;
    private bool retainDetails;
    private double scrollAtFold;

    private Canvas CreateSurface()
    {
        var stage = new Canvas { Background = Theme.Transparent };
        stage.Children.Add(surface);
        stage.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, stage)) CloseRequested?.Invoke("outside-card");
        };
        var shadowHost = new Grid();
        var mask = new Rectangle { RadiusX = 8, RadiusY = 8, Fill = Theme.Solid(Theme.Panel) };
        surface.Children.Add(shadowHost);
        surface.Children.Add(mask);
        surface.Children.Add(root);
        surface.Children.Add(new Border
        {
            IsHitTestVisible = false, CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1), BorderBrush = Theme.Solid(Theme.Hex(0x383A3D)),
        });
        Gauges.DropShadow(shadowHost, mask, 6, 2, .45f);
        surfaceVisual = ElementCompositionPreview.GetElementVisual(surface);
        openAnimation = BuildPop(PanelMotion.Open);
        closeAnimation = BuildPop(PanelMotion.Close);
        return stage;
    }

    public void PlaceCard(Box card, Box host, double scale, TaskbarEdge edge, bool farCorner)
    {
        Canvas.SetLeft(surface, (card.X - host.X) / scale);
        Canvas.SetTop(surface, (card.Y - host.Y) / scale);
        surface.Width = card.W / scale;
        surface.Height = card.H / scale;
        surfaceVisual.CenterPoint = PanelMotion.Pivot(edge, farCorner, (float)surface.Width, (float)surface.Height);
    }

    public void PrimePop(bool animate)
    {
        float scale = animate ? PanelMotion.InitialScale : 1;
        surfaceVisual.Scale = new Vector3(scale, scale, 1);
        surfaceVisual.Opacity = animate ? 0 : 1;
    }

    public void SnapPop(Pop target)
    {
        surfaceVisual.Scale = new Vector3(target.Scale, target.Scale, 1);
        surfaceVisual.Opacity = target.Opacity;
    }

    private CompositionAnimationGroup BuildPop(Pop target)
    {
        var compositor = surfaceVisual.Compositor;
        var curve = compositor.CreateCubicBezierEasingFunction(target.First, target.Second);
        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        scale.Duration = TimeSpan.FromMilliseconds(target.TransformMs);
        scale.Target = "Scale";
        scale.InsertExpressionKeyFrame(0, "this.StartingValue");
        scale.InsertKeyFrame(1, new Vector3(target.Scale, target.Scale, 1), curve);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        fade.Duration = TimeSpan.FromMilliseconds(target.FadeMs);
        fade.Target = "Opacity";
        fade.InsertExpressionKeyFrame(0, "this.StartingValue");
        fade.InsertKeyFrame(1, target.Opacity, curve);
        var group = compositor.CreateAnimationGroup();
        group.Add(scale);
        group.Add(fade);
        return group;
    }

    public void AnimatePop(Pop target, Action finished)
    {
        surfaceVisual.StopAnimation("Scale");
        surfaceVisual.StopAnimation("Opacity");
        var batch = surfaceVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => { batch.Dispose(); finished(); };
        surfaceVisual.StartAnimationGroup(target == PanelMotion.Open ? openAnimation : closeAnimation);
        batch.End();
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
