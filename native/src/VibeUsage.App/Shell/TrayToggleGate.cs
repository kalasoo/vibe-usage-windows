namespace VibeUsage.App.Shell;

/// <summary>
/// Decides what a tray click means, as a pure state machine (unit-tested).
///
/// The race it handles: with the panel open, pressing the mouse on the tray
/// icon first activates the taskbar, so the panel loses activation and closes;
/// only then, on mouse-up, does the click (NIN_SELECT) arrive. Taken at face
/// value that click would open the panel again ("closes and pops right back").
///
/// Two signals mark such a click as the one that closed the panel:
/// 1. When the panel auto-closed, the cursor was on the tray icon, or the
///    icon reported a button-down shortly after the auto-close. The next
///    click within <see cref="SwallowExpiryMs"/> is swallowed. This covers a
///    slow press-and-hold, which a pure timer would miss.
/// 2. A taskbar touch can leave the mouse pointer elsewhere. Keep the short
///    grace for a taskbar dismissal. A dismissal to another app allows an
///    immediate fresh tray press.
/// </summary>
public sealed class TrayToggleGate
{
    public const long AutoCloseGraceMs = 300;
    public const long ButtonDownWindowMs = 600;
    public const long SwallowExpiryMs = 1500;
    public const long KeyRepeatMs = 250;

    public enum Decision { Open, Close, Swallow, IgnoreRepeat }

    private long _lastAutoClose = long.MinValue / 2;
    private long _swallowUntil = long.MinValue / 2;
    private long _lastKeySelect = long.MinValue / 2;
    private bool _cursorWasOffIcon;

    /// <summary>The panel closed by itself (lost activation, foreground moved).</summary>
    public void OnAutoClose(long now, bool? cursorOnIcon, bool fromTaskbar)
    {
        if (!fromTaskbar) { Reset(); return; }
        _cursorWasOffIcon = cursorOnIcon == false;
        _lastAutoClose = now;
        if (cursorOnIcon == true) _swallowUntil = now + SwallowExpiryMs;
    }

    /// <summary>Explorer can report the icon press before or after auto-close.</summary>
    public void OnButtonDown(long now, bool panelVisible, bool? cursorOnIcon)
    {
        if (!panelVisible && _cursorWasOffIcon && cursorOnIcon == true)
            Reset(); // pointer moved onto the icon for a fresh press
        else if (panelVisible || now - _lastAutoClose <= ButtonDownWindowMs)
            _swallowUntil = now + SwallowExpiryMs;
    }

    /// <summary>Right-click menu, explicit open or close: forget pending swallows.</summary>
    public void Reset()
    {
        _cursorWasOffIcon = false;
        _swallowUntil = long.MinValue / 2;
        _lastAutoClose = long.MinValue / 2;
    }

    public Decision OnSelect(long now, bool panelVisible, bool keyboard)
    {
        if (keyboard)
        {
            // Enter on a focused tray icon can arrive as two NIN_KEYSELECTs.
            if (now - _lastKeySelect < KeyRepeatMs) return Decision.IgnoreRepeat;
            _lastKeySelect = now;
        }

        if (panelVisible)
        {
            Reset();
            return Decision.Close;
        }

        if (now < _swallowUntil)
        {
            Reset();
            return Decision.Swallow;
        }

        if (now - _lastAutoClose < AutoCloseGraceMs)
        {
            Reset();
            return Decision.Swallow;
        }

        return Decision.Open;
    }
}
