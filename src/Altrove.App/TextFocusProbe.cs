using System.Runtime.InteropServices;
using System.Windows.Automation;
using Altrove.Capture;
using Altrove.Core.Input;

namespace Altrove.App;

/// <summary>
/// Asks UI Automation what has the keyboard focus, to tell whether a touch from the receiver landed in a text
/// field. Off the UI thread only: UI Automation calls into the focused app and may wait on it.
/// </summary>
internal static class TextFocusProbe
{
    /// <summary>The focused element takes text and is on <paramref name="target"/>; false when UI Automation cannot tell.</summary>
    public static bool IsTextFieldFocused(MonitorInfo target)
    {
        try
        {
            if (AutomationElement.FocusedElement is not { } element)
                return false;
            var info = element.Current;
            // Screen pixels, like the monitor's rectangle: this process is per-monitor DPI aware.
            var bounds = info.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Right <= target.Left || bounds.Left >= target.Left + target.Width ||
                bounds.Bottom <= target.Top || bounds.Top >= target.Top + target.Height)
                return false;
            bool? readOnly = element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                ? ((ValuePattern)pattern).Current.IsReadOnly
                : null;
            return TextFields.IsEditable(info.ControlType.Id, readOnly, info.ClassName, info.IsEnabled);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException)
        {
            return false; // the element went away, or the app does not answer
        }
    }
}
