using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    private UIElement SignInBody()
    {
        var body = new StackPanel { Height = Theme.CardBodyHeight, Padding = new Thickness(0, 3, 0, 0) };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Height = 18, Spacing = 6 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Height = 26, Spacing = 14,
            Margin = new Thickness(0, 12, 0, 0) };
        var reason = model.LinkError;
        bool waiting = model.Linking;
        if (waiting) title.Children.Add(Icons.Spinner(12));
        else if (reason != null) title.Children.Add(Icons.Alert(Theme.RedBrush));
        title.Children.Add(Theme.T(waiting ? "等待浏览器确认…" : reason != null ? "登录没成功" : "登录后可以看用量",
            13, weight: Wt.Medium));
        body.Children.Add(title);
        if (waiting || reason != null)
        {
            var caption = Theme.T(waiting ? "浏览器里显示的验证码和下面一样，再点确认。" : reason!, 11, brush: Theme.Secondary);
            caption.Margin = new Thickness(0, 2, 0, 0);
            caption.MinHeight = 16;
            caption.MaxLines = 2;
            caption.TextWrapping = TextWrapping.Wrap;
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            if (reason != null) ToolTipService.SetToolTip(caption, reason);
            body.Children.Add(caption);
        }
        if (waiting)
        {
            if (model.LinkCode is { } value)
            {
                var code = Theme.T(value, 22, Face.Mono, Wt.Medium, tracking: 0.44);
                AutomationProperties.SetName(code, "验证码 " + value);
                actions.Children.Add(code);
            }
            else actions.Children.Add(new Border { Width = 123, Height = 20, CornerRadius = new CornerRadius(5), Background = Theme.Placeholder });
            actions.Children.Add(Bare(Theme.T("取消，重新开始", 13), "link-cancel", "取消，重新开始", () => _ = model.CancelLinkAsync()));
        }
        else
        {
            string label = reason == null ? "登录并链接数据" : "重新登录";
            var pill = new Border { Height = 26, Padding = new Thickness(13, 0, 13, 0), Background = Theme.Text,
                CornerRadius = new CornerRadius(13), Child = Theme.T(label, 13, weight: Wt.SemiBold, brush: Theme.Solid(Theme.Hex(0x16191C))) };
            actions.Children.Add(Bare(pill, "link-start", label, () => _ = model.StartLinkAsync()));
        }
        body.Children.Add(actions);
        return body;
    }
}
