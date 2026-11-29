using System;

namespace VibeUsage.App.Panel;

internal sealed partial class PanelWindow
{
    /// <summary>Requests the flyout's usual animated hide (also used by Esc and Alt+F4).</summary>
    public event Action<string>? CloseRequested;
    public event Action? QuitRequested;

    internal void DismissFromHeader() => CloseRequested?.Invoke("dismiss-button");
    private void QuitFromFooter() => QuitRequested?.Invoke();
}
